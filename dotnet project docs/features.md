# Feature index

Current shipped behavior and explicitly incomplete product areas. This is a behavior index, not an implementation roadmap.

Architecture and trust boundaries: ProjectBeacon-design-doc-v3.md.  
Current product reorganization audit: ../docs/product-functionality-audit-and-reorganization-plan-2026-12-04.md.  
Pipeline contract: task-pipeline-local-agents.md.  
Workstation/MCP contract: mcp-host.md and ProjectBeacon.Application/Devices/WorkstationCommandCatalog.cs.  
SaaS/operator scope and remaining commercial gaps: ../docs/saas-operator-foundation.md.

## Current navigation and target information architecture

The current `main` shell still uses Operate / Intelligence / Planning / Govern and the flat mobile More menu. Open PR #356 implements the target Workspace / Project Knowledge / Delivery / AI & Runtime / Administration grouping consistently across desktop drawer, mobile More and Ctrl+K, while preserving the four pinned mobile destinations without duplicates. Exact-head Linux/Windows/macOS CI passed; browser/mobile screenshot verification remains open. Existing routes, deep links and permission conditions are unchanged. `/settings` already groups Preferences, Account & Security, AI/Chat defaults and optional Organization Data Export; Agents separates User/Project scopes; Workstations and Project Settings already have nested tabs. Keep provider connections user-owned, MCP project-owned, workstation consent/device settings owner-controlled and ProjectRuntime binding project-scoped.

## Product model

ProjectBeacon is a hosted, multi-tenant project operating system for mixed human and local-agent development.

- Current persistence: an Organization (`Org`) owns members, invitations, projects and entitlement/subscription state. Approved target product model (not yet implemented): Personal workspaces for solo developers and Team workspaces for collaboration share this tenant/project/task model; subscription belongs to a workspace and payer/payment method belongs to a User.
- A Project is the main customer work scope and contains tasks, project knowledge, labels, milestones, releases, project policies and runtime bindings.
- A user owns agent configuration, model registry, provider connections and enrolled workstations.
- A workstation is a user-owned machine running beacon client. It owns the working tree, native agent runtime, local model process and workstation-local credentials. A user-owned workstation may be explicitly attached to a project as a shared runtime; this does not transfer device ownership or expose its local root, credentials or private settings to other project members.
- The Web/API/Worker hosts do not read user project disks, host agent turns or execute user project code.
- The separate Control Plane is for platform operators. It is not part of customer navigation.

Customer self-hosted deployments and self-host licensing are not supported product paths.

## Workspace and project work

Customer routes: /dashboard, /board, /backlog, /task/{taskId}, /chat.

- Dashboard — operational overview of active work, attention items, active pipeline, workstation health, host load, recent activity and project brief.
- Board — Kanban view of project tasks and status changes.
- Backlog — tabular/list-oriented view of the same task set, with task creation and project metadata.
- Task Detail — central task workspace with task description, status and priority, version impact when release management is enabled, steps, phases, subtasks, pipeline sessions, review verdicts, Git landing/sync actions, discussion, review notes, task context and workspace artifacts.
- Task relationships — dependencies and subtask hierarchy are represented in the task/application contracts.
- Discussion — human comments on a task.
- Review Notes — structured review material stored on the task; distinct from ordinary discussion.
- Task Workspace — durable task sections, agent reports and human notes, read by agents through workspace MCP tools.
- Attachments — task file upload/list/read/download, stored in PostgreSQL with content validation, quotas and scoped agent grants. Individual removal, malware scanning/quarantine and expiry are not implemented; Task deletion cascades attachment metadata and payload. The UI shows creator type but not the uploader's identity. See task-attachments.md.
- Task steps — lightweight checklist items within a task.
- Milestones and labels — task classification and planning metadata.

Board and Backlog are two views of one task domain. They are intentionally not separate task stores. **Approved target, not yet implemented:** accepting a direct project invitation should create `ProjectMember` without automatically adding `OrgMember`. Current `AcceptInviteHandler` still creates `OrgMember(Member)` when the invite recipient has no membership in the project's organization, so project-only invitations are not yet independent of organization membership. Project task access does not require workstation ownership. Any authorized Project Member can work on tasks and, when Pipeline Execute is allowed, use an attached shared runtime within the existing task/session scope and workstation command/MCP allowlists; attachment does not transfer device ownership, expose local roots/credentials or grant unrestricted shell access. Each task is pinned to one workstation after its first execution; the first-run executor selection was hardened by merged PR #321: automatic assignment occurs only when exactly one eligible online workstation exists; when several are eligible, an explicit DeviceId is required, and existing task pins are never silently rerouted. An explicit post-pin migration flow remains open: the task branch/worktree metadata and unpushed WIP commits are local to the pinned workstation, so a safe transfer requires source stop/lock, verified Git bundle + metadata import, target readiness and an atomic generation-fenced pin change. Effective-access runtime revocation and owner-authorized exact detach are implemented by merged PR #330: when a user loses their last effective project access, the project's runtime binding is revoked, pending commands are completed as failed, and command-bound credentials are revoked; a device owner can detach their exact binding without a general Project/Read grant. Local files and task worktrees remain on the device. The separate post-pin migration gap remains: an active task's local branch/worktree and WIP commits must be transferred and verified before its immutable `PipelineDeviceId` can be changed.

## Task Attachments

Attachments are stored in PostgreSQL with per-file size, per-task/per-project count and project byte quotas, bounded concurrent upload, signature-derived content type, rejection of common executable/archive/HTML/SVG types, and safe non-inline downloads (only verified raster images preview inline). Metadata lists do not load payload bytes; reads are bounded. **Not implemented:** per-file delete API/UI, antivirus/malware scanning or quarantine, expiry/retention purge, and content-level deduplication. Individual files currently remain until the containing task is deleted. Define delete authority/retention, scan/read-gating, legal-hold and project-scoped hashing policies before changing the schema.

## Project activity history

No customer-facing project Activity/Timeline feed or cross-resource query exists. The Control Plane `/admin/audit` is a separate operator-only security ledger: `IAuditReader` requires `AuditRead`/`AuditExport`, reads through an explicit unscoped operator context, and returns append-only `AuditEvents`. Events contain allowlisted scalar metadata but may include internal IP/User-Agent/TraceId and have no customer retention policy. Select producers cover identity/governance/policy/runtime/release actions; ordinary Task lifecycle/status/sub-stage/dependency/step changes, TaskComment additions and most Workspace writes are not comprehensively instrumented.

Task Detail's `PipelineActivityPanel` renders the latest mutable `ActivityJson` snapshot for one PipelineSession; Content History is revision/restore for one target. Neither is a project-wide chronology. TaskComment and TaskAttachment have creator/time metadata; ContentVersion has target/revision/changed-by/time; ReviewVerdict lacks actor identity; Workspace has current creator/revision metadata but no per-append author/history. Do not copy content bodies, prompts, tool payloads, diffs, secrets, IP/User-Agent/TraceId or local paths into a feed.

Dashboard Recent Activity is a task list based on `CompletedAt ?? CreatedAt`, not last modification. TaskItem has no general UpdatedAt, so in-progress edits and Pipeline work do not update that date; reopening/cancelling can clear CompletedAt. PR #363 proposes renaming it Recent Tasks and labeling Created vs Completed, but does not add a real event stream.

A future customer feed needs a separately authorized Project/Read-scoped activity projection with per-target read checks, safe actor display, type/category/date filters, cursor pagination, retention/deletion rules and explicit event producers. Use curated metadata pointers to ContentVersion/Comment/Attachment/governance events; keep Content History and Pipeline Activity as the detailed source views. Mark event coverage as incomplete until all relevant state-change paths are instrumented.

## Pipeline and model analytics

No project-wide outcome/retry or model-usage report is implemented. Task Detail shows per-task Pipeline sessions and latest activity/failure, but the underlying data is not sufficient for reliable success rates or cost analytics.

- `PipelineSession` records one Planner/Actor/Review turn, its `ModelBackendId`, status, timestamps, failure reason and one mutable latest ActivityJson snapshot. It has no normalized terminal outcome, close reason, retry parent/ordinal or token/cost/context/generation metrics.
- `Closed` is ambiguous: an Actor may report a result and close successfully, but a clean workstation command can also close the session without `subtask_report_result` while the subtask is marked Failed. Cancellation, ForceClose and recovery paths also close sessions. Do not count `Closed` as success.
- Retry creates a new session row without `RetryOfSessionId` or attempt number. `Subtask.ReopenCount` counts explicit review reopens; `PrepareRetry` is a technical retry path and does not increment that counter.
- `ChatSession` stores nullable cumulative device-reported usage totals, but no provider/model identity or immutable per-turn events. `EvalRun` stores a model label and token/turn/pass-fail metadata but no provider/cost/context/generation; missing token fields currently become zero through `ReadInt`. Ordinary Pipeline sessions have neither usage nor an immutable provider/model snapshot.
- Context Cost Report compares paired Eval runs for one selected task; it is not a project-wide usage report. Chat, Eval, Pipeline and Review must remain separately attributable until their semantics are compatible.

Before analytics, add explicit terminal outcomes and close reasons, immutable retry lineage, and source-attributed usage events with exact model/provider provenance. Preserve unreported values as null, distinguish reported vs estimated costs/currency, and never store prompts, transcripts, tool payloads or credentials in analytics. Aggregate only after the source contracts are stable.

## Project Knowledge and review

Partially consolidated. Context contains Sections, Compiled Brief and Constraints; Decisions remains a separate route; Inbox is a separate route with revision-bound proposals in its main list and legacy Context/Decision/Constraint review in a secondary panel. Open PR #367 improves discoverability with per-type counts, automatic expansion when actionable legacy items exist, and source-correct local timestamps; it does not create one chronological queue. The shell's target Project Knowledge grouping is implemented by open PR #356, while current main still has the old navigation groups. Review authority is intentionally per resource: Human project members may approve/reject NeedsReview Context drafts with exact expected-revision checks and content/audit history; Decision and Constraint governance requires Project/Org Owner/Admin. A future unified overview should aggregate cards/adapters, not merge entities or weaken permissions; source pages remain authoring/detail/history views until duplicate shortcuts can be safely retired.

## Dashboard Pulse

The project brief must use only exact Project-scope, Reviewed Context sections. Do not fall back to NeedsReview drafts or Repo/Path/Task-scoped guidance when a Project section is empty. This invariant is implemented in open PR #372; exact-head Linux/Windows/macOS CI passed. It is intentionally separate from Context editing/review and task compilation.

## Project-wide search

Not currently implemented. The Ctrl+K CommandPalette is navigation-only; MCP search_code searches local source files, not database content. The approved v1 scope is per-project deterministic search over Tasks, Context sections, Decisions, enabled Releases and authorized Reports, with per-source read checks, review-state visibility, bounded snippets/results and direct navigation targets. No RAG/embeddings or separate index is required initially. Comments, attachments, Workspace sections, proposals, Agent Results and local code remain out of scope until separate provenance/retention rules are defined.

## Delivery and Milestone analytics



No project-level throughput, lead-time or cycle-time report exists. Roadmap displays current milestone progress and release state. Saved Reports are manual point-in-time snapshots of current Todo/InProgress/Done task counts, open/closed milestones and ready/in-flight task IDs; they are not historical transition telemetry.



Milestone history is more complete: Close/Reopen and content updates write revisioned ContentVersion snapshots including ClosedAt and linked TaskIds, so milestone close/reopen intervals can be reconstructed from retained versions. Task content history stores Description/ReviewNotes only, not Status/SubStage/CompletedAt. ChangeTaskStatusHandler and ChangeSubStageHandler update current state without appending a transition event; FinishWork's optional `work.finished` audit event is coarse and its ContentVersion also omits state. Pipeline Close/Cancel/Reset can change task status, and CompletedAt is cleared on rework/cancellation. There is no StartedAt or immutable task-state history.



A reliable trend view requires an append-only TaskStateTransition written atomically with every successful status/sub-stage change, including source, actor, reason, timestamp and the milestone association at that time. Define throughput, lead time, cycle time and reopened-cycle semantics first; pre-instrumentation history must be marked Partial/Unknown rather than inferred from current rows or old report snapshots. Reuse milestone ContentVersions; do not add a duplicate milestone event store.

## Delivery overview

Not currently implemented as a unified read-only project view. PR #388 (exact-head Linux/Windows/macOS CI passed) is the current per-task typed-proof superset: it carries PR #358's immutable external `RemoteLandingProofDto` and adds `LatestReviewRun` (`ReviewRunProofDto`) to `PipelineStateDto`. The ReviewRun DTO is exact-project/task scoped and exposes status, reviewer type, timestamps, check/landing booleans and checked source/tree/base SHA, while omitting findings, local artifact/transcript references, actor/device IDs and command hash. It represents the latest run only; consumers must inspect status and proof booleans. After review, delivery branches into either local GitLand `LandingAttempt` (Preview/Execute/Revert and post-merge check evidence) or external GitHub PR flow (`forge_read` live before merge, immutable `RemoteLandingProof` after the pinned workstation verifies the merge). These are alternative routes, not mandatory sequential stages. Task Detail still shows only the latest LandingAttempt/ReviewRun, not a full historical evidence list. `forge_read` pre-merge results include `collectedAtUtc` and can be preserved as raw ToolResult parts in bounded `PipelineSession.ActivityJson`, visible in Task Activity; this is not a dedicated typed PR snapshot/history with an independent freshness lifecycle. PR #388 does not provide project aggregation; integrate #388 as the superset and close overlapping #358.

Task-to-Release is represented by one optional TaskItem.MilestoneId → Milestone.ReleaseId; Hotfix tasks use HotfixSourceReleaseId, and unlinked tasks remain Unassigned. Roadmap stores Release Candidate, publication tag and deployment workflow/version/SHA. The immutable ReleaseCandidateSnapshot JSON already has schemaVersion 1 and captures task/milestone content, task status, state/content revisions, checklist state and version-impact declarations/warnings plus candidate/base/prepared SHAs. It does not capture per-task ReviewRun/LandingAttempt/RemoteLandingProof ids, PR number or merge SHA. The candidate snapshot is read internally by Publish/Hotfix handlers but has no customer read DTO; ReleaseDto/Roadmap do not expose CandidateSha/TreeSha/manifest or snapshot warnings. ReleasePrepare records missing/unconfirmed Version Impact as warnings and does not hard-block non-Done task statuses; whether warnings should block or require explicit acknowledgement remains a policy decision. Evidence linkage must validate target branch and exact-SHA continuity; an ID reference alone does not prove that the task's change is included in the Candidate.

A future read-only overview should aggregate ReviewRun, either landing route, exact-head PR/check snapshot with observed-at freshness, explicit Milestone/Release or Unassigned status, ReleaseCandidate evidence and deployed SHA. It must distinguish unknown/stale/mismatched evidence from verified delivery. Task Detail remains the per-task action surface; Roadmap remains the Release/Publish surface. Do not create another merge, GitLand Execute or Release Publish path.

## First-run readiness

No unified customer readiness checklist exists. Existing inputs are distributed: Workstations (enrollment, heartbeat, Probe and default roots), Project Settings → Project Folder (project-specific ProjectRuntime binding), Agents (template/mode, model registry, role bindings, execution profiles and runtime diagnostics), Provider Connections (provider/model and safe HasApiKey metadata), Project MCP definitions, workstation MCP consent and profile tool grants. A future checklist should aggregate these sources without duplicating their settings, distinguish configured from runtime-verified, link to the relevant setup pages and remain optional/non-blocking. Never disclose LocalRoot or credentials. A saved provider key alone does not mean a test request succeeds.

## External Provider and MCP diagnostics

No separate connection-test/health surface exists. Workstation Probe covers local host dependencies and native runtime only.

Provider Connections is user-owned List/Save/Delete and exposes safe `HasApiKey` metadata. The encrypted key is returned only through the device-authenticated provider-connections route, but the handler returns all connections for the device's UserId to **any non-revoked enrolled device belonging to that user**; it is not pinned to one workstation or project. NativeAgentProviderService resolves the user-owned connection when a real native Chat/Pipeline provider session opens. OpenAI-compatible and Anthropic adapters test it only by sending a real streaming generation request and intentionally sanitize remote error bodies. No independent Test action or persisted last-tested status exists. A saved key/model/base URL is only configuration presence, not verified access. Pipeline role bindings have a separate ownership constraint: SetRoleBindingHandler currently accepts any backend owned by a direct ProjectMember, but LaunchSessionHandler does not check that backend owner's UserId matches the pinned ProjectRuntime device owner. The daemon fetches provider credentials for the device owner, then combines that owner's ProviderId connection with the model id from the bound backend. Until an explicit audited sharing contract exists, runtime launch should fail closed on owner mismatch before the initial task pin and on each subsequent role launch; never copy another member's key to the selected device.

Project MCP definitions are project-scoped and encrypted. Secret values are released in a short-lived harness token only for an active device-bound command with a live ProjectRuntime binding. Chat requires workstation master consent and matching device-local approval before secrets are included; Actor additionally requires exact subtask tool grants and task pinning to that device. Stdio startup performs initialize/initialized/tools/list; Streamable HTTP obtains tools/list (legacy initialize fallback as required). Startup does not invoke arbitrary tools. Failures are observed during the real Chat/Actor startup; optional Chat servers may be skipped, while a required Actor server failure prevents the subtask from proceeding. No persisted per-project-server/per-device health status or last-tested time exists.

A future optional diagnostic should use a selected owner device for Provider and a selected authorized ProjectRuntime/device for MCP. Provider tests need a fixed bounded no-context completion request with a billable-token warning. MCP tests should perform protocol initialization/tools listing only and reuse the exact current workstation consent and local fingerprint approval gates; never call tools as a health check. Return only normalized status/failure category/tested-at and configuration/device fingerprints. Keep transport health separate from effective grants/consent. Never expose or persist keys, headers/environment values, raw response bodies, prompts, tool results or local paths. Invalidate results when the provider/model/key/base URL, MCP descriptor/secret/enabled state, workstation consent/local approval or device changes. Keep readiness optional and non-blocking.

## Unified Notifications / Attention

Not currently implemented as a durable feed. UiNotificationService provides transient Snackbar feedback; MainLayout shows an Inbox-only count plus separate Pipeline and workstation status indicators. The Inbox remains the workflow surface for proposal/context review. A future Attention feed should store per-user references to authorized source records, preserve read/dismiss state and deduplicate events; it must not expose raw AuditEvents or duplicate source actions.

## Task pipeline and agent execution

The task pipeline has Planner, Actor and Review roles.

- Planner creates subtasks; it does not implement them or launch Actors directly.
- Actor executes one assigned subtask at a time for a given task. The server advances the queue after command completion.
- Planner can be woken at configured checkpoints or when the Actor queue is empty.
- Review examines task requirements and subtask artifacts, then approves or reopens a subtask with a fix note.
- The task can be closed after approval. Force-close is a separately privileged and audited path.
- Failed sessions retain diagnostics and can be retried as new attempts.
- Pipeline status exposes queued/running/waiting/completed/failed session lifecycle, timestamps, failure reason and activity snapshots.
- Pending user forms suspend applicable idle/absolute timeout accounting until answered.
- Pipeline turns have a server lease and workstation absolute/no-progress limits.
- Pipeline sessions execute on an online enrolled workstation through RunPipelineSession and NativeAgentRuntime. The Worker does not run the pipeline.
- Subtask profiles define behavior/mode/tool/path policy; effective profiles are snapshotted on the subtask.
- AllowedMcpTools and AllowedPaths are conveyed to the Actor and are enforced by the API-backed MCP tool boundary described in mcp-host.md. Empty lists mean unrestricted for that scope dimension.

Current detailed contract: task-pipeline-local-agents.md. UI components include TaskPipelinePanel, TaskWorkPanel, TaskSubtaskCard, PipelineActivityPanel, PipelinePendingFormsPanel and PipelineDialog. Task Detail also provides an Agent Results & Findings tab for shared Planner/Actor/Review reports and verdict notes.

## Daemon command cancellation and process acknowledgement

There is no generic stop/ack protocol for workstation commands. Chat has a dedicated `ChatAbort` Control-lane command that cancels the active turn, waits for runtime abort/service shutdown and then completes the abort command. Pipeline cancellation uses exact-generation progress rejection to cancel the local turn and kill/wait child processes, but the server marks the original command Cancelled before receiving any process-exit acknowledgement. The progress endpoint accepts only `UpdateClient`, `RunPipelineSession`, `ChatPrompt` and `ApplyProposalPatch`; only Pipeline has state-aware rejection-to-abort behavior. `RunReviewCheck` can be marked Cancelled while its local process continues; PR #374 adds kill/wait when its local token is actually cancelled, but does not wire server cancellation to that token. Runtime access revocation invalidates Harness credentials and cancels Pending rows, not Running local processes. Lease recovery is a stale-command policy, not proof of process exit. A future unified protocol must be bound to exact CommandId + Generation and persist StopRequested, StopAcknowledged or StopUnconfirmed/Unknown; uncertain side-effecting commands must not be blindly re-queued. See the 2026-12-07 audit journal entry.

## Chat and native agent runtime

Customer route: /chat. A global ChatDock is also hosted in MainLayout.

- Chat supports persistent sessions, streaming text/reasoning/tool parts, model selection, usage/context display, Plan/Act switching, reasoning effort, interactive forms, abort and retry. A new Chat session uses an online, non-revoked ProjectRuntime owned by the requesting user; it never creates the session on another member's workstation because provider connections are private to the workstation owner. If the project has only other members' runtimes attached, the UI directs the user to attach their own workstation in Project Settings. **Visibility policy remains unresolved:** ChatSession has ProjectId/DeviceId but no creator identity; list/get/parts/rename/archive are project-scoped and ignore request UserId, while SendChatPrompt requires the session device owner. Until private-vs-shared Chat semantics are chosen, project members can read/rename/archive each other's project sessions but cannot send from another member's device. No policy change is included in PR #393.
- ChatPane and the underlying `ChatSession` are shared between the full `/chat` page and ChatDock; Open full chat deep-links with the exact current sessionId, so the conversation is continued rather than copied. Host state is still separate: both load model registry/preferred model and maintain their own selected-session/poll controller. Dock does not auto-select a session when opened; it keeps its own last selection. While closed it does not fetch session/parts but continues waiting-pipeline attention/recovery polling; it is hidden on `/chat`, so it does not concurrently poll the same visible session, although the hidden waiting-task query continues unnecessarily. Dock injects current route/page label and, on Task Detail, TaskId into each prompt; the open panel shows a Context chip but has no opt-out toggle. Open full chat passes only sessionId, so the TaskId context is not carried into later prompts in `/chat`. It supports Send/Abort/Create/select, but not Retry/Rename/Archive; failed/aborted recovery and history management remain in the full page. Add host-parity tests for context handoff, same-session continuation, selection and hidden polling before reducing or consolidating the host controllers.
- ChatDock adds the current page and authorized Task context to prompts and displays Waiting Pipeline tasks. However, OpenFullChat preserves only the sessionId; Task context is lost for subsequent prompts after handoff to /chat. Dock also continues polling Waiting Pipeline tasks while hidden on /chat because its loop checks visibility after the refresh.
- Target: /chat is the only full session/history workspace; ChatDock remains a compact contextual composer/status entry point. Preserve the same session and re-authorize Task context through the full Chat route, extract one shared controller/state owner, and pause Dock polling while the Dock is hidden.
- NativeAgentRuntime runs locally inside beacon client and implements the IAgentRuntime contract.
- The runtime composes a session store, turn coordinator, context builder, model-step runner, provider service, tool catalog, tool coordinator and tool executor.
- Configured Anthropic and OpenAI-compatible provider paths and local models served through the workstation model proxy are supported by the native provider layer.
- Provider errors, usage, tool calls, live deltas and session state are surfaced back to the Web UI.
- Context compaction has a bounded retry for provider context-length rejection.
- The server does not host the agent loop or expose an inbound workstation execution port.

ChatDock simplification and the single-primary-chat workflow remain an identified UI consolidation item.

## Execution identity and model ownership

Pipeline role bindings can refer to user-owned backends. PR #389 adds an exact owner check before first Planner pin and every later Planner/Actor/Review launch: backend UserId must equal the selected/pinned workstation owner. Runtime launch must use the backend owner's credentials and local model assets; binding a backend to a project must not copy those credentials to another member's workstation. The PR remains open pending exact-head cross-platform CI.

## Agents, models and runtime configuration

Customer routes: /settings/agents, /settings/workstations, /settings/connections.

- Agent templates and profiles are user-level configuration.
- Agent Profiles include behavior instructions, mode, tool/path policy and supported command policy.
- Pipeline role bindings map Planner, Actor and Review roles to configured models.
- Model registry is user-level. Backend types include FreeToken, LlamaCpp and OpenAiCompatible.
- Provider connections hold configured provider endpoints/credentials; secrets are protected at rest.
- Task Kinds define task types and optional phases.
- Project MCP Servers configure project-level tool servers and approvals.
- Workstation registration creates an enrolled device token shown once.
- Workstation inventory exposes online state, last heartbeat and device revocation.
- Workstation configuration includes project/model roots, model runtime paths, command policy, project MCP server permission, pipeline timeout settings and context response reserve.
- FolderPicker is the primary UI for selecting local paths; advanced path fields remain available.
- Probe reports workstation prerequisites/runtime diagnostics. Supported tool installation is allowlisted.
- Model runtime actions include proxy status, reload/unload, model swap/residency and host load visibility.
- Workstation client updates are checked and installed through the signed-off update flow.
- Workstation command history is available for operational diagnosis.
- The model registry and desired llama-swap configuration are controlled by ProjectBeacon; manually authored llama-swap YAML is not the source of truth.

The Agent UI still combines several distinct scopes (user configuration, project MCP configuration, runtime application and workstation diagnostics). Consolidating the presentation must preserve these boundaries.

## Project Knowledge and governance

Customer routes: /context, /decisions, /inbox.

- Context contains project context sections, version history, restore, deleted-content recovery and AGENTS.md export.
- Project Description is a revisioned project-level target and is edited through Project Settings.
- Constraints represent project rules and have lifecycle actions such as activation/rejection and revision history.
- Decisions support creation, acceptance, deprecation, superseding and revision history.
- Proposals provide revision-bound proposed changes, rationale, conflict detection, comparison against the base revision, acceptance/rejection and audit history.
- Proposal Inbox also presents legacy reviewable ContextSection drafts and proposed Decision/Constraint records. These are legacy domain flows that must not be deleted until their scenarios and histories have been safely migrated.
- Proposal policies are configured per project; auto-application is constrained by project policy and agent profile.
- Revision restore creates a new revision; history is not rewritten.

Context, Decisions, Constraints and Proposal are related but remain different domain types with distinct authorization and lifecycle rules.

## Roadmap, Git and release delivery

Customer routes: /roadmap and /reports; task-specific delivery details are in /task/{taskId}. Git/version policies are in /project/settings.

- Milestones support create/update/delete, close/reopen and association with tasks.
- Releases support target version/branch, milestone association, release status, preparation/verification and publication.
- Hotfix tasks can be created from a published/deployed release; forward-port is represented as a linked task.
- Project Version Policy supports configured version scheme, component count/calendar format, tag pattern, prerelease policy, sources and deployment version endpoint.
- Task version impact can be declared by an agent and reviewed.
- Git policy supports AutoSync, autonomy level, dirty-checkout behavior, revert policy and protected path/change-size constraints.
- Git Sync can inspect or fast-forward the configured repository under project policy.
- Task branch workflows use task worktrees and daemon-authorized Git identity. Each task's `PipelineDeviceId` is immutable after first pin. The daemon stores `beacon/task/{taskId:N}` as a local worktree under its WorktreeRoot with a `.beacon.json` sidecar; completed Actor turns preserve changes as local commits, which are not guaranteed to have been pushed to origin. There is no post-pin migration operation. Never change the pin alone: a future migration must stop/fence the source, transfer and validate the task Git objects/ref and metadata on another ProjectRuntime, run target readiness checks without copying device credentials, then atomically move the pin and preserve the source for rollback.
- Native Git tools include bounded git_info, git_commit, git_integrate, git_publish and git_pr operations. git_publish creates/returns a task PR but does not merge it.
- forge_read exposes bounded read-only PR/review/check feedback for the daemon-authorized task branch.
- GitLand performs server-authorized Preview, Execute and Revert for reviewed task-branch landing.
- ReleasePrepare and PublishRelease prepare/verify release candidates and create explicitly authorized immutable publication tags; release workflow and configured deployed version/SHA are observed.
- Reports supports generated and persisted reports. ContextCostReport compares measured/estimated context use for selected task runs.

The complete user-facing visibility from task branch through PR/checks/GitLand to release is spread across Task Detail and Roadmap. A unified read-only Delivery overview is not currently present.

## Organization, account and customer billing

Customer routes: /settings, /billing, /organization, /projects/new and /project/settings.

- Account supports password change, authenticator setup/disable, appearance, timezone and default chat model preferences.
- Authentication includes invite-only registration, login, forgot/reset password and invitation redemption.
- Project Settings supports project list/create/select/delete, project name/description, content history, Git policy, version policy, proposal policy, project folder/runtime binding, Git sync, members/invitations and labels. The New Project wizard currently offers the active organization or creation of a new one; it does not yet let a user choose among multiple active organizations they manage, although the CreateProject handler rechecks exact Org Owner/Admin authorization for the submitted organization.
- Approved project deletion contract (not yet shipped): deleting removes the project from active Beacon, never from a user's PC. Keep Beacon data for a 30-calendar-day soft-delete/recovery window, then purge server-side. Only Organization Owner/System Admin may initiate or restore; Project Admin/Org Admin cannot override lifecycle policy. Release history is retained during the recovery window. Current `DeleteProjectHandler` still performs a hard delete when no Release exists, rejects projects with Release history, and authorizes `Project/Administer`. Project soft-delete will require active-project visibility to be enforced by both EF filters and PostgreSQL RLS, not only a Project flag; the current project-scoped child filters/policies do not test parent lifecycle. `WorkstationCommand` rows are not FK-linked to Project and require explicit pending cancellation / running stop-ack handling before purge. Tokens and invites must be unavailable during Trash, with restore behavior explicitly defined. Local roots, folders and worktrees are never deleted or cleaned up by a workstation command.
- Label taxonomy is readable by project members; create, rename, delete and path-prefix writes require Project Administer in Application handlers. API-token reads remain limited to the TaskRead capability.
- Project Members supports project-scoped invitations, Owner/Admin-gated roster visibility, invitation/revocation controls, member removal, and changing Member/Admin roles. Any change to or from Project Owner requires a Project/Org Owner or system administrator; the last Owner cannot be demoted, and disabled users cannot be promoted to Owner. Owner invitations are limited to organization/project Owners or a system administrator; the inviter must retain the required authority when a pending Owner invite is accepted or used for registration.
- Customer `/billing` currently provides a tenant-bound read-only view of manual Org invoice records and a browser print view. Control Plane includes the provider-neutral BillingPlan catalog, manual invoice lifecycle and atomic/idempotent Alpha→Production conversion to a ManualInvoice subscription. These are operator Alpha controls, not customer checkout or payment collection. `OrganizationEntitlements`, `OrganizationSubscriptions`, `BillingInvoices` and `BillingLedgerEntries` are OrgId-scoped; there is no Personal/Team workspace type or User payer link. `IBillingProvider`/resolver/checkout/webhook and payment-method ports are defined, but no provider adapter/resolver or payment-method store is registered/implemented; there is no customer checkout/portal/webhook, funds verification or reconciliation flow. Prices/provider/licensing units remain undecided. Current `members` entitlement counts OrgMembers plus pending OrgInvites only. ProjectInvite creation does not reserve; acceptance rechecks Org capacity for a non-OrgMember but creates OrgMember.Member and can expire a matching pending OrgInvite; direct AddProjectMemberHandler creates ProjectMember without the capacity check. The target needs a deduplicated atomic reservation across OrgMember, ProjectMember and pending Org/Project invitations, plus a separate User payer relationship and an in-place Personal→Team conversion.
- A Paid manual invoice status records an operator-entered external receipt reference; it does not mean ProjectBeacon verified funds or collected payment.
- Organization ZIP export v1 is available to authorized organization Owners/Admins from Settings. The export has explicit inclusions/exclusions and does not include credentials or internal security/audit data.

Customer Organization Management is available at `/organization` for an actor with an authorized active-organization tenant scope. Organization Owner/Admin can edit the profile, enumerate the member roster, manage Member/Admin roles and invitations, grant or transfer Owner only when authorized, remove members, and download the organization ZIP export. An Org Member with direct ProjectMember membership can read the organization profile and can leave; member roster Login/Email and management controls remain Owner/Admin-only. Organization self-leave is available unless it would orphan the last active Owner. Removing or leaving an organization does not cascade independent ProjectMember rows; any remaining project access continues to be governed by the project's own membership. In invite-only SaaS mode, customer organization creation remains operator-managed; global account disable is also operator-only. **Tenant-scope limitation:** an ordinary Org Member without any ProjectMember does not receive organization-only tenant scope and therefore cannot open `/organization`, even though the general authorization policy recognizes Org metadata read. This contract mismatch remains tracked in the product audit; the tenant/RLS boundary is not broadened by the UI.

**Owner-invite authorization is enforced in Application handlers.** Organization Admin cannot grant Org Owner; Project Admin cannot grant Project Owner unless the actor is also an Owner through the project or owning organization. Both logged-in acceptance and invite-token registration revalidate that the inviter still exists, is enabled, and retains the required Owner/system-admin authority. This customer authorization contract is independent of operator Control Plane step-up.

## Operator Control Plane

The operator interface uses a separate host, authentication boundary and ControlLayout. Current routes include:

- Organizations — provision organizations, invite owners, inspect organization metadata, memberships/invitations/projects/workstations and manage Alpha entitlement lifecycle where authorized.
- Operators — assign/remove persisted operator role keys.
- Operations — metadata-only service heartbeats and operational overview; restricted container log tails are provided through the OpsAgent/DockerLogProxy path in the current single-VPS topology.
- Billing Plans — provider-neutral product plan catalog.
- Invoices — manual invoice creation and lifecycle changes.
- Audit — append-only audit events and filters.
- Security — TOTP elevation/recovery controls.
- Email — platform SMTP configuration.

Privileged mutations require operator permissions and current TOTP step-up as configured. Control Plane routes and cookies are not exposed through the customer host. No impersonation or arbitrary database console is part of the product UI.

## CLI, MCP and background services

- beacon client enrolls, heartbeats, polls device commands, hosts NativeAgentRuntime and local model lifecycle, performs workstation operations and reports runtime health.
- beacon mcp is stdio only. Local file/index tools operate under the supplied project root. Control-plane tools use the authenticated /v1 API path and fail closed when API credentials are absent.
- MCP tools cover project tasks, task steps/comments/dependencies, context compilation, decisions, constraints, milestones, labels, reports, model/pipeline operations, workspace operations and supported Git/Forge interactions. Full tool inventory and authorization semantics are in mcp-host.md.
- Native harness command execution is separate from the MCP server shell surface. It uses a local command policy, argv execution, path/symlink validation, reduced environment, timeouts, output caps and session worktrees. A worktree protects the original checkout and bounds Git changes; it is **not an OS sandbox**: `run_command` child processes retain the workstation user's filesystem/network permissions. Approved stdio Project MCP servers are a separate trust path and also run with workstation-user OS permissions; their initial working directory and tool-name grants do not sandbox their process. Use a dedicated low-privilege account or container with explicit mounts/network rules when stronger isolation is required. See `SECURITY.md` for the full boundary.
- ProjectBeacon.Worker handles expiry and stale command recovery/lease processing; it does not execute agent turns or workstation commands.
- ProjectBeacon.OpsAgent and DockerLogProxy expose bounded operational log access in the documented single-host topology. They are not customer workstation agents.

## Explicitly not shipped or incomplete

- Customer self-hosted deployment, self-host licensing and offline activation.
- Server-hosted agent execution, hosted clone, HTTP/SSE MCP, inbound workstation tunnel and WSS file tunnel.
- Public self-service registration in deployed SaaS mode.
- Full-text search across project content.
- Unified customer notification/attention center.
- Unified read-only Delivery overview across branch, PR, checks, GitLand and release.
- Broad task/model/delivery analytics beyond existing Dashboard and Reports features.
- Payment provider adapters, checkout/portal, verified webhooks, fund verification, refunds and automated reconciliation.
- Server-generated PDF invoice artifact delivery and tax/fiscal invoice compliance.
- Additional product module feature gates and usage counters beyond currently enforced capacity keys.
- Individual data-subject export, deletion/erasure, retention/purge and correction reporting.
- Attachment antivirus, expiry and deduplication.
- Kubernetes-native pod-log access and full live production smoke-test evidence.
- Standalone Learn and Files screens. Task attachments and task workspace artifacts are available inside task workflows.
- Hand-authored llama-swap YAML as the product configuration source of truth.
- HTTP MCP, hosted agent clone, outbound WSS tunnel and write_handoff.

Do not infer that a capability is shipped merely because a DTO, interface, enum or future contract exists. Check its executable handler, route/tool registration, authorization, persistence, tests and user entry point.


## Personal and Team workspace commercial direction (not yet implemented)

**Current implementation:** `Org` is the only persisted workspace container; it has no Personal/Team discriminator or User payer relation. In deployed InviteOnly Alpha, `CreateOrgHandler` keeps customer workspace provisioning operator-managed. Customer `/billing` is a read-only manual-invoice view; payment takes place outside Beacon and Paid is an operator-entered receipt reference, not verified funds. Provider-neutral entitlement/billing contracts and manual Alpha→Production invoice conversion exist, but no concrete billing provider/resolver or payment-method store is registered; checkout, portal, card setup, verified webhooks, charge collection, refunds and reconciliation are not live.

**Approved target:**
- Self-service default: create a single-seat Personal workspace for an admitted solo user; InviteOnly controls admission, not whether an already admitted solo user may create a Personal workspace.
- The first additional collaborator requires a confirmed, priced in-place Personal-to-Team conversion; preserve workspace/project identity and data.
- Team seats count unique active users across OrgMember and ProjectMember access plus distinct pending Org/Project invitations. Invites across projects do not create duplicate seats; project invites cannot bypass capacity. Acceptance atomically converts the exact reservation and does not consume another invitation.
- Subscription and entitlements belong to the workspace; payer/payment method belong to a user. Current invite-only Alpha and manual invoice behavior remain unchanged until separate SaaS/commercial implementation decisions.
- Keep provider choice, prices, currencies, tax/fiscal invoice flow, refunds and reconciliation undecided until a dedicated commercial decision.

