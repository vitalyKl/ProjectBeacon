# Project soft-delete: implementation impact map (2026-12-06)

Status: approved product contract; implementation not started. This document maps the current code paths and the required safe implementation order. It does not change runtime behavior.

## 1. Approved behavior

- Delete removes a project from the active Beacon workspace; it never deletes a user's local folder, Git repository, worktree or files.
- Keep all Beacon project data for 30 calendar days. During this window the project is hidden from normal lists and all project mutations/execution are blocked; an authorized owner may restore the retained data.
- Only the Organization Owner or System Admin may delete or restore. Project Owner/Admin and Organization Admin must not inherit this lifecycle privilege from Project/Administer or Org/Administer.
- Release history does not block soft-delete. Release, CandidateSnapshot and audit-relevant data remain available during the recovery window.
- At the exact retention deadline, a scheduled idempotent worker purges Beacon-held project data.
- While deleted, no new project API/device commands or pipeline runs are accepted. No cleanup command is sent to a workstation.
- Restore must not silently reactivate revoked credentials or pending invitations. Their state needs a deliberate security policy.

## 2. Current implementation facts

### Project and authorization

- `Project` implements `IOrgScoped`, has no deletion/lifecycle fields, and is currently physically removed by `DeleteProjectHandler`.
- `DeleteProjectHandler` runs under `ReleaseScopeMutationCoordinator`, checks `Project/Administer`, refuses deletion when any Release exists, manually deletes selected rows and then removes Project. Project Owner/Admin and inherited Org Owner/Admin can pass this permission check.
- `AuthorizationService.CanAsync` centralizes most user-facing resource checks and already resolves project ownership/inherited Org roles. A separate lifecycle permission is required: do not reuse `Project/Administer`.
- `GetCurrentProjectHandler`, `ListMyProjectsHandler`, `CurrentProjectLookup`, `TenantIsolationMiddleware`, `TenantContextBinder` and Web circuit revalidation all have project lookup paths. Some use `IgnoreQueryFilters`; those paths must explicitly select active projects or be restricted to the Trash/restore flow.

### EF filters and PostgreSQL RLS

- `Project` has a custom EF filter in `BeaconDbContext.OnModelCreating` by OrgId and Organization lifecycle.
- Other `IProjectScoped` entities use `TenantScopedQueryFilterConvention`, which currently filters by exact ProjectId and organization lifecycle, but not project lifecycle.
- PostgreSQL uses FORCE RLS and tenant GUCs set by `TenantRlsSession`: `app.tenant_project_id`, `app.tenant_org_id`, `app.tenant_unscoped`.
- Initial RLS policies are in `20260928192329_EnableRls`; later tables add their own policies in their creation migrations. For example, `LandingAttempts`, `RemoteLandingProofs` and `ReleaseCandidateSnapshots` are protected by separate later migrations. A soft-delete change must update the current policy set via a new migration; do not edit historical migrations.
- `WorkstationCommands` is a deliberate exception in `RlsRuntimeRoleTests`: it carries optional ProjectId context but is device-scoped and queried by DeviceId. It has no project RLS policy. A deleted project's pending commands therefore remain claimable unless they are actively cancelled or the device claim path is changed.
- `IgnoreQueryFilters` does not bypass PostgreSQL RLS. Trash/restore/purge need an explicit, narrowly scoped database lifecycle access path; do not use general `TenantScope.EnterUnscoped()` as the routine customer lifecycle mechanism.

### Exhaustive project-scoped data inventory

The current domain tree has 32 entity types implementing `IProjectScoped`. The soft-delete EF/RLS migration and the runtime-role test matrix must cover every table mapped for these types, not just Task/Context/Release:

- **Project membership/runtime and settings (7):** `ProjectMember`, `ProjectInvite`, `ProjectRuntime`, `ApiToken`, `RoleBinding`, `Label`, `LabelPath`.
- **Tasks and execution (13):** `TaskItem`, `Subtask`, `TaskStep`, `TaskPhase`, `TaskWorkspaceSection`, `PipelineSession`, `ReviewVerdict`, `EvalRun`, `ReviewRun`, `LandingAttempt`, `RemoteLandingProof`, `TaskAttachment`, `TaskAttachmentContent`.
- **Context and governance (6):** `ContextSection`, `ContextRevision`, `Constraint`, `Decision`, `ContentVersion`, `Proposal`.
- **Milestone/release/report/chat (6):** `Milestone`, `Release`, `ReleaseCandidateSnapshot`, `Report`, `ChatSession`, `ChatPart`.

Several project-owned dependent tables are intentionally **not** `IProjectScoped` and need explicit parent-based deletion/integrity handling: `TaskComment` and `TaskDependency` are task-owned; `DecisionTask` is decision/task-owned. They must be retained for the 30-day window and purged only with their exact parent project/task/decision, without exposing them through a separate broad tenant scope.

Do not mistake these for project-owned records:
- `WorkstationCommand` is device-scoped and has an optional `ProjectId` for context; it is deliberately not in the project RLS set. Claim, completion and recovery must be gated by the referenced Project lifecycle, and existing command/history rows need an explicit retention decision rather than a blanket cascade.
- `AuditEvent` is an operational audit ledger with optional ProjectId/OrgId metadata and no FK. It must follow the audit retention policy, not ordinary project child deletion.
- `TaskKind` / `TaskKindPhase`, `AgentProfile`, `AgentTemplate`, `AgentProviderConnection` and `LocalModelBackend` are user-owned configuration, not project-owned data. Deleting a project must not erase a user's models, provider credentials or reusable execution templates.
- `DaemonDevice` and device telemetry are device-owned. A project soft-delete must not revoke unrelated device enrollment or touch local device files. ProjectRuntime remains project-owned and its LocalRoot must not be surfaced to members during Trash/Restore.

The 32-type list is a code inventory, not a substitute for checking physical FK cascade/restrict behavior in each EF configuration and database migration. Generate/maintain the migration coverage test from EF model metadata so a future `IProjectScoped` entity cannot silently miss project-lifecycle RLS. Include later-created FORCE-RLS tables in that test.

### Existing RLS drift guard and the project-lifecycle extension

- The repository already has an automatic PostgreSQL drift test: `RlsRuntimeRoleTests.Migration_RlsPolicy_CoversEveryTenantScopedTable`. It inspects PostgreSQL catalogs (`pg_class`, `pg_attribute`, `pg_constraint`, `pg_policies`) and verifies that every discovered tenant-scoped table is FORCE-RLS protected by an applicable tenant policy with `USING` and `WITH CHECK` predicates. It includes direct `ProjectId` / `OrgId` tables and child tables whose visibility derives through parent foreign keys. Reuse this test; do not introduce a second manually maintained list of tables.
- **Current coverage is tenant isolation, not project lifecycle.** The drift guard proves ProjectId/OrgId separation and fail-closed tenant scopes. It does not prove that a row becomes invisible when its parent Project is tombstoned. Extend this same catalog-driven guard (or a companion test driven by its discovered table set) to require the project lifecycle predicate for every project-owned table, including all 32 `IProjectScoped` types and the three parent-derived child tables.
- **Important PostgreSQL policy composition rule:** existing RLS policies are permissive by default and multiple permissive policies for the same command combine with `OR`. Adding a second permissive policy that only says `Project.DeletedAt IS NULL` would not restrict a still-matching existing tenant policy; the old policy would continue to grant access. The migration must either incorporate lifecycle into the existing tenant predicate or add a carefully designed `AS RESTRICTIVE` predicate (which combines with `AND`) for every relevant command, with the old permissive tenant policy still providing the grant. Use both `USING` and `WITH CHECK` semantics so a row cannot be inserted/updated into a deleted project's scope.
- The restrictive/combined predicate must allow normal access only for Active projects, while a separate Trash/Restore/Purge path is bound to the exact ProjectId + OrgId and explicit lifecycle permission. Do not make `app.tenant_unscoped=true` or an Org-only tenant context the ordinary way to inspect Deleted projects.
- Preserve the exact `org_members_self_read` SELECT-only policy introduced for multi-organization project discovery; a project's lifecycle predicate must not accidentally broaden or disable the user's own OrgMember self-read path. Device-scoped `WorkstationCommands` are outside this tenant-table drift guard and require separate claim/completion lifecycle tests.
### Explicit active-project lookup paths that must be covered

- `CurrentProjectLookup.ForUserAsync` uses `IgnoreQueryFilters` for preferred-project resolution, direct ProjectMember lookup, inherited Org Owner/Admin project discovery and the System Admin fallback. Each project-producing query must exclude deleted rows before selecting a tenant; otherwise a preferred or oldest project can keep a deleted workspace selected.
- `GetCurrentProjectHandler` performs a second `Projects.IgnoreQueryFilters()` lookup after `CurrentProjectLookup`. `ListMyProjectsHandler` explicitly enumerates `Projects.IgnoreQueryFilters()` and `Tasks.IgnoreQueryFilters()` for both Admin and membership paths. These handlers must return only Active projects; filtering only the first lookup is insufficient.
- `TenantIsolationMiddleware.ResolveProjectScope` has an Admin fallback that enumerates `Projects.IgnoreQueryFilters()`; it must not bind an HTTP request to a tombstoned project. `CircuitTenantRevalidation` currently checks the selected project's owning Org lifecycle only; it must also clear/reselect when that exact Project is deleted.
- `ProjectRuntimeResolver.ResolveAsync/ResolveRootsAsync` reads runtime bindings with `IgnoreQueryFilters` and currently resolves LocalRoot from exact ProjectId+DeviceId without loading/checking Project lifecycle. It must refuse deleted projects before returning any root to claim/command execution.
- Other exact-id `IgnoreQueryFilters` reads are not inherently unsafe, but must be classified: authorization, runtime diagnostics, GitSync/Landing reconciliation, Release Prepare/Publish, Context Repo target lookup, project switch/list, command creation/claim/completion, and operator Trash/Restore. Normal customer operations must require Active; only an explicit lifecycle reader may inspect Deleted state.

### Device commands and late completion

- `ClaimNextCommandHandler` selects `Pending` commands by DeviceId, resolves the project LocalRoot for project commands, then performs a guarded Pending -> Running update. It does not check project lifecycle or acquire the Project row lock used by repository/runtime mutation. The claim must acquire that same per-project serialization lock, recheck Active and only then return LocalRoot/claim; a stale selection made before delete must not win after the tombstone transition.
- `ProjectRuntimeMutationGate.CancelPendingRuntimeCommandsAsync` already cancels Pending project commands and revokes command-bound harness tokens for both Pending and Running commands when a user loses effective workstation access. Its documented behavior is intentional: a local process may outlive access revocation.
- `CompleteCommandHandler` resolves the immutable ProjectId, opens that tenant and uses a guarded command-row terminal transition. However, it does not acquire the Project mutation lock or check Project lifecycle before applying completion effects. A terminal CAS rejects completion only when delete has already cancelled the row; it does not serialize a completion that races ahead of the delete. Completion must take the same Project lock, verify Active, then commit command transition and side effects; if the project is Deleted, reject/ignore the completion without applying pipeline/release/report effects.
- **Pipeline has an existing indirect stop path:** `CancelPipelineSessionHandler` / `CancelSubtaskHandler` / `CancelPipelineHandler` close PipelineSession/subtask state and `CancelPipelineCommandsAsync` changes matching Running command rows to Cancelled. The next `RunPipelineSession` progress heartbeat (daemon poll interval 250 ms) is rejected by `ReportCommandProgressHandler` because the command is no longer Running; `PublishActivityAsync` treats HTTP Conflict as cancellation, cancels the turn token, and the executor calls `NativeAgentRuntime.AbortAsync`. That cancels the active turn, awaits its task, stops session services, and `NativeCommandRunner` kills/waits for its process tree when the cancelled token reaches a running command. This is a real stop-propagation path while the daemon can reach the API, not merely token revocation.
- **What remains missing:** the server persists `WorkstationCommandStatus.Cancelled` before the local abort finishes and has no separate `StopRequested` / `Stopped` acknowledgement or observed process-exit timestamp. A later completion POST is rejected because the command is already Cancelled, so the server cannot distinguish “daemon stopped the process” from “device went offline before seeing the rejected heartbeat”. The progress-conflict path is specific to commands that report progress; `RunReviewCheck` is not accepted by `ReportCommandProgressHandler`, and ordinary synchronous daemon commands do not run a side control poller. PR #374 now ensures the local `RunReviewCheck` process honours its CancellationToken and is killed/waited when that token is cancelled, but it does not create a server-to-daemon cancellation signal. Interactive Chat has a separate `ChatAbort` control command. A generic, exact-generation stop/ack contract is therefore still needed for consistent handling of all long-running workstation commands. Soft-delete must not claim termination when no acknowledgement was received.

### Runtime, releases and external references

- ProjectRuntime is a server-side (ProjectId, DeviceId, LocalRoot) binding. Keep the row and LocalRoot through the recovery window; do not send filesystem cleanup commands.
- ProjectRuntime mutation uses a project-row lock and checks active repository operations. Soft-delete should acquire the same serialization boundary before changing state and cancelling pending commands.
- Release records have a Project FK with cascade; CandidateSnapshot has restrictive relationships to Project and Release. Soft-delete must preserve both. Purge requires a deterministic delete order under the project lock.
- PR #366 is the combined interim guard (supersedes #338/#357): physical deletion now requires the owning Org Owner or System Admin, rebinds the exact target ProjectId, blocks Pending/Running commands and active Pipeline/Chat/repository work, preserves Release-history protection, blocks cross-project RepoId Context references, and blocks Task deletion while task-scoped Context exists. Exact-head Linux/Windows/macOS CI passed. This remains physical deletion, not the approved 30-day lifecycle. Soft-delete retains a referenced project as a tombstone during the recovery window. Final purge must define cross-project RepoId reference policy; never silently promote Repo/Path content to Project scope.

## 3. Required implementation sequence

1. **Lifecycle model and migration**
   - Add `DeletedAtUtc`, `DeletedByUserId` and an explicit `PurgeAfterUtc` (or an equivalently immutable retention deadline) to Project, with a guarded domain transition Active -> Deleted -> Active.
   - Make deletion/restoration concurrency-safe using the existing Project revision or a dedicated lifecycle revision. Make repeat delete/restore idempotent or return a precise conflict.
   - Add a bounded index for due purge discovery. The deadline must be computed once at deletion and use UTC; do not recalculate a moving 30-day window on every worker tick.

2. **Lifecycle authorization**
   - Add an explicit Application policy for exact Org Owner or System Admin. Project Owner/Admin and Org Admin are denied even if they can administer project settings.
   - Separate normal Project/Read/Update/Execute checks from lifecycle Trash/Restore checks.
   - Restore must verify the exact owning Org remains Active and the restore deadline has not elapsed.

3. **EF and RLS isolation**
   - Add project-active filtering to the Project row and every project-scoped read path; normal EF queries must not return deleted projects or their child data.
   - Extend current RLS policies in a new migration so that project-scoped rows are not visible through ordinary tenant scope when their parent Project is deleted. Include the later-created LandingAttempt, RemoteLandingProof and ReleaseCandidateSnapshot policies.
   - Add a narrowly scoped lifecycle GUC/access mode for authorized Trash/Restore/Purge operations, bound to the exact ProjectId and OrgId. A generic unscoped bypass is too broad.
   - Preserve the deliberate DeviceId-scoped WorkstationCommands model, but make the claim/completion path project-lifecycle-aware and cancel the project's queued work before it can be claimed.

4. **Command and execution quiescence**
   - Under the same project mutation lock used by runtime/release/pipeline operations, reject new API/device commands, pipeline starts, Chat prompts, GitLand and ReleasePrepare for deleted projects.
   - Transition all still-Pending project commands to Cancelled (not merely hide them). Revoke command-bound harness tokens for Running commands and ensure a late CompleteCommand cannot persist effects or advance a pipeline after deletion.
   - Preserve and test the existing Pipeline progress-conflict stop path: after the server cancels a `RunPipelineSession` command, the next progress POST is rejected and the daemon cancels/awaits the native turn. Do not equate the server-side `Cancelled` row with confirmed local process exit; add a separate persisted stop acknowledgement if the UI/lifecycle needs to claim that the process is stopped.
   - For long-running command kinds without an active progress/control channel, add an exact `(DeviceId, CommandId, Generation)` stop request and daemon acknowledgement. Reuse the native CancellationToken → `Kill(entireProcessTree)` path where supported; keep a truthful `StopUnconfirmed` state when the device is offline or does not acknowledge. Local files remain untouched.

5. **Customer lifecycle surfaces**
   - Normal project lists, switcher, current-project resolution and project settings must hide deleted projects and clear a now-invalid selected project.
   - Add an Org Owner Trash list and Restore action; System Admin gets an explicitly scoped operator lifecycle path. Do not expose Trash to Project Admin or Org Admin.
   - Keep deleted project names/content available only to authorized lifecycle readers during retention; never expose LocalRoot or credentials in Trash summaries.

6. **Purge worker**
   - Add a scheduled worker analogous to `ExpiredRecordsCleanupService`, but using exact `PurgeAfterUtc`, a per-project lock/concurrency guard, bounded batches and idempotent retries.
   - Purge must handle Releases/CandidateSnapshots and external RepoId references before deleting Project. Preserve AuditEvent retention policy without preserving project content.
   - A purge retry must be safe after partial progress; ideally make each project purge one transaction where database size permits.

## 4. Data and security decisions required before migration

- **API tokens and invites:** recommended safe default is revoke all project API tokens and expire pending ProjectInvites on soft-delete; do not reactivate them automatically after restore. A restored project owner can issue new credentials/invitations explicitly.
- **ProjectRuntime:** preserve bindings/LocalRoot for restoration, but make them unusable while deleted. On restore, they may be shown as online/offline and require explicit revalidation before new project commands.
- **Running commands:** distinguish server command state from actual process state. Pipeline cancellation already invalidates subsequent progress heartbeats and triggers daemon-side native turn cancellation/await; interactive Chat has its own `ChatAbort` control command. PR #374 propagates a delivered local CancellationToken into `RunReviewCheck` and waits for the check process to exit, but `RunReviewCheck` still has no server progress/control cancellation channel. None of these paths stores a generation-bound process-exit acknowledgement on the original command row. Define whether to keep `Cancelled` as the request state and add `StopAcknowledgedAt/StopOutcome`, or introduce explicit `CancelRequested` → `Cancelled/StopUnconfirmed` transitions. Extend the stop request to command kinds with no progress channel; do not infer process exit from Harness token revocation.
- **Cross-project Repo/Path ContextSection references:** the project row must remain as a tombstone during the retention window. Before final purge, decide whether purge is blocked until references are re-scoped/removed or whether a specific reference-cleanup/tombstone policy is approved. Never broaden the context scope.
- **Purge failure:** specify whether a project past its deadline remains in Trash with a PurgeFailed status or is hidden from customer Trash while operator diagnostics record failure.

## 5. Mandatory verification matrix

- Org Owner and System Admin can delete/restore; Project Owner/Admin and Org Admin cannot.
- Delete works with and without Release/CandidateSnapshot history; all records remain recoverable before deadline.
- Normal project lists, direct GET, Task/Context/Decision/Release/Report APIs, API tokens, MCP and pipeline execution are denied while deleted, including code paths that use `IgnoreQueryFilters`.
- PostgreSQL runtime-role tests prove both EF filtering and raw RLS isolation for Project and all project-scoped tables; lifecycle access succeeds only for the exact authorized project.
- Pending commands are Cancelled before another claim; Running command tokens are revoked; Pipeline progress-conflict propagation is exercised; late completion cannot mutate pipeline/release/task state; any displayed “process stopped” state is backed by an explicit daemon acknowledgement, otherwise it remains unconfirmed.
- Restore before deadline reactivates retained data without silently restoring tokens/invites; restore at/after deadline is rejected.
- Purge runs once at the exact deadline, handles Release/CandidateSnapshot and Repo/Path references, is retry-safe, and does not delete or modify any workstation directory/worktree.
- Concurrency tests cover simultaneous delete/restore, delete vs enqueue/claim, delete vs ReleasePrepare/Publish, and purge vs restore.

## 6. Out of scope

- No SaaS billing, subscription, seat or control-plane changes.
- No workstation filesystem deletion or cleanup command.
- No automatic migration of project ownership/membership.
- Pipeline and interactive Chat have bounded stop propagation, but a generic exact-generation daemon stop/ack and persisted process-exit confirmation remain separate work.
