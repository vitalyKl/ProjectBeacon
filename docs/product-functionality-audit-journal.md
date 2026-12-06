# Product functionality audit — implementation journal

## 2026-12-04 — baseline and documentation reconciliation

### Baseline

- Repository: vitalyKl/ProjectBeacon.
- Base branch/commit: main, 7cc2e3d032158930dfbc41a542d537efce4aac53.
- Product version: 0.7.6.0.
- Work branch: audit/product-functionality-ia-2026-12-04.
- Scope: current implemented capabilities, customer and operator UI, task/pipeline, workstation/agent runtime, MCP/CLI, Git/release delivery, SaaS and documentation drift.
- No application behavior, database schema, API contract, authorization policy or runtime code has been changed in this audit/documentation phase.

### Completed

- Added the full current functional inventory and target reorganization plan in product-functionality-audit-and-reorganization-plan-2026-12-04.md.
- Reworked dotnet project docs/features.md into a current behavior index across customer UI, tasks/pipeline, native runtime, project knowledge, delivery, SaaS and operator surfaces.
- Updated README navigation groups and clarified that Command Palette is route navigation rather than full-text project search.
- Updated SECURITY.md to describe NativeAgentRuntime rather than OpenCode as the workstation runtime.
- Replaced stale runtime and WorkstationCommandKind descriptions in dotnet project docs/mcp-host.md with the native runtime and current WorkstationCommandCatalog behavior. Retired legacy external-agent command kinds are documented as disabled.
- Updated the authoritative UI Design Migration Specification with actual desktop/mobile navigation, Control Plane separation and the remaining ChatDock overlap.
- Added a dated reconciliation note to the September UI/UX roadmap, preserving the original review as a historical snapshot.
- Marked the 8 November Import roadmap as a historical snapshot rather than a current backlog.
- Marked the 8 October master-roadmap execution state as historical.
- Updated stored-secret terminology in .env.example and deploy/README.md from OpenCode keys to provider connection API keys.

### Findings that informed the plan

- Chat and ChatDock share ChatPane; Dock still exposes a substantial subset of the full chat workflow.
- Project Settings contains distinct general, Git, Version, Proposal, folder/runtime, Git Sync, Members and Labels contexts.
- Agents combines user-level configuration, contextual/project MCP configuration and runtime operations; Workstations combines device lifecycle, settings, diagnostics, updates and command history.
- Proposal Inbox includes revision-bound proposals and legacy review records. Legacy review paths cannot be removed without explicit migration and history preservation.
- At the original audit snapshot before PR #301 merged, Customer Organization Management was not yet present as a dedicated Web route; the Org list/get/update/member/member-role/invite/export API and handlers did exist. This historical finding was resolved by merged PR #301; review its UI against the established contracts rather than adding duplicate APIs.
- MainLayout's current Command Palette filters known navigation commands; it is not full-text search across project data.
- Customer access uses a layered authorization model: `[Authorize]` is the coarse page gate; `AuthorizationService` checks resource/action, tenant/project scope and active organization lifecycle. Organization Owner/Admin inherits project administration; Organization Member does not automatically gain project membership. Project Member receives a narrow action allowlist rather than generic CRUD.
- At the original audit snapshot before PR #301 merged, the customer Org route was the missing layer on `main`; PR #301 has since supplied it and merged. The actor-authorized Org APIs remain the single contract. `/projects/new` supports creating a new Org only when `InviteOnly` is disabled, or creating inside the active Org for an authorized Org Owner/Admin; it does not yet let a user select another managed Org.
- Customer Billing visibility is limited to active organization Owner/Admin and invoice service is read-only. Control Plane operator access is separate: the DB-backed AdminGate reloads role/disabled/TOTP/permissions; Support/Billing/Auditor permissions differ; privileged actions need elevation.
- Closed by PR #289: direct member creation, project/org Owner invitations and invitation redemption now enforce the Owner-grant contract. Pending Owner invitations are revalidated against the inviter's current enabled status and Owner authority at redemption; Admin may grant ordinary roles but cannot grant Owner. This entry supersedes the earlier open authorization-contract note.
- Project member surface currently supports roster viewing (manager-only), invite, removal and Owner-grant restrictions. No explicit member-role update workflow was found in the Application handler/API surface; changing an existing Member/Admin role therefore requires a separate product/API contract rather than remove-and-reinvite assumptions. Keep this as a functional gap only if role changes are required in the customer UI.
- Project and Org Owner invite authority is now enforced by PR #289; pending Owner invitations are revalidated at redemption. Operator TOTP elevation remains a separate Control Plane concern and is not the customer invite-policy comparator.
- Closed by PR #289: `GetActorRoleAsync` now chooses the most privileged applicable role across direct ProjectMember and owning OrgMember records. An Org Owner's inherited Owner role is not masked by a lower direct project role; regression coverage includes inherited role precedence.
- Closed by PR #289: `GetProjectMembersHandler` requires `ProjectMember/Read` through `AuthorizationService`; that action is Project Administer-only. The API route and Blazor panel pass the authenticated actor, and ordinary Project Members no longer receive roster Login/Email data or invite/remove/revoke controls.
- Closed by PR #281 and PR #289: Project Settings Save/Delete controls are gated by Project Administer; ProjectMembersPanel uses the current read/manage/Owner-grant permissions to gate roster, invite, remove and revoke surfaces. Server-side checks remain authoritative.
- Closed by merged PR #294: Create/Update/Delete/AddPath label handlers accept ActorContext and enforce Project Administer; ProjectLabelsPanel receives the same permission result and hides mutation controls from Members. Member-denial/Owner-success regression coverage is included.
- Project folder binding is not in the same category: `AttachRuntimeHandler` uses device-owner-aware checks and target policy permits a member to attach their own workstation in allowed cases. Avoid applying one blanket Admin-only flag to all Project Settings controls.
- Closed by PR #282: Decisions and Context gate Accept/Deprecate/Supersede, Activate/Reject and Decision/Constraint history restore controls on Project Administer. Member proposal creation and normal Context editing remain available; backend policy was not relaxed.
- Closed by merged PR #285: `ListMyProjectsHandler` includes projects reached through direct ProjectMember membership or Owner/Admin membership in the project's exact owning Org. Ordinary Org Members still need direct project membership; unrelated organizations remain excluded.
- `/projects/new` now supports two paths: create a new Org, or create inside the active Org when the actor has `Org + Administer`. The remaining UX limitation is that it resolves only the active `ActorContext.OrgId`; there is no selector/list for another Org the same user may also administer. Do not describe this as an inability to create projects in an existing Org.
- Dashboard, Reports, workstation diagnostics and Control Plane Operations have different responsibilities and should not become one monitoring page.

### Historical UI work — PR #275 (superseded by merged PR #300)

- Separate branch: `ui/project-settings-grouped-tabs-2026-12-04`; PR: https://github.com/vitalyKl/ProjectBeacon/pull/275.
- Replaced the Project Settings anchor strip/long page navigation with five tabs: This project, Git & releases, Governance, Project folder and Members.
- Reused the existing Members and Labels child components, existing handlers and all authorization gates. `KeepPanelsAlive` retains component state/initialization while switching tabs.
- Added narrow-screen horizontal tab-strip behavior and localized the delivery tab name in EN/DE/JA/RU/ZH.
- Extended bUnit assertions for all five sections while preserving the Owner/Member Git Sync permission checks.
- No API, domain, database, authorization, pipeline, runtime or SaaS behavior changed.

### Chat parity review

- Recorded a detailed `/chat` vs ChatDock parity matrix in the audit plan.
- Confirmed unique Dock value: floating contextual entry, route/task context injected into the prompt, and waiting-pipeline task links.
- Confirmed full Chat value: full history, rename/archive, retry and the primary session-management experience.
- Confirmed duplicated internals: model registry/preferred model load, session/parts load, send/abort, model/runtime status and independent polling loops. Next Chat phase should consolidate state/controller before reducing Dock UI; unique context and pipeline attention must remain.
- Agents and Workstations already have scope-oriented tab groups. Remaining issue there is component size and overlapping read models, not a clear need to merge the screens.
- Shared application shell currently does not enforce the fixed page viewport / nested-scroll contract requested in the prior UI review: `.beacon-main` defines padding without a fixed content height/overflow owner. This is now recorded as a cross-cutting UI invariant and must be audited across pages before global CSS changes.

### Applied permission-affordance work

- PR #281: https://github.com/vitalyKl/ProjectBeacon/pull/281 — hides Project Save/Delete and Members Invite/Revoke/pending-invite controls for actors without Project Administer; Owner role option uses the existing Owner-grant check. Project folder device-owner flow remains available. No backend permission changes.
- PR #282: https://github.com/vitalyKl/ProjectBeacon/pull/282 — gates Decisions Accept/Deprecate/Supersede/Decision restore and Context Constraint Activate/Reject/Constraint restore behind Project Administer. Member proposal creation, ContextSection editing/history, compile/export and read-only governance history remain available. No backend permission changes.
- PR #283: https://github.com/vitalyKl/ProjectBeacon/pull/283 — gates Roadmap milestone create/edit/close/reopen/delete behind Project Administer; keeps milestone list/detail/history readable and milestone history restore available to Members per `RestoreContentVersionHandler`. Release controls remain separate; no backend permission changes.

### Validation status

- PR #275 exact-head CI run #2137 (`47269554896`) completed successfully on Linux, Windows and macOS: Build, API/Application/CLI/Web test groups, formatting and EF model guard all passed.
- PR #281 exact-head run `47278762446`: Windows and macOS succeeded. Initial Linux Web failure was in unrelated `CookieLoginHttpTests` teardown (`SqliteConnection.Dispose` NullReferenceException); failed Linux job was re-run. At the latest check, Linux had passed API and Application and was running CLI; no new failure reported.
- PR #282 exact-head run `47280569484` now builds successfully on all three platforms and all three are running API tests. Previous run exposed two Decisions bUnit selector failures; the tests now use a stable `data-testid="decision-open"`.
- PR #283 initial CI failed Build because the new test omitted `ProjectBeacon.Application.Persistence` where `ContentWriter` is declared. Added that import. New exact-head run `47280979643`: Build passed on Linux and macOS; Windows was still building; API tests were underway on Linux/macOS.
- PR #274 exact-head run `47280847552`: Build and EF model guard succeeded on Linux and macOS; Windows was still building; API tests underway on Linux/macOS.
- No local .NET build or browser screenshot is claimed. Desktop/tablet/mobile visual verification and fixed-viewport/inner-scroll checks remain open; no screenshots baseline has yet been recorded.

### Next work

1. PR #274, #281, #282, #284, #285 and #295 completed; their CI snapshots below are historical and do not describe the current open backlog.
2. Desktop/tablet/mobile browser verification remains open for Project Settings, Decisions, Context, Roadmap, Organization and Task Detail, including keyboard, dialogs, scroll ownership and screen-keyboard behavior.
3. Owner invitation/roster authorization (#289) and label taxonomy write authorization (#294) are merged.
4. Customer Organization UI (#301) and Task Agent Requests/Results (#273) are merged; no open PRs existed before the current docs PR #307.
5. Remaining product work is documented in the 5 December accepted decisions: project soft-delete, multi-workstation executor choice and binding revocation, Personal/Team self-service subscriptions, project-wide search, notifications and delivery overview.


## 2026-12-04 — task route contract follow-up

### Newly confirmed findings
- `ListProjectTasksHandler` performs `AuthorizationService.CanAsync(Task, Read)` and fails closed when `ActorContext.UserId` is missing.
- `Backlog.razor` and `Roadmap.razor` invoked that handler without forwarding the authenticated actor. The same query's Board, ContextCostReport and API call sites already passed an actor. This made task rows / milestone progress disappear behind a Forbidden result on those two screens.
- `DeleteTaskHandler` checks `Task/Delete`, which is Project Administer-only. Backlog and Task Detail nevertheless rendered Delete to all project viewers. This was an authorization affordance mismatch, not a bypass of the handler's backend gate.
- Project Member task Read/Create/Update remain allowed; this follow-up deliberately does not blanket-hide task editing, status/workflow controls or member proposal features.

### Applied follow-up — PR #284
- PR: https://github.com/vitalyKl/ProjectBeacon/pull/284
- Branch: `fix/task-list-actor-context-and-delete-affordances-2026-12-04`
- Exact audited head at this journal update: `3d78ca711924372487b204a5c3017f305184aefd`.
- Forwarded `ActorContext` from Backlog and Roadmap to `ListProjectTasksHandler`.
- Gated Backlog and Task Detail Delete controls using `AuthorizationService.CanAsync(Task, Delete)`; retained a UI event guard as well.
- Added BUnit regression coverage for Backlog task visibility, Project Member vs Owner Delete visibility, Roadmap task/milestone visibility, and Task Detail member Edit / Delete visibility.
- No backend authorization policy, domain contract, API, database schema, runtime or SaaS changes.
- PR #284 was superseded/rebased and its task actor-context and delete-affordance corrections are merged on current main; the original CI snapshot below is historical.

### Exact-head CI snapshot
- PR #281 head `dc11728c4259bd2f4e3d3396a04d58beda720538`, run `47278762446`: Linux, Windows and macOS completed successfully.
- PR #274 head `d336dcc3883c44e30f1a361e25f60009320df82b`, run `47281403427`: Linux and Windows successful; macOS job `144876771381` still running at the check.
- PR #282 head `2127b2c0baa1e8cbc45f1b3dcb0107530008684a`, run `47284186602`: all three platform jobs still running after adding the missing MudDialogProvider to both Decisions history tests.
- PR #283 head `1f3386b780a8a1f8de9400a5780379504a5ab270`, run `47280979643`: Linux and macOS successful; Windows retry job `144876781708` still running after an initial SQLite teardown failure in an unrelated CookieLogin HTTP test.
- PR #284 head `3d78ca711924372487b204a5c3017f305184aefd`, run `47285011400`: Linux, Windows and macOS jobs still running; no failure reported at the check.
- CI statuses above are a point-in-time snapshot, not completion claims. No local .NET build or browser screenshot is claimed.


## 2026-12-04 — inherited project discovery follow-up

### Confirmed finding
- `CurrentProjectLookup.ForUserAsync` already grants the appropriate current-project scope to an Org Owner/Admin for projects in that Org, and `ListProjectsHandler` already lists direct project memberships plus projects inherited through Org Owner/Admin membership.
- `ListMyProjectsHandler`, used by `ProjectSwitcher`, Dashboard and project settings, previously considered only direct `ProjectMember` rows for ordinary users. Org Owner/Admin could therefore have valid project access yet not see the managed project in the switcher/read model.
- Organization Member must not inherit every organization project; direct project membership remains required for that role.

### Applied follow-up — PR #285
- PR: https://github.com/vitalyKl/ProjectBeacon/pull/285
- Branch: `fix/project-switcher-inherited-org-admin-visibility-2026-12-04`
- Exact audited head at this journal update: `345e67c3a65b089d7c74609d0937021566176857`.
- Updated `ListMyProjectsHandler` to return projects from direct project membership OR an exact Org Owner/Admin membership matching each project's `OrgId`, using the same inheritance predicate as `ListProjectsHandler`.
- Added tests for both Org Owner and Org Admin, unrelated-Org exclusion, and ordinary Org Member exclusion.
- No permission policy, tenant/RLS rule, write access, API contract, schema, Control Plane, runtime or SaaS behavior changed.
- PR #285 merged after exact-head CI; inherited Org Owner/Admin project discovery is on current main. This line records the original branch snapshot.

## 2026-12-04 — membership and Owner-invite authorization follow-up

### Confirmed policy and implementation
- The target contract is now applied consistently: only Project/Org Owners and Admins (including inherited Org Owner/Admin for projects) may read the project roster or manage membership/invitations. Ordinary Project Members do not receive other members' Login/Email data through the roster endpoint or Blazor UI.
- Project Admin may invite Member/Admin, but only a Project Owner, inherited Org Owner, or system administrator may grant Project Owner. Org Admin may invite ordinary Org roles, but only Org Owner or system administrator may grant Org Owner.
- Both accepting a pending Owner invite while already authenticated and registering a new account with an invite token revalidate the inviter's current enabled account and Owner/system-admin authority. An invite issued before the inviter was demoted is rejected.
- The strongest applicable role now wins when checking inherited project ownership: an Org Owner's Owner role is not masked by a lower direct ProjectMember role.
- Project Members UI includes a remove action for users the actor may remove; the server's CanRemoveMemberAsync policy remains the enforcement point. Role updates were added separately in merged PR #306.
- The tenant-filter allowlist preserves the current merged ProjectQueries.cs count of 15 and updates only the LoginHandlers, AuthorizationService, and InviteHandlers counts/justifications that changed in this work.

### Implementation branch
- Rebased branch: fix/project-member-authorization-rebased-2026-12-04.
- Based directly on current main after PR #281 and PR #286, avoiding conflicts with the Project Settings member-permission parameters.
- Adds actor-aware GetProjectMembersHandler authorization and API propagation, plus the same authorization in the Blazor panel.
- Adds Owner invite grant/revalidation rules for Project and Org invites, covering both logged-in acceptance and registration.
- Adds tests for roster access, role grants, inviter demotion and registration bypass prevention.
- Updates authorization and endpoint documentation to show the enforced contract.

### CI and merge status
- Owner invite/revalidation and manager-only roster policy were merged in PR #289 after exact-head Linux/Windows/macOS CI. The original implementation branch and CI status above are historical context only.
- Label taxonomy authorization was replaced by PR #294 (PR #288 was closed as stale/conflicted); PR #294 passed exact-head Linux/Windows/macOS CI and merged.


## 2026-12-04 — label taxonomy write authorization (rebased)

- PR: https://github.com/vitalyKl/ProjectBeacon/pull/294
- Branch is based on current `main` after PR #289, to retain the merged member roster and Owner-invite authorization.
- Application write requests carry the authenticated ActorContext. CreateLabel uses `Label/Create`; UpdateLabel and AddLabelPath use `Label/Update`; DeleteLabel uses `Label/Delete`. All are enforced by the existing Project Administer policy.
- API AddPath forwards `HttpContext.GetActor()` and returns the handler's Forbidden response rather than forcing NotFound.
- Project Settings passes the authenticated actor and `_canManageProject` permission to ProjectLabelsPanel. Members retain read access; create/edit/delete controls are not rendered without Project Administer.
- Regression tests cover Project Member denial and Owner success for all mutation paths; bUnit verifies read visibility and mutation affordance visibility. Release-scope delete-conflict coverage remains actor-aware.
- Authorization matrix, endpoint classification, feature documentation and this audit plan now reflect the implemented policy.
- No migration, new permission semantics, Control Plane, runtime, task execution or SaaS changes. PR #294 passed exact-head Linux/Windows/macOS CI and is merged. PR #288 was closed as replaced by #294.


## 2026-12-04 — task checklist permission affordance follow-up (merged PR #302)

### Confirmed finding
- `AuthorizationService` allows Project Members to read and add Task Steps, but reserves `TaskStep/Update` and `TaskStep/Delete` for Project Administer (Project/Organization Owner or Admin).
- `TaskStep` currently has no creator identity, so the target-matrix idea of allowing each author to update/delete their own checklist entries cannot be enforced with the existing data model.
- `TaskDetail.razor` previously rendered an active checkbox and Delete action to every project viewer. Members therefore saw controls that the Application handlers correctly rejected.

### Applied follow-up — merged PR #302
- Branch: `fix/task-step-permission-affordances-2026-12-04`.
- Project Members retain the ability to add checklist entries and see their completion state, but no longer receive interactive toggle/delete controls.
- Project/Organization Owner/Admin retains toggle and delete controls.
- UI event handlers also fail closed when the cached permission is absent; the Application authorization checks remain authoritative and revalidate each mutation.
- Added bUnit coverage for Member vs Owner checklist affordances and retained Member add-step visibility.
- No domain/schema/API/pipeline/runtime/SaaS behavior changed.

### Remaining product-contract decision
- If checklist authors must be able to update/delete their own entries, that requires a separately reviewed authorship contract (creator persistence, migration/backfill behavior and authorization rules). This UI correction deliberately follows the currently enforced Project Administer policy rather than inventing author ownership.


### 2026-12-04 — stale audit finding reconciliation

The route/code pass reconfirmed that earlier findings closed by PR #281, #282, #285, #289, #294, #295, #297 and #298 are historical, not open implementation gaps. PR #300 also supersedes the earlier Project Settings tabs work carried by the unmerged/closed PR #275.

Current verified follow-ups:
- Task checklist affordances were aligned in merged PR #302: Members retain Add/Read, while Toggle/Delete require Project/Organization Owner/Admin. Editing one's own checklist items remains a separate authorship-contract decision because TaskStep has no creator identity.
- Context/Milestone lifecycle and proposal-decision authorization were aligned in merged PR #303. Members can submit proposals but cannot approve/reject protected lifecycle operations; Milestone content-history restore remains member-allowed; Roadmap lifecycle controls were delivered by merged PR #295 (PR #283 was superseded by #293, which was itself replaced by #295).
- Workstation model proxy reload/unload administration is now covered by merged PR #304.
- Pipeline review verdict authorization is now covered by merged PR #305.
- Customer Organization UI merged in PR #301 after exact-head Linux/Windows/macOS CI; browser verification remains open. The Org Member/no-project scope decision is explicit: no broad Org-only context; use a narrow exact-membership endpoint only if a display card is needed.
- Project member role change merged in PR #306 after exact-head CI passed.


## 2026-12-04 — workstation model proxy administration authorization

### Confirmed finding
- `/v1/models/proxy/reload` and `/v1/models/proxy/unload` were Human-only routes but their Application handlers had no project-role check.
- `DeviceLlamaSwapProxy` resolves the current project's runtime/member workstation and sends the reload/unload command to that device. A normal project Member could therefore control the shared project's model proxy, including a device selected from another member's online workstation.
- The target authorization matrix explicitly reserves reload/unload/proxy administration for Project/Org Owner/Admin. Model role binding already enforced that boundary; proxy control did not.

### Applied follow-up — PR branch
- Branch: `fix/model-proxy-admin-authorization-2026-12-04`.
- Reload and unload commands now carry the authenticated ActorContext and optional requested project id.
- Both Application handlers require a resolved project tenant, reject mismatched requested project ids, and enforce `Project/Administer` before calling the proxy.
- API endpoints forward the actor and `X-Project-Id`; Forbidden maps to HTTP 403 while unavailable proxy remains HTTP 503.
- Agents UI hides reload/unload controls from Members and displays the Owner/Admin permission hint; status/host diagnostics remain visible.
- Tests cover Member denial, Owner success, scope mismatch fail-closed behavior and unavailable proxy degradation.

### Preserved behavior and open product contract
- Personal backend/template CRUD remains user-owned on `main`; the target matrix's broader Project/Org Owner/Admin control over model-backend configuration should be confirmed before changing this established account-level workflow.
- Project role binding/unbinding remains Project/Administer.
- Read-only proxy status remains project-scoped Human access.
- No changes to device heartbeat, runtime selection, queued device command execution, task pipeline, SaaS billing or Control Plane.


## 2026-12-04 — pipeline human review verdict authorization

### Confirmed finding
- `RecordReviewVerdictHandler` previously reused the general `Pipeline/Execute` gate. Any project Member or manually scoped `SessionDrive` token could therefore approve a task or reopen a subtask.
- The target authorization contract requires a Human Project/Org Owner/Admin or an explicitly assigned human reviewer; machine review verdicts require a task/session-pinned `PipelineRole.Review` token.
- The current model has no Task reviewer assignment field or separate review-assignment entity. `ReviewRun` is an evaluation record and does not identify a human reviewer.

### Applied follow-up — PR branch
- Branch: `fix/pipeline-review-verdict-authorization-2026-12-04`.
- Human verdicts now require `Project/Administer` (Project/Organization Owner/Admin and system admin via the existing AuthorizationService contract).
- API-token verdicts require `PipelineRole.Review`, exact task id, exact active Review session id, and `SessionDrive`; general project tokens are denied.
- The check runs before acquiring project/release locks and is repeated inside the coordinated mutation.
- Task Detail hides Approve/Reopen actions from Members and guards dialog opening; Application authorization remains authoritative.
- Regression tests cover Member denial, generic SessionDrive token denial, scoped Review token success and Project Owner success.
- Existing pipeline behavior tests now use the explicitly privileged Human test actor where the scenario is about state transitions rather than token scope.

### Remaining product gap
- There is still no way to assign a human reviewer to a task. Until a persisted assignment contract exists, PA/OA are the only supported human approvers. Do not infer reviewer status from task creator, assignee, or a text field.


## 2026-12-04 — Context and Milestone proposal authorization (merged PR #303)

### Confirmed authorization gaps
- `DeleteContextNodeHandler` allowed any project member to delete a ContextSection. Removal of authoritative Context is reserved for Project/Organization Owner/Admin.
- `AcceptProposalHandler` and `RejectProposalHandler` previously applied a manager gate only to Decision and Constraint targets. A Project Member could therefore accept/reject Milestone Create/Update/Delete proposals and ContextSection Delete proposals.
- Milestone lifecycle create/update/close/reopen/delete remains Project/Administer-only. Member proposal submission remains available.
- Milestone content-history restore deliberately remains Member-allowed as specified by merged PR #283; it is distinct from lifecycle mutation.

### Applied follow-up — merged PR #303
- Direct ContextSection deletion now requires Project/Administer.
- Approval/rejection of Milestone lifecycle and ContextSection Delete proposals requires Project/Administer; ordinary ContextSection update proposals remain member-reviewable.
- Regression tests cover Member denial, Owner approval and preservation of protected content when denied.
- No SaaS, pipeline execution, runtime or permission-model expansion was introduced.

### Remaining policy decision
- Current code still uses Project/Administer and physically deletes a project when it has no Release history. The accepted product contract is a 30-calendar-day Beacon soft-delete/restore window, Org Owner/System Admin lifecycle authority, server-side purge after expiry and no workstation filesystem cleanup. Implementation is a separate workstream.


## 2026-12-04 — customer Organization Management UI

### Applied work — PR #301
- PR: https://github.com/vitalyKl/ProjectBeacon/pull/301
- Branch: `feat/customer-organization-management-ui-2026-12-04`.
- Added authenticated `/organization` page over the organization member/invitation API and existing ZIP export service merged in PR #299.
- Org members may read their organization profile; only Org Owner/Admin can edit it, enumerate member Login/Email, manage roles, remove other members, issue/revoke invitations or export the organization.
- Owner grants/transfers/removal use `CanAddOrgMemberAsync(MemberRole.Owner)`; Admin can manage Member/Admin but cannot grant, demote or remove Owner. The backend preserves row locking and last-active-Owner protection.
- Added self-service `Leave organization` for Owner/Admin/Member. The Application handler decides whether self-leave is allowed; the last active Owner is rejected, and leaving an Org does not delete direct ProjectMember memberships.
- Organization navigation is permission-aware: desktop drawer, mobile More and Command Palette only expose the destination to an actor who can read the active Org. Shell state resets the visibility flag on unauthenticated transitions.
- The Organization page resolves the active Org from the authenticated ActorContext or already-bound tenant context; no client-supplied org id selects another tenant.
- **Accepted tenant-scope boundary:** an Org Member with a direct ProjectMember may read the organization profile in that already-authorized context. An Org Member without project membership does not receive a general Org-only scope; `CurrentProjectLookup.ForUserAsync`, `TenantIsolationMiddleware.ResolveAuthenticatedAsync` and `CircuitTenantRevalidation` intentionally keep that boundary. The target contract is narrowed accordingly. If an organization display card is needed, use a narrow exact-membership/profile query rather than binding the general Web/API tenant context.
- Added EN/DE/JA/RU/ZH resources and BUnit coverage for Owner/Admin/Member page affordances, self-leave visibility, project-only member denial, and shell navigation.
- New Org provisioning is intentionally not exposed in customer UI. Invite-only SaaS provisioning remains operator-managed; the page does not introduce global account or Control Plane actions.
- The earlier exact-head CI on the pre-302715 base passed Linux, Windows and macOS. The branch is being synchronized with the latest main; updated-base exact-head CI and browser verification remain required. No local .NET build or browser screenshot is claimed.

### Phase 5 status
- Customer Org member list/change/remove API: merged PR #299.
- Project discovery and create-in-existing-Org UX: merged PRs #285/#286.
- Label taxonomy authorization: merged PR #294.
- Project/runtime inherited organization access: merged PR #298.
- Project Settings tabs: merged PR #300.
- Customer Organization UI: PR #301 merged; updated-base exact-head CI passed on Linux, Windows and macOS. Desktop/mobile browser verification remains open.
- Still required after CI: browser verification on desktop/mobile, including active-Org context with and without a current project, Owner/Admin/Member affordances, invitation workflow, self-leave/last-Owner rejection, export download and route/title/Command Palette navigation.

### Tenant-scope alignment follow-up — PR #301

- The route audit found an inconsistent HTTP fallback: when no project claim was present, `TenantIsolationMiddleware` assigned organization-only scope to the first OrgMember even when that role was ordinary Member and the user had no ProjectMember.
- `CurrentProjectLookup.ForUserAsync` and `CircuitTenantRevalidation` intentionally deny that scope to ordinary Org Members. The mismatch could make HTTP authorization behave differently from a Blazor circuit and could cause circuit revalidation to discard a scope it had just received.
- Updated the HTTP fallback so organization-only scope is reserved for Org Owner/Admin; a normal Org Member requires direct ProjectMember membership. Explicit project/organization selectors remain fail-closed.
- Added regression tests for middleware scope and circuit revalidation for an Org Member with no project. Existing Owner/Admin organization-only tests remain unchanged.
- The target contract no longer requires broad Org-only tenant scope for an Org Member without ProjectMember. Keep the existing fail-closed behavior; a future exact-membership display endpoint must not query project lists or project-scoped data.
- Updated-base CI is required on the resulting PR head; no browser verification is claimed.

## 2026-12-05 — historical PR reconciliation and current baseline

- PR #274 is merged (it introduced the original audit plan); CI snapshots above are historical records only.
- PR #283 was superseded by #293, then #293 was closed as duplicate of merged PR #295. Roadmap milestone lifecycle gates are therefore attributed to PR #295.
- PR #288 was replaced by merged PR #294; do not count #288 as an unmerged feature.
- PR #289, #294, #295, #297–#306, #273 and #301 are merged. Browser verification remains separate from CI.

## 2026-12-05 — Task Agent Requests, Agent Results and fixed viewport UI

### Confirmed findings
- Pipeline forms were rendered inline inside each PipelineActivityPanel, mixing actionable questions with diagnostic activity and making it harder to find requests that block agents.
- Planner/Actor/Review workspace reports were stored in the shared Task Workspace but had no consolidated user-facing results surface.
- The current TaskDetail call sites invoked WorkspaceIndexHandler and WorkspaceReadHandler with the default anonymous ActorContext even though both handlers enforce Task/Read. The HTTP endpoints already forwarded the authenticated actor; TaskDetail needed to do the same.
- The authenticated MainLayout content had no explicit page scroll owner. Task Detail used nested work, side and tab areas but lacked a fixed viewport/inner-scroll contract.

### Applied follow-up — merged PR #273, selectively rebased on current main
- Split interactive Pipeline forms into PipelinePendingFormsPanel / Agent Requests; the activity panel remains focused on session state and diagnostic parts.
- Added Agent Results & Findings for shared Planner/Actor/Review reports and persisted review verdict notes.
- WorkspaceIndex and WorkspaceRead now receive the authenticated TaskDetail ActorContext, matching the API and Application authorization contract.
- Display the actual configured model name for task phases; the Pipeline activity header includes the session model name.
- Removed raw LaunchSpec display from the task pipeline UI; subtask mode remains visible in the profile/mode summary.
- MainLayout wraps route content in a page-level scroll container. Authenticated app routes use a fixed dynamic viewport; Task Detail uses bounded prelude, work/aside and tab scroll regions. AuthLayout and control-layout remain outside the selector.
- Existing PR #302 TaskStep gates and PR #305 Approve/Reopen permission checks are retained; no authorization policy, database schema, pipeline executor or SaaS contract changes.
- Added bUnit coverage for Agent Requests, Agent Results workspace reads and session model presentation. Updated resource keys are present in EN/DE/JA/RU/ZH.

### Verification status
- PR #273 merged as `e3dc3ff0f5e3aab800ee1ba144cf2a9c2a674701` after exact-head CI run #2353 passed.
- The merged tree includes the current-main TaskStep gates from #302 and Approve/Reopen permission checks from #305.
- Browser verification is still required for desktop/tablet/mobile scroll ownership, long task titles, large request forms, tab panels, chat/task focus and printed customer views. No browser screenshot is claimed yet.
- Older Backlog/Dashboard/Roadmap actor-call-site edits from the original PR are intentionally not carried forward because the current main already includes those fixes.

## 2026-12-05 — merged PR status reconciliation

- PR #301 Customer Organization UI merged as `3b6bfcf0d4f1a98fbadf1828cb3cf0c2aee31612`; updated-base exact-head CI passed on Linux, Windows and macOS. Browser verification remains open.
- PR #302–#306 are merged. Their authorization and UI fixes are closed implementation work, not open PR backlog.
- PR #300, not PR #275, is the merged Project Settings grouped-tabs implementation. PR #275 is closed as superseded.
- PR #273 is merged as `e3dc3ff`; Agent Requests, Agent Results & Findings, actor-aware workspace reads and fixed-viewport Task Detail layout are on main. Browser verification remains open.
- No PRs were open at the 2026-12-05 audit checkpoint.

## 2026-12-05 — approved project deletion lifecycle and retention contract

### Confirmed current behavior
- `DELETE /v1/projects/{projectId}` is Human-only at the API boundary, but `DeleteProjectHandler` currently authorizes `ResourceType.Project + AuthAction.Administer`. That grants deletion to Project Owner/Admin and inherited Organization Owner/Admin.
- The handler blocks deletion if any Release row exists. Otherwise it deletes selected dependent data and the Project row, relying on database cascades for other dependents. It has no soft-deleted state or recovery window.
- The Project entity has no lifecycle/deletion fields. A Workstation is a separate user-owned device, and a ProjectRuntime is only a server-side (ProjectId, DeviceId, LocalRoot) binding.

### Accepted product contract
- "Delete project" removes it from the active Beacon workspace; it does not delete any local directory, Git repository, worktree or user file on a PC.
- The server soft-deletes the project and retains all Beacon project data for **30 calendar days**. During this period the project is hidden from normal lists and all project mutations/execution are blocked; the authorized owner can restore the project and its retained state.
- Only the **Organization Owner or System Admin** can initiate project deletion/restoration. Project Owner/Admin and Org Admin do not receive lifecycle override merely from `Project/Administer` or `Org/Administer`.
- Soft-delete is allowed even when Release history exists; release candidates, releases and audit-relevant project state remain available for the recovery window.
- While deleted, no new project API/device commands or pipeline runs are accepted. No filesystem cleanup command is sent to any workstation. User-owned local folders, worktrees and repositories remain untouched.
- At or after `DeletedAtUtc + 30 days`, a server-side purge permanently deletes Beacon-held project data and dependent records. Audit/security retention follows its own separate policy and must not preserve project content.
- Restore reactivates the Beacon project and its retained domain data. Credential and invitation state must be reviewed as part of implementation; deleted projects must not silently accept new work while in Trash.

### Implementation and verification still required
- Add project lifecycle fields/state, EF query filters, PostgreSQL RLS policy, list/Trash/restore endpoints and UI.
- Add a scheduled, idempotent purge worker using the exact retention deadline and a concurrency guard.
- Recheck authorization in Application handlers and ensure tenant filters hide deleted projects from all normal API/Web/MCP paths.
- Reject pending commands and late device completions; fail closed for task execution while the project is deleted.
- Tests: soft-delete with and without Release history; Org Owner/System Admin allowed; Project Owner/Admin and Org Admin denied; restore before deadline; reject restore after deadline; purge exactly once; task/API/MCP/workstation operations blocked while deleted; device local root untouched.
- No product code or migration was changed in this decision update.


## 2026-12-05 — approved collaboration, tenant-scope and commercial product direction

### Project invitations and multi-user work
- **Approved target:** accepting a direct project invitation should create a `ProjectMember` without requiring or creating an `OrgMember`; project membership alone should be sufficient for project-specific access. **Current mismatch:** `AcceptInviteHandler` still creates `OrgMember(Member)` for a recipient who is not already a member of the project's Org, then creates `ProjectMember`. Project-only invitation acceptance is not yet implemented.
- Project Members can work on tasks and use the normal project workflow within their role. They do not have to own the Project or any Workstation.
- `DaemonDevice` remains user-owned. `ProjectRuntime` is a separate project/device binding; the owner explicitly attaches their device to a project. Multiple devices can be attached to one project.
- Once attached, a ProjectRuntime is a project-shared execution resource: any authorized Project Member with Pipeline Execute permission can start a task on it through the existing pinned task/session and workstation command/MCP allowlists. Attachment does not grant unrestricted shell. Device ownership is not transferred; other members do not gain access to its local root, credentials or private workstation settings. If no eligible runtime is attached/online, the user can still work with tasks but pipeline execution must fail clearly with a workstation-required state.
- Each task has one persistent worktree/execution workstation pin after the first pipeline launch. Different tasks can use different attached devices. A task does not run competing pipelines concurrently on multiple machines.
- Current code automatically selects the most recently active online native device when a task has no pin, then pins it. With several team workstations this can select the wrong person's machine; add a first-run executor selector (auto-select only when exactly one eligible runtime exists) and an explicit, audited migration flow for already-pinned tasks. Never silently reroute a task when its pinned device is offline.
- Additional consent/revocation gap: `RemoveProjectMemberHandler` removes only the membership row and leaves the user's ProjectRuntime binding intact. `DetachRuntimeHandler` checks `ProjectRuntime/Read` before it checks whether the caller owns the device, so a user who has lost their last project access may be unable to revoke their own binding. Add a narrow exact-device-owner detach path that does not reveal project data. When the user loses all effective Project/Org access, suspend/detach their project runtime, stop pending commands and block tasks pinned to that device until an authorized user explicitly reassigns them. If the user still has inherited Org Owner/Admin rights, retain those rights but keep their ability to revoke their own binding. No local files or worktrees are deleted.


### Org Member without project membership
- Decision: do not give an ordinary Org Member a broad Org-only tenant context. The current custom EF query filter for `Project` matches all projects by `FilterOrgId` when `FilterProjectId` is null; enabling general org scope would therefore widen project metadata visibility even though `IProjectScoped` entity filters fail closed.
- A direct project invitation is the mechanism for task/project work. Org membership alone grants no project listing, metadata, tasks, runtime, billing or project-data access.
- If the UI needs to show an Org Member their organization display name and own membership state, implement a dedicated exact-membership/profile query. Do not bind the general Web circuit/API request to an Org-only tenant context for that purpose.

### Personal and Team workspaces; solo developer subscription
- Decision: Beacon is not B2B-only. Solo developers are a first-class paying customer group alongside teams.
- Target model: Personal workspace (one owner by default) and Team workspace (member invitations/collaboration) share the same tenant, project and task authorization model. The current persisted `Org` entity can back both types initially; do not build a parallel project/task model for individuals.
- A solo user can create projects in a Personal workspace and subscribe with their own card. A Team workspace may have an authorized user as payer/billing contact. Subscription and entitlements attach to the workspace; payer/payment-method ownership is a separate User relationship.
- Users may belong to multiple Team workspaces while retaining their own Personal workspace. Moving an individual project or its data should not be required just to add teammates; conversion from Personal to Team should preserve workspace/project IDs if that route is chosen.
- Registration policy (`InviteOnly`) and workspace provisioning are separate decisions. The current operator-managed Alpha behavior remains in place for now; a later self-service path must let an admitted solo user provision/use a Personal workspace without company registration or operator intervention.
- Current `OrgMemberCapacity` counts OrgMembers plus pending OrgInvites only. `CreateProjectInviteHandler` does not reserve a seat at invitation creation. `AcceptInviteHandler` rechecks capacity for non-OrgMembers and currently creates an OrgMember on acceptance, so redemption is blocked at capacity; it is not accurate to say this redemption bypasses the limit. `AddProjectMemberHandler` directly creates ProjectMember without calling `OrgMemberCapacity`, so direct project membership can bypass the existing member entitlement. A shared, atomic workspace seat reservation is required.
- Pricing, plans, currencies, card provider, checkout, tax/fiscal invoices, refunds, webhook verification and reconciliation are intentionally undecided and require a separate commercial design.

### Implementation status
- This commit documents product contracts only. It does not change schema, auth, billing provider registration, checkout, project deletion behavior, task execution or Workstation commands.
- Next implementation work: (1) soft-delete/30-day restore/purge lifecycle, (2) task runtime selection for multi-device projects, (3) Personal/Team workspace lifecycle and self-service card subscription, in separate PRs with authorization/RLS and data-lifecycle tests.


## 2026-12-05 — recommended Personal-to-Team conversion and seat model

This section makes the approved Personal/Team direction concrete without selecting prices or a payment provider.

- Default self-service onboarding creates one Personal workspace for the admitted solo user, with one owner seat.
- Inviting the first additional collaborator from Personal requires explicit conversion confirmation with the resulting Team price/seat impact shown before the invitation is created. Conversion happens in place; preserve Workspace/Org ID, Project IDs, tasks, releases and runtime bindings.
- A Team seat is one distinct active human with effective OrgMember or ProjectMember access. Pending Org and Project invites reserve seats by normalized email. The same person remains one seat across multiple projects, roles and invitations.
- Invite acceptance atomically turns the existing reservation into an active seat. Org and Project invite paths must serialize capacity checks using the same workspace-level lock. Project invites cannot bypass the Team cap.
- No free project guest seats in the first commercial release. A guest allowance is a separate explicit pricing/entitlement decision, not an accidental side effect of project-only membership.
- Workspace subscription/entitlements and the User who pays are separate relationships. Team Owner is the initial billing manager; a dedicated Billing Admin permission can be introduced later.
- Current invite-only Alpha remains operator-managed. These rules apply only when the future self-service registration/workspace path is deliberately enabled.



### Source verification follow-up — PR #307 review, 2026-12-05

- Verified project deletion directly in `DeleteProjectHandler` and `ProjectLifecycleTests.Delete_RemovesProject`: current behavior is physical deletion if there is no Release row, otherwise Conflict. Authorization is Project/Administer; no lifecycle state, restore route or purge worker exists.
- Verified project invitation behavior in `AcceptInviteHandler`: a user with no OrgMember receives OrgMember.Member as well as ProjectMember. The accepted project-only invite contract is therefore a future change, not the current behavior.
- Verified seat accounting in `OrgMemberCapacity`: it counts OrgMembers and pending OrgInvites. Project invitation creation does not reserve; project invite redemption rechecks capacity and adds OrgMember. Direct `AddProjectMemberHandler` does not invoke that capacity helper.
- Verified runtime consent in `RemoveProjectMemberHandler`, `DetachRuntimeHandler` and `ResolveTaskWorkstationAsync`: membership removal leaves the ProjectRuntime binding in place; detach first requires ProjectRuntime/Read; first task execution chooses the latest-heartbeat online native runtime and pins it. Suspension, owner-only exact binding revocation and first-run selection/migration remain implementation work.


## 2026-12-05 — executable authorization matrix and runtime UI reconciliation

### Authorization matrix reconciliation
- Rechecked the current Application handlers and API endpoint filters rather than treating the older route inventory as source of truth.
- Corrected stale findings for task GET/sub-operations, project/org creation, pipeline permissions, model proxy control and `finish_work`.
- Task routes now document both layers: route Human/ApiToken capability and Application `Task` / `TaskStep` authorization. Ordinary Project Members can read/create/update tasks and create checklist steps; Project Administer is required for task deletion and checklist-step update/delete.
- Pipeline drive routes use `SessionDrive`; review verdicts require either a Human Project/Org Owner/Admin or an exact task/session-pinned Review token. Final pipeline approval separately requires a Human with `Pipeline/Administer`.
- Model bind/unbind are Human-only and manager-authorized. Proxy reload/unload are Human-only and require Project/Administer. Proxy status remains a review item: its route is Human-only, but `GetProxyStatusHandler` receives neither Actor nor project scope and returns proxy status directly.
- `finish_work` requires Human or TaskWrite ApiToken at the HTTP route and repeats `Work/Execute` authorization before and after the project lock. The old claim that any Human could finish any task was incorrect.

### Runtime UX and revocation findings — status 2026-12-06
- **Closed by PR #312 (merged as `84f92788d0ca8facae94e311043c44f8a761d328`):** Project Settings → Project folder now lists every attached ProjectRuntime, online/offline state and available GitSync/AutoSync capabilities; it exposes a confirmed Detach action to project managers and the workstation owner. The list deliberately does not reveal other users' private LocalRoot paths. PR #311 was closed as superseded because its version displayed every runtime's local path.
- **Workstation selection is implemented in PR #314; exact-head CI is pending:** Pipeline preflight exposes available native workstations and accepts an optional DeviceId; StartPipeline and LaunchSession validate the explicit selection, preserve existing task pins/unique history and refuse silent rerouting. Task Detail and MCP expose the same selection. If several native workstations are eligible, the caller must select one; automatic choice remains only when exactly one is eligible. The latest CI rerun follows fixture/allowlist corrections; merge only after Linux, Windows and macOS all pass.
- **PR #313 is the earlier overlapping implementation.** Prefer the broader #314 version, which also includes MCP forwarding and legacy unpinned Ready-session launch behavior; close #313 as superseded after #314 is green.
- **Still open — membership revocation:** `RemoveProjectMemberHandler` removes the ProjectMember row but does not revoke/suspend that user's ProjectRuntime or cancel their pending commands. Since command claiming resolves the still-existing runtime root, the binding can remain executable after membership removal.
- **Still open — owner detach authorization:** verify whether `DetachRuntimeHandler` permits a workstation owner to revoke their exact binding after losing ProjectRuntime/Read access. The current source audit found the read permission check before the device-owner check; add a backend test for former project members, not only a UI test.
- Pipeline command cancellation is implemented for pipeline session lifecycle paths. No generic workstation-command stop handshake was found for arbitrary already-running command kinds; cancelling a database row alone must not be presented as proof that a local process has stopped.
- The accepted target remains: explicit selection when more than one eligible native runtime exists; immutable task pin; owner-only exact-binding revocation; suspend/revoke access and pending work when effective project access disappears; preserve all local files/worktrees; use an explicit audited migration to move a pinned task.

### Verification status
- PR #312 passed CI and is merged. PR #314's updated cross-platform run is in progress after correcting test fixtures to explicitly select the intended device and updating the reviewed `IgnoreQueryFilters` allowlist from 10 to the actual 8 call sites.
- Browser verification of Project Settings and Task Detail is still required. Backend/Application/API/MCP tests for the explicit workstation contract must pass on the exact PR head before merge.


## 2026-12-06 — Context/brief, Decisions and Reports audit

### Verified access behavior
- Context nodes, export and brief compilation are not open RLS-only routes. Read routes require Human or a project-bound ApiToken with `ContextRead`, and the Application handlers repeat the matching `Context/Read` or `Context/Execute` check.
- Normal context upsert/import and constraint creation are Human-only. The dedicated context-draft and constraint-proposal routes allow only the live task-bound `PipelineRole.Actor`; draft content remains NeedsReview. Context node deletion and constraint activation/rejection require Project/Administer.
- Decisions list/get are Human or project-bound `ContextRead` token. New decisions are proposed by a Human project member; the separate proposal route admits only a live task-bound Actor token. Accept/deprecate/supersede require a Human Project/Org Owner/Admin. Restoring Decision history also requires Project/Administer.
- Reports routes are Human-only. Generate requires `Report/Create`; list/get require `Report/Read`; context-cost resolves the task and requires `Task/Read`. Report creator attribution is server-derived. The list handler already denies non-members, but `ReportEndpoints.List` discarded the failure and returned HTTP 200/null.

### Confirmed implementation gaps
- **Task data through ContextRead:** `CompileBriefHandler` authorizes `Context/Execute`, which maps to `ContextRead` for API tokens. When a TaskId is supplied, the compiler adds that task's title and Description to the brief without a separate `Task/Read` check. This contradicts the separate TaskRead boundary used by task-description history. PR #315 adds the extra check and a regression test; its CI is still running.
- **Scope selection (implemented on PR #315 branch, pending CI):** ContextScopeRules now validates exclusive Project/Repo/Path/Task locators. The compiler selects Project context, the exact selected Repo, Path ancestors (with segment boundaries) within that Repo, and the exact Task. Most-specific sections override the same logical section from broader scopes, with Native/import precedence preserved within the selected scope. Revision SourceNodeIds contains only effective selected nodes. Native Context UI remains Project-scope only; user-facing scope management is not yet implemented.
- **Scope metadata has no domain/handler invariant:** `ContextSection.Create` accepts any ScopeType/RepoId/TaskId/Path combination, and `UpsertContextNodeHandler` does not verify that a TaskId belongs to the requested ProjectId or even resolves to a task. The current EF model has no TaskId foreign-key relationship on ContextSection. A project member can therefore persist a Task-scoped row with an unrelated or nonexistent task id; inconsistent combinations such as Task scope without TaskId or Path scope without Path are also accepted. Validate scope-specific required/forbidden fields and same-project target ownership in both Human upsert and Actor draft paths; add database/domain tests.
- **Merge selection also collapses scopes:** after the query, `MergeSections` groups by logical section id only; its native-content winner is the latest `UpdatedAt`, without considering ScopeType, RepoId, TaskId or Path. The existing `CompileBrief_MergesSections_LastWriterWins` test explicitly documents Project+Repo last-writer-wins behavior. That behavior should be preserved only among sections applicable to the selected compile target; task/path nodes from unrelated targets must be excluded before grouping. Add explicit precedence/merge tests for same section key at Project, Repo, Path and Task scope.
- **Capsule flags (partly addressed by PR #315):** the current PR #315 head now gates TreeCapsule and ChangedScope inclusion on their corresponding boolean flags, and rejects IncludeHandoff=true with Validation because no authoritative handoff source exists. This removes silent option ignoring; actual handoff generation remains unsupported and the option has been removed from the MCP schema in PR #316.
- **MCP `context_compile` arguments (addressed in PR #316, pending CI):** the stdio dispatcher now passes the actual argument object to the active compile path. It forwards taskId, repoId, Path and budgetTokens; enforces project binding and keeps Planner/Actor/Review calls pinned to BEACON_TASK_ID; validates repository-relative paths before accessing the local CodeIndex; and only attaches tree/changed-scope capsules when the local index matches the selected Repo. The secondary API-tool path has aligned validation. includeHandoff=true is rejected explicitly and removed from the published schema because no handoff source exists. PR #316 adds forwarding and Actor pinning regression tests; do not merge it before PR #315.
- **AGENTS.md export (implemented in stacked PR #317, pending CI):** ExportAgentsMdHandler now shares ContextSectionSelector with CompileBrief. Repo exports include Project fallback; Path exports include the selected Repo plus matching ancestor Path scopes; Task-scoped nodes are excluded from reusable AGENTS.md. Native/import precedence and same-scope imported source identity are shared. RepoId must belong to the owning project's organization, and Path requires RepoId. PR #317 is based on PR #315 and must be merged after it.
- **Report list status mapping:** `ListReportsHandler` returns Forbidden as expected, but the HTTP endpoint unconditionally wrapped `result.Value` in 200 OK. PR #315 changes it to preserve the handler's Result mapping. This was an HTTP contract defect, not a bypass of report data authorization.

### Scope implementation contract and remaining gaps — PR #315

The current PR #315 branch now implements and tests the following rules (not yet merged into main):

- **Locator invariants:** Project scope has no RepoId, TaskId or Path; Repo scope requires RepoId only; Path scope requires RepoId + repository-relative Path; Task scope requires TaskId only. Paths are normalized to slash-separated form; rooted paths, dot segments and traversal segments are rejected.
- **Target ownership:** a RepoId must identify a Project in the same organization as the owning Context project. A TaskId must identify a Task in that exact Context project. Actor task-scope drafts must match the Actor's pinned PipelineTaskId.
- **Compile selection:** Project sections always apply; Repo sections apply only for the selected Repo project; Path sections apply when their path is an ancestor (or exact match) of the requested path, with a segment boundary (src/api does not match src/api2); Task sections apply only to the exact selected TaskId. A Path request requires RepoId.
- **Merge precedence:** for the same logical SectionId/Key, the most specific applicable scope wins: Project < Repo < deepest matching Path < Task. Within the winning scope, Native content remains authoritative over imported content; same-scope imported files with distinct SourcePath remain distinct.
- **Revision provenance:** ContextRevision.SourceNodeIds now stores only selected and merged source nodes, not unrelated rows loaded for the project.
- **Task content authorization:** TaskRead is additionally required when TaskId is supplied and the compiler adds that task's title/description. The normal Chat and Pipeline harness profiles both include TaskRead alongside ContextRead, so Actor task compilation remains supported.
- **Review-state enforcement (implemented on PR #315 / #317 branches, pending CI):** `ContextSection` drafts and imported content start in `NeedsReview`, and the Inbox has an explicit accept/reject operation that writes a revision/audit event. The previous compile and export selectors ignored ReviewState, so pending Actor drafts or unreviewed imports could be included in later prompts/AGENTS.md before a human approved them. Both selectors now include only `Reviewed` sections; regression tests prove pending drafts are omitted and approved sections enter the output. This matches the repository's documented review contract: `NeedsReview` is a reviewable draft, and successful submission is Pending—not applied. The existing compiler fixtures were updated to mark approved setup data as Reviewed explicitly.
- **Restore safety:** restoring a deleted section now refuses with Conflict when its historical Repo project or Task target no longer exists in the owning scope; it no longer attempts an invalid insert from a stale snapshot.

Regression tests cover Project/Repo/Path/Task inclusion, sibling-path boundaries, specificity precedence, invalid locators, cross-organization RepoId, cross-project TaskId, valid path canonicalization, source-node isolation and stale Repo/Task restore. CI for the latest branch head must still pass before merge.

### Follow-up gaps discovered after scope implementation

- **Repo-project deletion can orphan scope metadata:** DeleteProjectHandler currently sets RepoId = null for ContextSections owned by other projects before deleting the Repo project, but it does not change ScopeType or Path. Existing Repo/Path rows therefore become invalid locators and the compiler safely skips them. Define an explicit lifecycle policy: preserve history and convert a Repo-level section only where safe; Path-level guidance must not be silently promoted to project-wide context. Add tombstone/audit semantics and tests rather than silently broadening scope.
- **No composite TaskId foreign key:** normal Human upsert and Actor draft handlers now verify TaskId ownership, but the database schema still has no composite FK from (ProjectId, TaskId) to TaskItem (ProjectId, Id). A direct infrastructure write or imported legacy row can still be orphaned. Consider a migration/backfill and a deletion policy before adding the FK; Task deletion must not erase context history without a tombstone.
- **Native Context UI still creates only Project-scoped sections.** Repo/Path/Task creation and filtering are not yet manageable in the customer UI. The UI also needs a clear pending/reviewed presentation because only Reviewed content is now sent to agents or exported.
- **MCP stdio dispatch still ignores the caller's context_compile arguments** when API-connected; it derives project/task from environment and calls BriefPatcher without RepoId, Path or BudgetTokens. Preserve the Actor's pinned-task check when wiring request arguments through.
- **AGENTS.md Export still has its own selector:** it ignores Path/ScopeType, drops Project-scope fallback for Repo exports and bypasses Native/import merge precedence. It should reuse the scope selector/merge policy, with Task-scoped nodes excluded from general AGENTS.md.
- **Capsule booleans remain inert:** IncludeHandoff/IncludeChangedScope/IncludeTreeCapsule are not all used to control section inclusion. Either implement their complete semantics (including an actual handoff source) or remove/rename the ineffective options consistently across API, MCP schema and docs.

### Workstation-selection CI reconciliation — 2026-12-06
- The original PR #314 CI identified two missing imports (`System.Text.Json` in CLI tests and the Application common namespace for `ErrorKind`), a stale allowlist count (10 expected vs 8 actual), and 20 Application failures caused by tests creating two eligible native workstations while omitting DeviceId. These are test/fixture issues; the production refusal for ambiguous selection remains intentional.
- The latest PR #314 head adds the missing imports, changes the reviewed allowlist to 8, passes the selected DeviceId in GitSync preflight tests, pins the task before review-check/landing proof tests, and asserts that a rejected ambiguous launch does not queue work. A new cross-platform CI run is pending.
- PR #312 is merged; PR #311 is closed as superseded. PR #314 is the preferred workstation-selection implementation; PR #313 is the narrower overlapping implementation and should be closed after #314 passes CI.

### Next audit actions
- Complete and merge PR #315 (Context scopes/review-state), then #316 (MCP argument forwarding), then refresh and merge #317 (shared Context selector for AGENTS export).
- Finish PR #314 only after exact-head Linux/Windows/macOS CI is green; then close #313 as superseded.
- Add customer Context UI for Repo/Path/Task scopes and explicit NeedsReview/Reviewed status/actions.
- Decide Repo deletion/tombstone semantics and TaskId database integrity strategy before a migration.
- Resolve former-member workstation access revocation, owner detach authorization and generic running-command cancellation semantics.
