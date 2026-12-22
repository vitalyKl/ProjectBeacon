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
- First-run executor selection was missing: multiple online native workstations could be resolved by latest heartbeat. **Closed by PR #321**: auto-select only when exactly one eligible runtime exists; otherwise require explicit DeviceId, preserve task pins and never silently reroute.
- The original consent/revocation gap is **closed by PR #330**: member/organization access changes revoke only runtime bindings for which no direct ProjectMember, inherited Org Owner/Admin or System Administrator access remains. The exact owner of a bound device can detach their legacy binding without project visibility through a narrowly scoped route. Pending runtime commands receive normal failure completion effects; command-bound harness tokens are revoked for Pending and Running commands. Running local processes are not claimed to be stopped, because no generic daemon stop/ack handshake exists. No local files or worktrees are deleted.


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

- Verified project deletion directly in `DeleteProjectHandler` and `ProjectLifecycleTests.Delete_RemovesProject`: current behavior is physical deletion if there is no Release row, otherwise Conflict. Authorization is Project/Administer; no lifecycle state, restore route or purge worker exists. Project deletion now also returns Conflict while any project-scoped `RunPipelineSession` or `RunReviewCheck` command is Pending/Running; it does not send workstation stop or cleanup commands.
- Verified project invitation behavior in `AcceptInviteHandler`: a user with no OrgMember receives OrgMember.Member as well as ProjectMember. The accepted project-only invite contract is therefore a future change, not the current behavior.
- Verified seat accounting in `OrgMemberCapacity`: it counts OrgMembers and pending OrgInvites. Project invitation creation does not reserve; project invite redemption rechecks capacity and adds OrgMember. Direct `AddProjectMemberHandler` does not invoke that capacity helper.
- Verified the original runtime-consent gaps and their closure: PR #321 adds explicit first-run workstation selection; PR #330 applies effective-access-based runtime revocation to project and organization membership changes, adds exact device-owner detach without project visibility, revokes command-bound harness tokens and runs failure completion for Pending commands. Running local processes still need a separate daemon stop/ack protocol.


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
- **Workstation selection is closed by PR #321 (merged as `89cd3f7f09c71d74886d1e7d2afab1cc4dcaa90e`):** Pipeline preflight exposes available native workstations and accepts an optional DeviceId; StartPipeline and LaunchSession validate explicit selection, preserve existing task pins/unique history and refuse silent rerouting. Task Detail and MCP expose the same selection. Multiple eligible native workstations require a choice; automatic selection remains only when exactly one is eligible.
- PRs #313 and #314 were closed as superseded. PR #321 is the sole clean-main workstation-selection successor; retain its MCP forwarding and legacy unpinned Ready-session launch behavior.
- **Closed by PR #330 (merged as `6b7669a52269742ad83e351a8e1f2ed386c0a2f9`):** ProjectMember removal and Org Owner/Admin demotion/removal now re-evaluate effective access under the project mutation lock. Only when direct ProjectMember, inherited Org Owner/Admin and System Administrator access are all absent are that user's ProjectRuntime bindings in the affected project detached. Pending project commands are cancelled through normal failure effects, and command-bound harness credentials are revoked for both Pending and Running work. Org membership removal preserves runtimes wherever a direct ProjectMember row remains.
- **Closed by PR #330 — former-member detach:** the authenticated owner of the exact bound device can remove that exact ProjectRuntime even after losing ProjectRuntime/Read. Ownership is rechecked under the project lock. The route exposes no project metadata or LocalRoot; non-owners continue to require ProjectRuntime/Read and Project/Administer.
- Pipeline command cancellation is implemented for pipeline session lifecycle paths. No generic workstation-command stop handshake was found for arbitrary already-running command kinds; cancelling a database row alone must not be presented as proof that a local process has stopped.
- The accepted target remains: explicit selection when more than one eligible native runtime exists; immutable task pin; owner-only exact-binding revocation; suspend/revoke access and pending work when effective project access disappears; preserve all local files/worktrees; use an explicit audited migration to move a pinned task.

### Verification status
- PR #312 and PR #321 are merged (the latter as `89cd3f7f09c71d74886d1e7d2afab1cc4dcaa90e`). The PR #314 code head completed all cross-platform checks before its base became stale; clean-main successor #321 passed a fresh Linux/Windows/macOS run.
- Browser verification of Project Settings and Task Detail is still required. Backend/Application/API/MCP tests for the explicit workstation contract must pass on the exact PR head before merge.


## 2026-12-06 — Context/brief, Decisions and Reports audit

### Verified access behavior
- Context nodes, export and brief compilation are not open RLS-only routes. Read routes require Human or a project-bound ApiToken with `ContextRead`, and the Application handlers repeat the matching `Context/Read` or `Context/Execute` check.
- Normal context upsert/import and constraint creation are Human-only. The dedicated context-draft and constraint-proposal routes allow only the live task-bound `PipelineRole.Actor`; Actor draft content remains `NeedsReview`. Context node deletion and constraint activation/rejection require Project/Administer.
- Decisions list/get are Human or project-bound `ContextRead` token. New decisions are proposed by a Human project member; the separate proposal route admits only a live task-bound Actor token. Accept/deprecate/supersede require a Human Project/Org Owner/Admin. Restoring Decision history also requires Project/Administer.
- Reports routes are Human-only. Generate requires `Report/Create`; list/get require `Report/Read`; context-cost resolves the task and requires `Task/Read`. Report creator attribution is server-derived.

### Implementation in PR #323 — merged (`5d20c0d1`)
- **Task data authorization:** task-scoped compilation requires `TaskRead` in addition to `ContextRead`, because task title and Description are emitted. Missing or cross-project TaskId returns NotFound. Normal Chat and Pipeline harness tokens include TaskRead alongside ContextRead.
- **Scope locators:** Project has no RepoId/TaskId/Path; Repo requires RepoId only; Path requires RepoId and a repository-relative path; Task requires TaskId only. Paths are normalized, and rooted/traversal/dot/control-character segments are rejected.
- **Target ownership:** RepoId must be a Project in the same organization as the owning Context project; TaskId must be a Task in that exact project. Actor task-scope drafts must match the Actor's pinned PipelineTaskId.
- **Compile selection:** Project sections always apply; Repo applies only for the selected Repo; Path applies on exact match or ancestor path with segment boundaries; Task applies only to the exact TaskId. For the same logical SectionId/Key, the most specific applicable scope wins: Project < Repo < deepest Path < Task.
- **Merge/provenance:** Native content is authoritative over imported content within the winning scope. Distinct imported SourcePath files remain distinct. ContextRevision.SourceNodeIds records only effective selected nodes.
- **Review-state boundary:** only Reviewed sections enter CompileBrief. Non-human ContextRead list/get also expose only Reviewed nodes; Human reviewers retain NeedsReview visibility. Human Native upsert creates Reviewed content immediately. Actor drafts/imported files start NeedsReview; changed re-imports reset a previously Reviewed section to NeedsReview.
- **Restore safety:** restoring a deleted Repo/Task-scoped section returns Conflict if its historical Repo or Task target no longer exists.
- **Capsules:** IncludeTreeCapsule and IncludeChangedScope actually gate their content. IncludeHandoff=true returns Validation because no authoritative handoff source exists.
- **Reports:** the list endpoint preserves handler Forbidden as HTTP 403 rather than returning 200/null; an HTTP integration regression test covers a non-member.
- Regression tests cover scope combinations, sibling path boundaries, precedence, source-node isolation, valid/invalid locators, cross-org Repo, cross-project Task, Actor pinning, Human Native creation, draft list/get/compile visibility, re-import review reset, stale-scope restore, and Reports 403.

### Adjacent Context work
- **MCP `context_compile` (#328, merged as `170e280b6f80046f941202bc08ea81f087128e10`):** argument dispatch, task/repo/path/budget forwarding, workspace binding, Actor task pinning and local CodeIndex capsule constraints are implemented. Exact-head Linux/Windows/macOS CI passed.
- **AGENTS.md export (clean-main successor #331):** CompileBrief and ExportAgentsMd will use one shared Project/Repo/Path/Task selector, merge policy and Reviewed-only gate. Repo export includes Project fallback; Path export includes Repo plus matching ancestors; Task and NeedsReview are excluded. #331 is stacked on the current main and requires exact-head CI.
- **Remaining Context gaps:** customer UI still creates only Project-scoped sections; Repo/Path/Task controls and NeedsReview/Reviewed status actions are missing. No composite TaskId foreign key exists yet; decide Task deletion/history semantics and migration/backfill before adding it. Deleting a Repo project currently clears RepoId without updating ScopeType/Path; define tombstone/history semantics and never promote Path guidance to project-wide context silently.

### Workstation/runtime audit status
- **PR #312 merged** as `84f92788d0ca8facae94e311043c44f8a761d328`: Project Settings lists every runtime, status/capabilities and confirmed detach, without disclosing other users' private LocalRoot paths. PR #311 was closed as superseded because it displayed every runtime's local path.
- **PR #321 merged** as `89cd3f7f09c71d74886d1e7d2afab1cc4dcaa90e` after exact-head Linux/Windows/macOS CI passed. It requires explicit DeviceId when multiple native workstations are eligible, preserves task pins and unique legacy owners, refuses silent rerouting, supports explicit launch of unpinned legacy Ready sessions, and exposes selection through Task Detail and MCP.
- PRs #313 and #314 have already been closed as superseded; PR #321 is the sole workstation-selection merge target.
- **PR #330 merged** as `6b7669a52269742ad83e351a8e1f2ed386c0a2f9`: effective-access revocation now runs when a ProjectMember is removed and when an Org Owner/Admin is demoted, removed or leaves. It scans only projects in the authorized organization and revokes a user's runtime only if no direct ProjectMember, inherited Org Owner/Admin or System Administrator access remains. Direct ProjectMember relationships are preserved when an Org membership is removed.
- **Exact former-member detach is closed by PR #330:** the authenticated owner of the exact bound device can detach their legacy ProjectRuntime after losing project visibility through a narrowly scoped route; it reveals neither project metadata nor LocalRoot. Other callers still require ProjectRuntime/Read and device-owner or Project/Org Admin authority. Detach serializes with harness-token issuance by locking the exact runtime row.
- **Command/credential revocation is closed by PR #330:** Pending runtime-scoped commands are cancelled through normal failure completion effects so pending sessions, subtasks, evals/reviews and proposals are not stranded. Command-bound harness tokens are revoked for both Pending and Running commands. Running command rows/processes remain Running; revoking their API token does not terminate an already executing local process.
- **Still open:** there is no generic daemon stop/ack protocol for every arbitrary workstation command. The 2026-12-08 server-issued stop/ack protocol covers `RunPipelineSession`; ordinary `ChatPrompt` cancellation continues through the existing `ChatAbort` control command. `RunReviewCheck`, GitLand, RepoPatch, client update and other long operations still need command-specific stop/ack contracts. Never describe a database cancellation or token revocation alone as proof that the local process stopped.

### Next audit actions
- PR #323 (Context server contract), #321 (explicit workstation selection), #318 (runtime inventory UI/audit), #312 (runtime inventory UI) and #330 (effective-access runtime revocation) are merged.
- Complete PR #331 (shared CompileBrief/AGENTS export selector) after exact-head Linux/Windows/macOS CI.
- Add customer Context UI for Repo/Path/Task and NeedsReview/Reviewed actions.
- Define TaskId FK/backfill and Repo deletion/tombstone policies.
- Extend the capability-gated stop/ack protocol from `RunPipelineSession` to the remaining long-running command kinds, starting with `RunReviewCheck`; retain recovery and explicit unconfirmed-stop semantics for older clients.


## 2026-12-08 — Pipeline prompt cancellation stop/ack implementation

### Confirmed runtime gap
- Server-side Pipeline cancellation previously closed the application session, moved a Running `RunPipelineSession` command directly to terminal `Cancelled`, and revoked its Harness token.
- Harness-token revocation prevents subsequent authenticated API writes; it does not cancel the local NativeAgentRuntime generation or its awaited process work. A terminal server row was therefore not proof that the workstation had stopped.

### Implementation in the current feature branch
- Added device-scoped `CancelRunningCommand` in the existing Control delivery lane. Its payload identifies the exact target command ID and claim generation (`Attempts + 1`). The command is queued only when the device heartbeat advertises `pipeline-stop-ack-v1`; new daemons advertise it independently of Git availability.
- The generic human-facing device-command endpoint now rejects `RunPipelineSession` as well as `CancelRunningCommand`; only trusted Pipeline lifecycle handlers can create execution and stop-control rows. This prevents manual command enqueue from bypassing session/task/queue validation.
- Pipeline cancellation now cancels Pending `RunPipelineSession` rows immediately. For Running rows it revokes command-bound Harness tokens immediately and keeps the original row Running. A capable daemon receives one exact-generation stop request; a legacy daemon receives no unknown enum and the row records that local stop is unconfirmed.
- The daemon stores a linked execution CancellationTokenSource for each in-flight ChatPrompt/RunPipelineSession turn. A matching stop request cancels only that ID + generation. A stale generation is a no-op and cannot cancel a later attempt.
- After the executor returns from cancellation and its local cleanup completes, the daemon posts `Cancelled=true` on the original command's normal completion route only after all managed services confirm process exit. If a service reports `stop-failed`, no acknowledgement is sent and the original row remains Running for at-most-once Recovery. The server accepts an acknowledgement only for the matching generation while the target command remains Running and only when a server-issued stop row exists for the same project, device, command id and generation in `Running` or `Succeeded` state. A still-Pending stop row is not sufficient because the daemon has not yet claimed the request. Generic user-facing command enqueue rejects the stop-control kind.
- The control request itself is idempotent and device-scoped. The FIFO queue waits for all Running Planner/Review/Actor commands to exit: a cancelled Planner or Review, or an Actor whose result/failure was manually recorded, releases the next transition only after its exact stop acknowledgement. Pending commands can be cancelled and released immediately. Manual Launch/Retry also reject another session while any previous Pipeline command for the task remains Running; Restart is blocked until those commands are acknowledged or recovered. Older daemons do not receive the new control enum; their still-Running at-most-once row is resolved by normal completion or recovery, which then retries queue dispatch. No schema migration was introduced.

### Scope boundary
- This protocol currently covers long-running `RunPipelineSession` commands, which already run a parallel control poller. Ordinary `ChatPrompt` cancellation continues to use the existing `ChatAbort` control command. It does not claim to stop every running workstation command. `RunReviewCheck` is handled conservatively for now: Pending checks are cancelled and their ReviewRun is failed, while Running checks remain Running with an unconfirmed-stop diagnostic until normal completion or at-most-once Recovery. Restart and task deletion are blocked while a ReviewCheck is Running; restart and deletion are also blocked while a Pipeline agent command still awaits stop acknowledgement/recovery. Project deletion is blocked while any project-scoped Pipeline/ReviewCheck command is Pending or Running; no workstation stop or cleanup command is sent by project deletion. Manual Task Status changes are blocked while a Pipeline session is open or Pipeline/ReviewCheck work is queued/running. Guarded ReviewCheck status writes retain tenant filters rather than expanding the production RLS-bypass allowlist. GitLand, RepoPatch, client update and other long operations still need explicit per-command cancellation contracts or a later generic stop/ack design.
- Pending work is still cancelled immediately because it has not started locally. A Running row must not be changed to terminal Cancelled before the workstation acknowledgement.
- Local project files and worktrees are never deleted or rolled back by cancellation. SaaS billing, Control Plane and tenant/schema behavior are unchanged.

### Verification status
- Application regression tests now distinguish Pending immediate cancellation from Running stop-request/acknowledgement behavior, including immediate Harness credential revocation and queue hold for human Actor result/failure and Review reopen paths.
- Daemon regression coverage exercises control-lane cancellation for one exact generation and verifies the original completion carries `Cancelled=true`.
- Cross-platform CI and race/interleaving validation remain required before merge. The new server-issued stop/ack implementation covers `RunPipelineSession`; ordinary Chat cancellation continues through `ChatAbort`. Arbitrary workstation command kinds still need their own cancellation contract. It is not a claim that arbitrary process trees are OS-sandboxed or universally terminated.
- A call-site audit found that several handlers saved session/task changes before invoking the stop-request helper, then committed without saving the newly added control command. Added explicit persistence before commit at each direct call site and in the shared Actor helper; lifecycle tests verify the stop row is present after the handler returns.
- The cancellation helper re-reads and guards each target by current status and attempt count, so a concurrent recovery/reclaim is reconciled to the current generation rather than emitting a stale stop request or leaving newly Pending work runnable.

## 2026-12-08 — Project-only invitation consent and shared workspace seat accounting (merged PR #396)

### Verified gap and implementation

- Direct Project invitation acceptance previously created an `OrgMember(Member)` for a user without Org membership and expired a matching pending Org invitation. The Project invite could therefore consume a separate Org invite, including one granting Org Admin/Owner, without explicit consent to that Org role.
- Accepting/registering through a Project invitation now creates only `ProjectMember`. A separate Org invitation remains Pending until the user explicitly accepts that Org invitation.
- `members` quota accounting now counts distinct active users reached through either `OrgMember` or any `ProjectMember` in the workspace, plus unique pending Org/Project invitation emails not already represented by an active member.
- Project invite creation now reserves a workspace seat and serializes its duplicate check, capacity check and insert under the existing organization advisory transaction lock.
- Direct `AddProjectMemberHandler` now uses that same organization capacity lock and shared seat evaluator, in addition to the existing project row lock. Org invite create/accept, Project invite accept and invite-based registration use the same evaluator.
- No database schema change or migration was required. Owner-invite authority revalidation, organization lifecycle checks, authorization boundaries and audit writes remain in place.

### Regression coverage

- Replaced tests that asserted Project invite acceptance automatically joined the Org or expired a separate Org invite.
- Added coverage for both logged-in acceptance and new-account registration when both Project and Org invitations exist; the Project invitation grants only project access and leaves the Org invitation Pending.
- Added coverage for deduplicating an OrgMember + ProjectMember as one seat, reserving a seat when creating a Project invite, and denying direct ProjectMember addition when the shared workspace cap is full.
- PR #396 was merged on 2026-12-08 at `0c64ae2f3b6ae6991e506644188873a2125c9690`. Its exact source head `fa2a94ada53c17790f104af9fe60b46e6dd843b7` passed all three required checks: Linux/PostgreSQL, Windows and macOS (workflow run [#48058523729](https://github.com/vitalyKl/ProjectBeacon/actions/runs/48058523729)).

### Remaining SaaS work

This PR closes the project-only invitation and shared member-seat accounting items only. It does not implement Personal workspace onboarding/conversion, project soft-delete/restore/purge, payment provider integration, checkout/webhooks/refunds/reconciliation, individual data erasure or retention policy. These remain separate audit workstreams. Control Plane roles, TOTP, audit and operator infrastructure were not changed by this PR.

## 2026-12-08 — Audit baseline reconciliation and .NET 10 LTS prerequisite

### Repository baseline

- Reconciled this journal and the product-functionality audit plan against `main` at `0c64ae2f3b6ae6991e506644188873a2125c9690`.
- PR #396 is merged; exact-head Linux/PostgreSQL, Windows and macOS CI passed. The previous journal entry and SaaS foundation wording that described the PR as open / CI-pending were stale and have been corrected.
- The full audit includes SaaS and Control Plane workstreams. Project-only invitation consent and shared seat accounting are complete; Personal/Team self-service, project soft-delete/restore/purge, payment provider integration, individual data lifecycle/retention and remaining Control Plane operational acceptance are still open as separate work.

### .NET support and repository configuration

- All 16 `.csproj` files currently target `net9.0`. `global.json` pins SDK `10.0.401`; CI and release workflows install `10.0.402`.
- Central ASP.NET Core / EF Core package references remain on `9.0.8`; `Npgsql.EntityFrameworkCore.PostgreSQL` is `9.0.4`; local `dotnet-ef` is `9.0.0`.
- The root Dockerfile already builds with `mcr.microsoft.com/dotnet/sdk:10.0`, but its runtime stage still uses `mcr.microsoft.com/dotnet/aspnet:9.0-bookworm-slim`. CI and release also hard-code the CLI test assembly path under `net9.0`.
- .NET 9 support ended on 2026-11-10. The approved migration target is .NET 10 LTS. No target framework, package, SDK, Docker runtime or database migration was changed in this audit-status update.
- Added a prerequisite Phase -1 to the audit plan. Migration implementation is being consolidated in [PR #400](https://github.com/vitalyKl/ProjectBeacon/pull/400), which adds the complete .NET 10 runtime, ASP.NET forwarded-header and Ubuntu container alignment; PR #404 is a duplicate subset pending closure. Exact-head CI, PostgreSQL migration checks and staging smoke are still required.

### Scope boundary

- This update changes audit documentation only. It does not modify SaaS behavior, Control Plane permissions or deployment, billing providers, tenant data, database schema, workstation behavior or the MAF draft PR #402.

## 2026-12-08 — Project Trash, 30-day restore and server-side purge (PR #399)

### Contract implemented in the feature branch

- Added `DeletedAtUtc` and `PurgeAtUtc` to Project. Soft-delete sets a fixed 30-calendar-day deadline; restore is accepted only strictly before that deadline. Both transitions advance the Project revision.
- Normal project lists/current-project lookups and project-scoped EF queries exclude deleted projects. The PostgreSQL migration updates the parent Project RLS policy and all project-scoped child policies so a deleted parent hides retained Projects/Tasks/Releases/other project data even from a tenant using only the exact ProjectId GUC. Explicit unscoped lifecycle/Worker paths remain bounded by exact project/org predicates.
- Lifecycle authorization is narrower than `Project/Administer`: only the exact Organization Owner or System Admin can delete, restore or list Trash. Project Owner/Admin and Org Admin are denied.
- Soft-delete is permitted even with Release history. It preserves the Beacon graph for recovery, revokes active project API tokens, expires pending Project invites, and does not restore credentials/invites when the project is restored.
- Delete fails closed while any project workstation command is Pending/Running, a PipelineSession is Ready/Active/WaitingForUser, or a non-archived ChatSession is Streaming. Existing shared mutation gates reject subsequent pipeline, runtime/workstation, Git and Release work for deleted projects.
- Added org Trash/Restore endpoints and Project Settings UI with local-time DeletedAt/PurgeAt display and permission-gated restore/delete actions in EN/DE/JA/RU/ZH.
- Worker purge runs in bounded batches, rechecks the exact PurgeAt deadline under the same Project row lock, and defers if an active workstation command reappears. It removes restrictive FK dependents in dependency order (remote landing proofs, candidate snapshots, milestones, task lineage, API tokens, commands and Releases), clears only external RepoId references to the deleted project, then cascades the remaining project-owned Beacon data.
- Purge deletes the Beacon-side ProjectRuntime binding but preserves the user-owned DaemonDevice. No local folders, Git repositories or worktrees are deleted, and no filesystem cleanup command is sent to any workstation. AuditEvents remain under the separate audit retention policy.

### Regression coverage

- Application tests cover exact Organization Owner/System Admin authorization, rejection for Project Admin/Org Admin, 30-day restore cutoff, preservation of Release data, token revocation, expired invitations, scoped reads hiding retained data, pending/running command protection and live Pipeline/Chat session protection.
- Worker tests cover the recovery deadline, active-command deferral and purge through Release/Candidate/Milestone/Hotfix/ForwardPort/RemoteLandingProof/API-token/WorkstationCommand restrictive relationships while retaining the user-owned Device.
- PostgreSQL tests cover the exact ProjectId tenant RLS view and the real `beacon_runtime` role; BUnit tests cover Trash/restore controls and visibility.

### Verification status

- After rebasing onto the audit baseline and current main, PR #399 head `f9724eba1eafacbd095d4c94a4be5f55d6725f94` passed Linux/PostgreSQL, Windows and macOS in workflow run [#48136710542](https://github.com/vitalyKl/ProjectBeacon/actions/runs/48136710542). The PR merged as `9f7a8ed6662168993dfa8ef20290be1366a0eca4`.
- Production browser/VPS acceptance, actual deployment migration/rollback and verification that the configured Worker runs the purge service are operational checks and are not claimed complete by CI.

## 2026-12-08 — .NET 10 LTS platform migration (P0)

### Confirmed platform gap

- All 16 production/test csproj files targeted `net9.0`, while `global.json` and GitHub Actions already used SDK 10. This was an SDK-only update, not a runtime migration.
- Docker build used SDK 10 but runtime used `aspnet:9.0-bookworm-slim`, so a net10 deployment could not be considered complete without aligning the shared runtime.
- Central ASP.NET Core/EF Core/SQLite/Extensions packages were on 9.0.8, Npgsql EF provider was 9.0.4, and the local `dotnet-ef` tool was 9.0.0.
- Microsoft ended .NET 9 support on 10 November 2026. This was a security/support P0, not an optional modernization item.
- .NET 10 is selected as the production target because it is the supported LTS release; .NET 11 is the newer STS release and is intentionally not substituted in this migration.

### Implementation in PR #400 (`chore/dotnet10-lts-migration-2026-12-08`)

- Retargeted all 16 production and test projects to `net10.0`, including API, Application, Domain, Infrastructure, Web, Worker, CLI, OpsAgent and DockerLogProxy.
- Pinned `global.json` to SDK 10.0.402; CI and release workflows already install that SDK patch and now execute CLI tests from `net10.0` output paths.
- Updated Microsoft ASP.NET Core, EF Core, SQLite, Extensions and ProtectedData packages to 10.0.15; upgraded `Npgsql.EntityFrameworkCore.PostgreSQL` to 10.0.4 and `dotnet-ef` to 10.0.15. EF Design 10 uses the compatible MSBuild 18.7.1 / Roslyn 5.12.0 toolchain; MSBuild runtime assets are excluded from application outputs. Central transitive pinning keeps Pkcs/Xml at 10.0.15 and SSH.NET at patched 2026.0.1. Testcontainers PostgreSQL is upgraded to 4.17.0, which no longer relies on the vulnerable older SSH.NET line; fixture builders now use the explicit image constructor.
- Updated the EF model snapshot's ProductVersion only; historical migration designer files remain untouched. CI's `has-pending-model-changes` guard must prove that no schema migration is required.
- Aligned Docker build/runtime with explicit `sdk:10.0-noble` and `aspnet:10.0-noble` images. .NET 10 no longer publishes Debian-based images; Ubuntu Noble is therefore an intentional OS-base transition and requires staging smoke verification.
- Replaced obsolete ASP.NET forwarded-header `KnownNetworks` / `Microsoft.AspNetCore.HttpOverrides.IPNetwork` use with `KnownIPNetworks` / `System.Net.IPNetwork`. The app accepts the previous `KnownNetworks` configuration key during transition; Compose now emits the new key. Regression coverage verifies both.
- Retargeted the dynamic CodeIndex test fixtures and updated developer/runbook instructions and the product audit's P0 phase.

### Exact-head verification required (pending after rebase)

- The first PR #400 CI run found a missing BUnit `ITenantContext` registration and an invalid global-count assertion in `LiveDaemon_LongStale_ConcurrentTicks_OnlyOneWins`: `CommandRecovery.RecoverAsync` returns all stale rows in the shared PostgreSQL test DB, not only the target command. The fixture now registers the interface, and the concurrency test asserts the target row's final status/attempt count rather than the global recovery total. The tests also retain explicit `Organization` aliases to avoid the namespace/type collision.

- Linux authoritative PostgreSQL lane, Windows, macOS, all seven test modules, formatting and EF migration guard must pass on one exact commit.
- Review .NET 10 / ASP.NET Core 10 / EF Core 10 breaking changes, especially forwarded-header trust configuration, cookie redirects for API endpoints, EF SQL parameter-name changes and test/container output permissions.
- Staging acceptance must cover Web, Control Plane, Worker, OpsAgent, DockerLogProxy, PostgreSQL migration startup, cookie/Secure headers, TOTP, heartbeats, and cleanup services.
- Build and deploy an immutable image digest. Confirm rollback behavior before production; do not roll back runtime binaries across an incompatible schema or data migration.

### Source references

- [Microsoft .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy)
- [Microsoft .NET 8/9 end-of-support announcement](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/)
- [ASP.NET Core 10 forwarded-header breaking change](https://learn.microsoft.com/en-us/aspnet/core/breaking-changes/10/ipnetwork-knownnetworks-obsolete?view=aspnetcore-10.0)
- [EF Core 10 breaking changes](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-10.0/breaking-changes)
- [Default .NET 10 container images use Ubuntu](https://learn.microsoft.com/en-us/dotnet/core/compatibility/containers/10.0/default-images-use-ubuntu)

## 2026-12-09 — .NET 10 LTS, multi-organization project creation and project search

### Platform migration

- PR #400 merged as `5dd1afd1d2e9b2194a94adddf59aac8c53d47ca9`. All 16 production/test projects target `net10.0`; SDK 10.0.402, ASP.NET Core/EF Core packages 10.0.15, Npgsql EF Core 10.0.4, dotnet-ef 10.0.15, compatible MSBuild/Roslyn and Ubuntu Noble Docker runtime are aligned.
- Exact-head CI on Linux/PostgreSQL, Windows and macOS passed: Build, EF `has-pending-model-changes`, all seven test modules and formatting.
- This closes the repository/runtime migration prerequisite. Staging smoke, PostgreSQL upgrade/rollback rehearsal, immutable image deployment and production rollback verification remain operational acceptance items.

### Organization selection during project creation

- PR #401 merged as `93b4470ffb1408451a24b998f69d9f3983143bec`. `/projects/new` now lists active organizations administered by the authenticated human and allows creating a project in any selected managed organization.
- A follow-up fixed PostgreSQL FORCE RLS discovery by first reading only the actor's exact Owner/Admin OrgMember ids in an explicit unscoped RLS window, then selecting active organizations from that bounded id set.
- Fix commit `279a05ccb91cb49530fd71368dbea39e38900092` passed exact-head Linux/PostgreSQL, Windows and macOS CI. Ordinary Org Members still do not inherit project visibility from Org membership alone.

### Deterministic project-wide search (PR #411)

- Added `ProjectSearchHandler` for project metadata, task title/description/review notes, Context sections, Decisions, Releases and Reports. It requires a verified human plus `Project Read`, and all category queries are constrained to the exact ProjectId while keeping EF filters and PostgreSQL RLS active.
- The first version uses deterministic case-insensitive substring matching, title-first ranking, 2–120-character query validation, a result cap of 1–50 and bounded display snippets. It does not use embeddings/RAG, local filesystem scanning or cross-tenant/global search.
- Added the Search page and Ctrl+K entry. A review found the Command Palette trigger is hidden below 960px; Search is now also present in the desktop sidebar and mobile More menu, with BUnit navigation assertions.
- A snippet correction retains matching Review Notes and Release target-version/branch text when those fields produced the match.
- Final PR #411 head `1327540b5d25612a88dff0c60bae0411047e7ef3` passed Linux/PostgreSQL, Windows and macOS, including all seven test modules, EF model guard and formatting (workflow run [#48276026072](https://github.com/vitalyKl/ProjectBeacon/actions/runs/48276026072)). PR #411 merged on 2026-12-09 as `f5bf0abbde4f578585d4fd52182b8232b1797a6d`.

## 2026-12-09 — OpenCode documentation drift rechecked

- Current `dotnet project docs/mcp-host.md` describes `NativeAgentRuntime` running locally in `beacon client`, states that there is no `opencode serve` dependency or OpenCode compatibility runtime, and says `InitProject` does not write OpenCode configuration.
- Current `SECURITY.md` contains no OpenCode runtime/config or credential entry. Old mentions in historical migration/ADR/archive material are intentionally retained as historical records.
- The two stale-document rows in the product audit's drift inventory are now marked RESOLVED. This closes the documentation-only scope of PR #408; it does not claim that every historical OpenCode string has been removed from the repository.

## 2026-12-09 — Customer Attention, Notifications and Readiness contract inventory

- Added docs/customer-attention-notifications-readiness-contract-2026-12-09.md as a design proposal; no runtime behavior or schema changes were made.
- Confirmed the current boundaries: IUiNotificationService is transient Snackbar feedback; Proposal Inbox is a separate review workflow with project-specific authorization; PipelineActivityV1 is task/session execution data; AuditEvents are security/operator evidence and must not be surfaced directly in customer attention.
- Current MainLayout attention badge counts only the Proposal Inbox aggregate; there is no persisted per-user notification/read/dismiss store or general attention feed.
- The source/recipient inventory identifies a concrete Pipeline Forms mismatch: ListWaitingPipelineTasksHandler lists waiting sessions for project members, while ReplyPipelineFormHandler also requires the replying user to own the workstation bound to that form. Do not send personal notifications until the recipient and answer-authorization contracts agree.
- Workstation commands carry optional RequestedByUserId; older/system-generated commands without a requester need an explicit fallback policy, not a broadcast to project members. Provider connection and MCP CRUD currently do not persist a last-tested health result.
- The proposal requires source references rather than content copies, recipient-scoped idempotency, transactional/outbox delivery, source reauthorization on open, independent read/dismiss state, explicit retention/erasure decisions, exact RLS tests and credential-owner checks for opt-in readiness diagnostics.
- The new proposal is not final product approval: event kinds/recipients, Pipeline responder policy, retention, readiness visibility and refresh mechanism remain open. No notification table, event producers, bell, SignalR channel or readiness test action was added.


## 2026-12-09 — Dashboard recent-task date provenance

### Confirmed behavior and correction
- The Dashboard recent-task list previously displayed `CompletedAt ?? CreatedAt` as an unlabeled timestamp. For an unfinished task, that is its creation time, not its last update or last activity.
- `RecentTaskDto` now carries `IsCompletionTimestamp`; both `ListMyProjectsHandler` and `GetProjectOverviewHandler` set it from `CompletedAt.HasValue`.
- Dashboard labels each value as `Created` or `Completed` and emits an ISO `datetime` attribute while retaining local display formatting. The panel is named Recent Tasks rather than Recent Activity.
- The same distinction is asserted for the overview DTO and the project-list DTO. Labels are localized in EN/DE/JA/RU/ZH.
- This is intentionally not presented as a complete activity history. A true last-activity date needs a persisted task update/activity source; until that exists the UI identifies the actual timestamp rather than implying edits or status changes.


## 2026-12-09 — Prevent Pipeline reset after verified delivery

### Confirmed risk and correction
- Task Detail already hides RestartPipeline for Done/Closed tasks, but a direct authorized Application/API call could previously reset a completed task.
- A verified external GitHub merge is represented by immutable `RemoteLandingProof`, unique per project/task. Reusing the same task after delivery would leave historical proof attached to a later run and prevent recording a second proof under the unique key.
- `RestartPipelineHandler` now rejects Done tasks, Closed pipelines, and any task that already has an immutable RemoteLandingProof. The check runs after the project mutation gate and task reread, before mutable state reset.
- Regression tests verify that closed delivery state and proof remain unchanged, and that a proof also blocks reset if mutable Task status/stage ever become inconsistent.
- Continue work after delivery in a follow-up task/hotfix flow. No proof mutation/deletion or schema change.


## 2026-12-09 — Chat session runtime ownership

### Confirmed trust-boundary issue and correction
- `CreateChatSessionHandler` previously selected the oldest `ProjectRuntime` in the project without checking who owns the workstation. If another member attached a runtime first, a caller could create Chat work on that member's device and use the device owner's private provider connection.
- Chat creation now joins the exact project's runtime rows to workstation records and selects only a non-revoked device owned by the requesting user. It prefers the oldest caller-owned runtime that is online. If the project has runtimes but none owned by the caller, the handler returns an explicit `OwnedWorkstationRequired` result; if the caller's own runtime is offline, it returns the existing client-offline result.
- `/chat` and ChatDock display the workstation-ownership explanation and link to Project Settings. API derives UserId from authenticated ActorContext; Web derives it from the authenticated principal.
- Regression tests cover selecting the caller's runtime when another member's older runtime is attached first, and rejecting a caller with no owned runtime without queuing a command or creating a ChatSession.
- Project runtime attachment remains explicit sharing of workspace access, not transfer or sharing of private provider credentials.


## 2026-12-09 — Propagate cancellation into local eval/review-check processes

### Confirmed issue and correction
- `WorkstationEval` invoked `EvalCheck.Execute` synchronously without passing its cancellation token. Cancelling an Eval or ReviewCheck command therefore cancelled the server/daemon wait path but could leave the child check process running against the temporary worktree.
- `EvalCheck.Execute` now passes the token into `ProcessRunner.RunAsync`; all three call sites in `WorkstationEval` pass the original command token, and the legacy `RunReviewCheck` entry point also accepts and forwards the token from `DaemonCommandExecutor`.
- When that token is cancelled, `ProcessRunner` kills the entire child process tree, waits for the direct process to exit and drains stdout/stderr before returning the cancellation to the caller. This preserves the invariant that an isolated worktree is not cleaned up while the check process is still using it.
- Added a cross-platform regression test using a long-running shell command and a short cancellation window.
- This does not implement generic Pipeline model-turn Stop/Ack; that remains a separate protocol from local eval/review-check execution.


## 2026-12-09 — Explicit target for model runtime diagnostics

### Confirmed ambiguity and correction
- ProjectRuntime consent prevents reading or controlling an unattached member workstation, but when multiple attached workstations were online the proxy still selected one by heartbeat ordering. That made status/control target ambiguous and could send reload/unload to an unintended shared runtime.
- The model proxy now accepts an optional `deviceId` and resolves it only against online ProjectRuntime rows for the exact ambient project. With no requested device it proceeds only when exactly one attached runtime is online; zero or multiple candidates fail closed.
- The Agents → Runtime Diagnostics panel lists attached workstations, defaults only when one is online, and requires explicit selection when several are available. Reload/Unload pass the chosen device and remain Project/Admin-only.
- API endpoints and Application commands carry the optional target; default proxy implementations fail closed for explicit selection they do not support. Regression tests cover multiple online runtimes and verify status/reload/unload forward the selected target.
- This is distinct from Pipeline workstation pinning: diagnostics selects a project-attached model runtime; Pipeline pins one execution workstation for a task.


## 2026-12-09 — Preserve review notes during remote landing reconciliation

- External GitHub merge reconciliation previously overwrote a non-empty Human/Agent `ReviewNotes` value with an autogenerated PR/SHA trace, although that trace already belongs in immutable `RemoteLandingProof`.
- Reconciliation now preserves existing non-empty Review Notes and uses its generated merge summary only when no review summary exists. If that fallback changes `ContentRevision`, it is recorded as a Device-attributed `ContentVersion`.
- Regression tests cover both preservation of the prior human snapshot and revisioned persistence of the generated fallback note. No schema or merge-proof behavior changes.


## 2026-12-09 — Typed review and delivery evidence in Task Detail

- Task Detail previously showed LandingAttempt details but did not expose a safe read model for the exact latest ReviewRun or immutable external GitHub merge proof.
- `PipelineStateDto` now exposes a limited `ReviewRunProofDto` without `ArtifactRef`, actor/device IDs or check command hash. It separately exposes `RemoteLandingProofDto` only when the proof is tied to the exact latest LandingAttempt or to the latest approved landing ReviewRun for a closed task without a Beacon LandingAttempt.
- The match includes ProjectId, TaskId, ReviewRunId, source SHA, device and target branch; a proof from a different task/review/attempt is not attached by TaskId alone.
- TaskPipelinePanel distinguishes Review Check Evidence from Verified GitHub Merge. Review Notes remain the task-level human/agent summary and are not overwritten by this projection.
- Regression tests cover exact task binding, external merge without LandingAttempt, mismatched ReviewRun, and UI non-disclosure of local artifact/actor details. No schema change.


## 2026-12-10 — Preserve Task context when handing ChatDock to full Chat

### Confirmed issue and correction
- ChatDock already sends the current `TaskId` with each prompt, and `SendChatPromptHandler` validates that the task belongs to the chat session's project. The `Open full chat` link previously forwarded only `sessionId`; `Chat.razor` did not restore or send the TaskId, so subsequent messages after handoff lost task context.
- `ChatDock.FullChatHref` now carries both the explicitly selected sessionId and current route TaskId. The full Chat page reads the optional taskId query, revalidates it through `GetTaskHandler` using the authenticated actor and exact current project, displays the active context, and forwards the validated ID on every prompt. New sessions created from that contextual full Chat page retain the task title.
- Added bUnit coverage for Dock session/task query handoff and full Chat context restoration.
- The separate hidden-polling concern is already addressed: `ChatDock.PollAsync` checks `_visible` before any waiting-task/session reads, and `ChatDock_PausesBackgroundReadsWhileHiddenOnFullChat_AndRefreshesWhenVisible` verifies no DB reads while hidden and resumption after return.
- No ChatSession schema change. Context remains an explicit per-prompt association rather than silently mutating the persisted conversation.


## 2026-12-10 — Pin per-task delivery evidence in immutable Release Candidates

### Confirmed gap and correction
- Candidate snapshot schema v1 froze Release/milestone/task scope and top-level prepared/candidate/tree/manifest SHAs, but did not freeze the ReviewRun, local LandingAttempt or external RemoteLandingProof for each included task.
- Candidate snapshot schema v2 now captures, per task, the selected completed ReviewRun check proof, the latest local landing attempt and the latest external GitHub merge proof. The linked ReviewRun is preferred over an unrelated later review; missing evidence and source-SHA mismatches become explicit warnings.
- VerifyReleaseLanding rebuilds the v2 snapshot from the current database while holding the project mutation lock and compares it with the original immutable Prepare snapshot. A task/evidence change after Prepare returns Conflict and does not enqueue a workstation command. Schema v1 Candidates remain readable, but cannot be re-prepared on the same immutable Release; create a new Release and run Prepare to capture v2 evidence before verification.
- Release list/detail expose a safe typed Candidate evidence projection. The DTO omits raw PreparationResultJson/SnapshotJson, task descriptions/review notes, review findings, artifact/transcript references, command hashes and actor/workstation identifiers. Only a strictly validated HTTPS GitHub pull-request URL is projected from the Prepare result.
- Roadmap shows candidate/base/prepared/tree/manifest SHAs, capture time, warnings, and per-task review/local/external delivery provenance. The tag-time release manifest validator accepts integer snapshot schema 1 or 2 and rejects unsupported versions.
- No database migration and no new executor. The unified project-wide Delivery overview is now a separate read-only surface; it does not add a second executor.


## 2026-12-10 — Pipeline cancellation notification waits for stop acknowledgement

### User-visible contract correction
- Task Detail previously displayed "Work cancelled" as soon as the application handler recorded cancellation, which could imply that a running workstation process had already stopped.
- The current Pipeline cancellation path sends a device-scoped `CancelRunningCommand` only when the daemon advertises `pipeline-stop-ack-v1`. Its payload binds the exact target command id and claim generation, so a stale request cannot stop a later attempt.
- The daemon cancels that linked execution turn, waits for runtime cleanup and managed-service process exit, and posts `Cancelled=true` on the original command only after stop succeeds. The original Running row remains active until that acknowledgement is accepted.
- Legacy daemons or a failed/unconfirmed managed-service shutdown do not receive an unsupported command and are not marked cancelled. Harness access is revoked, the row remains Running with explicit diagnostics, and at-most-once recovery settles the stale generation before the queue advances.
- Task Detail now reports that cancellation was requested and that the workstation must confirm the stop. Updated EN/RU/DE/JA/ZH. This does not claim that Eval/ReviewCheck or other command types have generic process cancellation.


## 2026-12-10 — Organization profile for Org Members without projects

### Narrow contract correction
- `Org/Read` already allowed an active Org Member to read the exact organization profile, but `/organization` required a project-bound or Org-bound circuit tenant before it could discover the member's organization.
- `ListOrgsHandler` now performs a deliberately narrow unscoped read: it derives active OrgIds only from `OrgMember` rows for the authenticated `Actor.UserId`, then returns only those exact organizations. It does not enumerate projects or other tenant data.
- The Organization page discovers that list, preserves a valid preferred selection, and binds an Org-only context locally for the selected profile/authorization operation. The general circuit tenant and API tenant resolution are unchanged.
- An Org Member without ProjectMember can read the profile and self-leave; roster, invitations and management controls remain Owner/Admin-only. `RemoveOrgMemberHandler` uses the exact Org-only tenant context for self-leave. Existing last-active-Owner and operator-account guards remain in force; independent ProjectMember rows are not cascaded.
- BUnit and Application regression tests cover exact membership discovery, outsider exclusion, self-leave and the profile-only UI surface. `RlsRuntimeRoleTests` additionally runs `ListOrgsHandler` as the non-superuser PostgreSQL runtime role from a tenant bound to another Org, verifies the explicit unscoped RLS window and confirms the handler returns only the caller's exact memberships (and none for an outsider).
- No broad Org-only tenant/API scope was introduced; no schema change.


## 2026-12-10 — Dashboard Pulse uses only reviewed Project Context

### Confirmed scope leak and correction
- `GetProjectPulseHandler` queried `goals` and `definition_of_done` sections across all Context scopes and let `PickBrief` prioritize scope/review ordering. A `NeedsReview` Project draft could therefore appear in the Dashboard brief, and Repo/Path/Task sections could become a project-level fallback.
- The source query and `PickBrief` now both require exact `ContextScopeType.Project` plus `ContextReviewState.Reviewed`. The two predicates are deliberately repeated so future callers cannot bypass the boundary by supplying a mixed-scope section list.
- Existing pulse tests now seed Reviewed Project sections. A regression test proves that a draft Project section and Reviewed Repo/Path/Task sections yield no Dashboard brief.
- No Context authoring/review workflow, storage, schema or export behavior changed.


## 2026-12-10 — Persist Pipeline retry attempt lineage

### Confirmed gap and correction
- `RetryPipelineSessionHandler` created a new `PipelineSession` while retaining the previous row, but there was no typed relationship between attempts. `Subtask.ReopenCount` is a subtask lifecycle counter, not a generic Planner/Actor/Review attempt number.
- `PipelineSession` now stores a one-based `AttemptNumber` and nullable `RetryOfSessionId`. First runs remain attempt 1; each retry increments the preceding session's attempt number and points to that exact parent, preserving separate retry chains even when multiple turns exist for the same role.
- The API DTO exposes both fields; Task Pipeline, Task Detail Activity and subtask cards show the attempt number. Failed/closed prior sessions remain immutable history.
- Added a database migration with existing rows backfilled to attempt 1, plus regression assertions for Planner and Actor retry lineage.
- Usage metrics remain a separate concern: raw workstation result JSON is not promoted into normalized per-attempt usage by this change.


## 2026-12-10 — Reconcile current feature index with merged workstreams

- Corrected the feature index to reflect merged PR #396: Project invitations grant ProjectMember only, Org invitations remain independent, and the shared `members` entitlement counts distinct active users across OrgMember/ProjectMember plus unique pending Org/Project invitation emails under the organization transaction lock.
- Corrected the feature index to reflect merged PR #399: 30-calendar-day Project Trash/Restore, Organization Owner/System Admin lifecycle authorization, EF/RLS hiding and server-side purge are shipped; user-owned devices and workstation files/worktrees are not deleted.
- Corrected the feature index and audit roadmap to reflect merged PR #411: deterministic exact-project search is shipped and its final Linux/PostgreSQL, Windows and macOS CI passed.
- These corrections change documentation status only. Personal workspace onboarding/conversion, provider-backed billing, individual data-subject export/erasure, durable customer Attention/Notifications and production/browser acceptance remain separate open workstreams.

## 2026-12-10 — Preserve Task-scoped Context when deleting a task

- A task can be referenced by a project `ContextSection` with `ScopeType.Task`. `DeleteTaskHandler` previously removed the Task without checking this nullable parent reference, leaving project knowledge attached to a non-existent task.
- Deletion now fails with Conflict when an exact `ProjectId + TaskId` ContextSection exists. The caller must explicitly remove or re-scope the context first.
- Task-scoped Context create/update now takes the same project-row mutation lock and transaction as Task deletion. This closes the check/insert race without broadening the Release candidate guard; non-Task Context scopes keep their prior write path.
- The check executes before any pipeline cancellation, history cleanup or task deletion. Regression coverage verifies that the Task and ContextSection both remain persisted after the rejected delete.
- This is independent of project Trash/Restore: Project soft-delete retains the full project graph for recovery, while Task deletion remains an immediate destructive action.


## 2026-12-10 — Make secondary Inbox review items visible and discoverable

### Confirmed usability gap and correction
- Proposal Inbox already loaded reviewable ContextSection drafts and proposed Decision/Constraint records, but placed them under a collapsed panel titled "Legacy review items" without summary counts. Reviewers could miss work that was not a regular Proposal.
- The panel is now named "Other review items", automatically expands when any of its three categories has entries, and the header displays separate counts for Context drafts, proposed Decisions and proposed Constraints.
- The UI displays Context Updated and Decision/Constraint Created timestamps using `LocalTime`. The two list DTOs now include their actual persisted `CreatedAt` values (not the optional default).
- Project Members retain the ability to approve/reject eligible Context drafts. Governance operations on Decision and Constraint records remain Owner/Admin-only; BUnit coverage verifies the boundary.
- Localized the new panel labels in EN/DE/JA/RU/ZH. No database or authorization policy change.


## 2026-12-11 — Enforce composite tenant references for task attachments

### Confirmed schema gap and correction
- `TaskAttachments` stored both `ProjectId` and `TaskId`, but its FK referenced only `Tasks.Id`. `TaskAttachmentContents` stored both `ProjectId` and `TaskAttachmentId`, but its FK referenced only `TaskAttachments.Id`. Service queries checked the project pair; the database did not enforce it for direct persistence callers.
- The model now binds metadata by `(ProjectId, TaskId) → Tasks(ProjectId, Id)` and payload by `(ProjectId, TaskAttachmentId) → TaskAttachments(ProjectId, Id)`. The latter adds an alternate key on attachment metadata and keeps the payload relation one-to-one and cascade-deleting.
- Migration `20261211100000_AddCompositeTaskAttachmentProjectReferences` runs a transaction-local, RLS-unscoped preflight and counts both mismatch classes before DDL. It aborts without applying constraints if any row points across projects or to a missing parent; no data is silently rewritten or removed.
- Added a read-only production preflight script that returns representative offending IDs and full mismatch counts, plus SQLite regression tests proving cross-project metadata and payload inserts are rejected by the database.
- Task deletion cascades remain unchanged. Individual attachment delete/restore, antivirus/quarantine, expiry/retention and deduplication remain separate lifecycle decisions.


## 2026-12-11 — Pipeline waiting-form recipient authorization

### Confirmed mismatch and correction
- `ListWaitingPipelineTasksHandler` previously listed every `WaitingForUser` session to every direct ProjectMember, while `ReplyPipelineFormHandler` allowed a reply only from the direct member who owned the workstation recorded in `PipelineActivityV1`. The waiting UI could therefore expose another member's task/session metadata to a user who could not answer.
- The list now requires a valid activity snapshot, external session id, valid device id and at least one unanswered form; direct project membership; a non-deleted project; exact Task(ProjectId, TaskId) join; and an exact ProjectRuntime binding to a non-revoked workstation owned by the requesting user.
- Waiting sessions are streamed in launch order and capped at 20 eligible DTOs. Only task id/title, session id and launch time are returned. An offline workstation remains the intended responder and must reconnect before the answer command can be enqueued.
- `ChatReplyForm` is now Project-scoped in the workstation command catalog, so enqueue also requires the exact project runtime. The existing reply-handler ownership check remains unchanged.
- Regression coverage includes caller-owned, other-member-owned, revoked, unattached, deleted-project and no-unanswered-form cases. No notification producer/feed, schema or reply-form payload contract was added.


## 2026-12-11 — Pipeline reasoning effort must defer to the model template by default

### Confirmed failure and correction
- `LaunchSessionHandler` synthesized `reasoning_effort: "medium"` whenever the resolved profile did not explicitly select a recognized level. Legacy `medium`/`low-medium` and unset values therefore forced a parameter that some local OpenAI-compatible chat templates reject (for example templates accepting only `low`, `high`, `xhigh`).
- The Pipeline payload now includes `reasoningEffort` only when `BuiltInAgentProfiles.ResolveApiReasoningEffort` resolves an explicit `low`, `high` or `xhigh`. All other values omit the field so the model/chat template supplies its own default.
- `DaemonCommandExecutor` independently validates the received JSON type and allowlists the same three levels before constructing `AgentPromptControls`. Unsupported/legacy values are discarded even if an old workstation command is replayed.
- Agent profile effort is now optional. The profile editor exposes a localized Default option and only explicit supported levels; old profile rows/snapshots containing `medium` or `low-medium` remain valid and are treated as Default. No migration or provider-wide behavior change; ordinary Chat may still pass its own explicit setting.
- Regression tests verify Planner omission, Actor snapshot forwarding/omission, daemon sanitization for Native and MAF, and provider serialization of omitted vs explicit `xhigh`.


## 2026-12-11 — Project metadata detail-read authorization

### Confirmed finding
- `GetProjectHandler` previously loaded the requested Project through EF query filters and did not call `Project/Read`. The custom `Projects` query filter and PostgreSQL RLS policy are organization-scoped (`OrgId`), while a direct ProjectMember receives both their selected `ProjectId` and owning `OrgId` in the tenant context. The API middleware independently validates the selected project, but the Application handler did not enforce the same project boundary itself.
- Added an exact `Project/Read` check in `GetProjectHandler` before reading project metadata. This preserves direct ProjectMember access to their own project and inherited Org Owner/Admin access, while denying a Project Member who requests a sibling project in the same organization.
- Regression tests cover the sibling-project denial under Org tenant scope and the inherited Org Admin read path. The authorization matrix no longer treats request tenant scope as the sole handler-level authorization.
- This is a read-boundary hardening change only; it does not change project discovery, membership grants, billing or SaaS seat accounting.


## 2026-12-11 — Preserve external Repo/Path Context through project purge

### Confirmed lifecycle gap and correction
- Project soft-delete correctly retains Repo/Path Context rows through the 30-day recovery window. The final Worker purge previously set `RepoId = null` for sections in other projects that referenced the purged project. This silently lost Repo scope identity and left Path sections with a path but no repository.
- `ExpiredRecordsCleanupService` now checks for external `ContextSection.RepoId` references after obtaining the exact Project row lock and before deleting any dependent data. When references exist, it logs a warning and defers the purge; it does not rewrite `RepoId`, `ScopeType` or `Path`.
- Once an authorized user explicitly reassigns or deletes those external sections, a later cleanup tick can purge the expired project. The deleted project remains in Trash/expired state until then; other projects and their content remain intact.
- Regression coverage proves Repo and Path references survive a deferred purge and that the project is purged after the references are explicitly removed.
- No schema migration or user-owned workstation/file operation.


## 2026-12-11 — Unified read-only Delivery overview

### Read model and trust boundaries
- Added a project-scoped `GetDeliveryOverviewHandler` requiring `Task/Read`. It returns at most 100 recently changed delivery-relevant tasks and queries ReviewRun, LandingAttempt, RemoteLandingProof and Candidate snapshot data only under the exact ProjectId.
- The task branch is derived from the server-assigned task id. The latest ReviewRun and LandingAttempt are shown separately; external merge evidence is attached only when its ReviewRun/source/device/target tuple matches the exact latest LandingAttempt, or the task is Closed and Done with the exact latest approved landing ReviewRun.
- Candidate v2 links come only from the immutable ReleaseCandidateSnapshot task evidence and the exact Release.CandidateId. A Candidate link is marked current only when its captured task status and ReviewRun/LandingAttempt/RemoteLandingProof identifiers still match current records; otherwise the snapshot is explicitly historical.
- The UI is read-only. It does not enqueue workstation commands, merge, publish, retry or alter Release state. It shows safe typed summaries only; raw Candidate JSON, task descriptions/review notes, command hashes, artifact/transcript references and workstation identifiers are not returned.
- Added a responsive desktop/mobile navigation entry, EN/DE/JA/RU/ZH copy, and regression tests for exact external-proof matching, denial to ordinary Org Members without ProjectMember, and Candidate v2 linkage/currentness.
- Scope remains distinct: Task Detail is the complete per-task workspace; Roadmap is the release planning and Candidate management surface; Delivery is the aggregated project-wide read-only view.


## 2026-12-11 — run_command explicit path boundary and symlink resolution

### Confirmed diagnostic and path-resolution gap
- `CommandExecutionPolicy.ContainsPathOutsideWorktree` previously compared `Path.GetFullPath` results before resolving links. A path containing a worktree symlink followed by `..` could therefore be normalized lexically to an in-worktree path while the operating system would follow the link first and access an external path.
- The validator now resolves existing path components and symlink/junction targets in order, then applies each parent segment. It also rejects literal/encoded dot segments and encoded separators in file URIs before `Uri.LocalPath` normalization; ordinary in-worktree file URIs remain accepted.
- Regression tests cover direct external symlinks, symlink-plus-`..` escapes, literal/encoded file-URI traversal and a safe in-worktree file URI.
- The `run_command` tool description and rejection diagnostic no longer imply that the agent cannot access the real project directory. They state that the worktree is not an OS sandbox and child processes retain the workstation user's file/network permissions.
- This remains a defense-in-depth check for explicit argv path arguments only. It does not sandbox arbitrary code, script-mediated file/network access or TOCTOU changes; a restricted container or low-privilege OS account is required for a stronger boundary.


## 2026-12-12 — Scoped Project Knowledge editor and independent compile target

### UI gap and correction
- The Context page could list and edit sections but created every new section at Project scope. The Compiled Brief action also always used the Project-wide target, even though the Application handlers already supported Repo, Path and Task scope.
- Authoring now offers Project/Repo/Path/Task targets. Repo options are limited to accessible projects in the active Org (direct ProjectMember or inherited Org Owner/Admin); Task options are limited to tasks in the exact current project.
- Existing sections keep their original scope and section type while editing because these fields participate in section identity. Starting a new section or selecting another section prompts before discarding unsaved title/body/scope changes.
- The list shows Reviewed/NeedsReview labels and a count with a link to the existing Inbox for pending drafts. It does not duplicate approval or governance actions.
- Compile target selection is independent of authoring scope. Task-scoped brief compilation remains behind the existing Task/Read check and can include task title/description; Task scope cannot be exported to reusable AGENTS.md. Existing same-Org Repo checks and exact-project Task checks in Application remain authoritative.
- Added BUnit coverage for independent selectors, Task compile vs export, fixed existing scope, unsaved-change confirmation, review-state visibility and Inbox loading. No backend authorization, context precedence, persistence or schema changes.


## 2026-12-12 — Candidate currentness follows mutable landing evidence

- Delivery Overview previously considered a Candidate's local landing evidence current when only the `LandingAttemptId` matched. A landing attempt retains its id while its state advances (for example Previewed → Landed → Reverted), so the overview could incorrectly keep showing a Candidate as matching current evidence after the captured landing facts changed.
- Currentness now compares the full projected local landing evidence: status, source SHA, target branch, candidate tree SHA, merge commit SHA, post-merge check result and update timestamp, in addition to the attempt id.
- Candidate currentness also requires a supported schema-v2 task evidence projection. Unsupported schema versions cannot be labelled current merely because partial identifiers happen to match.
- Regression coverage verifies a Candidate is initially current, then becomes historical after the same LandingAttempt id transitions from Previewed to Landed. No candidate snapshot, release state or delivery record is mutated by the overview.


## 2026-12-12 — Reconcile Task Attachment lifecycle documentation with current implementation

### Verified current contract
- Upload uses PostgreSQL metadata/content rows, validates actual bytes and format, and enforces project/task count and byte quotas.
- `DatabaseAttachmentService` acquires the exact Project row lock shared with membership-removal and role-change handlers, then rechecks Task/Update inside the transaction before quota checks and insert. A transaction-scoped project advisory lock serializes quota calculation across app replicas.
- The composite foreign keys (ProjectId, TaskId) and (ProjectId, TaskAttachmentId) are shipped in migration `20261211100000_AddCompositeTaskAttachmentProjectReferences`; production deployment still requires a zero-mismatch read-only preflight.
- Independent attachment delete/restore, attachment retention/expiry/purge, antivirus/quarantine and deduplication remain unimplemented. Task deletion cascades attachment metadata and payload; individual attachment deletion is not available.
- Metadata retains creator type/id, but the public DTO and panel expose only creator category. Upload does not currently emit an AuditEvent; raw creator identity is not disclosed to ordinary Task readers.
- Reconciled the current task-attachments documentation and closed the stale PR #382 branch, which predated the composite-FK migration and the current transactional upload guard. No source code or runtime behavior changed.

## 2026-12-12 — Clarify Project MCP approval versus OS isolation

- A local Project MCP fingerprint approval and the workstation master switch establish explicit project/device trust and detect selected configuration/code changes; they do not sandbox the approved stdio server process.
- An approved stdio MCP server runs as the workstation user. Its initial working directory, Actor tool-name grants and fingerprint approval do not restrict filesystem access, network access or child-process creation under that OS identity. A streamable-HTTP server executes remotely under its service's own privileges and receives configured credentials.
- `run_command` worktrees and path-argument validation likewise protect the checkout/path argument boundary, not the OS user's entire filesystem/network permissions. Stronger isolation requires a dedicated low-privilege OS identity or a container with explicit mounts/network rules.
- Updated SECURITY.md and the feature index to state this boundary explicitly. No runtime or approval behavior changed.


## 2026-12-12 — Safe author and local-time metadata in Task Discussion

### Confirmed usability gap and correction
- Task Discussion comments displayed only their body and a date-only timestamp. With several Project Members collaborating on a task, readers could not distinguish their own comments from another participant's contribution or tell when during the day a comment was posted.
- The panel now labels a comment authored by the authenticated caller as `You`; comments by any other author are labeled `Participant`. It does not expose the author's login, email or raw UserId.
- Comment timestamps now use the user's local date/time format (`g`) through the existing `LocalTime` component. The comment body and task authorization model are unchanged.
- Added BUnit regression coverage for both labels, local-time format, and the absence of participant email/login in rendered markup. Localized EN/DE/JA/RU/ZH.
- This improves the Discussion surface only. Review Notes, Agent Results & Findings, Agent Requests and Proposal rationale remain separate.


## 2026-12-12 — Align desktop, mobile and command navigation with product areas

### Confirmed information-architecture mismatch and correction
- The desktop drawer and Ctrl+K Command Palette used legacy Operate/Intelligence/Planning/Govern labels while the mobile More menu had no matching group headings. Search also needed to remain a global utility rather than a sixth product area.
- Customer navigation now uses five shared groups: Workspace, Project Knowledge, Delivery, AI & Runtime, Administration. The newer Delivery overview route is grouped with Roadmap and Reports; Proposal Inbox is grouped with Project Knowledge.
- The mobile bottom bar still pins Overview, Tasks, Inbox and Chat. More contains the remaining routes under the same headings and does not duplicate those four pinned destinations. Search remains separately accessible.
- Added BUnit assertions for desktop group order, mobile More group order and reachability, and Command Palette grouping. Localized group labels in EN/DE/JA/RU/ZH.
- Routes, deep links, permissions, organization/billing visibility and Pipeline conditional visibility are unchanged. Browser screenshot verification remains a separate acceptance step.


## 2026-12-12 — Report Candidate snapshot truncation in Delivery Overview

### Confirmed completeness gap and correction
- Delivery Overview already capped delivery-relevant tasks at 100 and showed a warning when task rows were truncated. Its independent Candidate snapshot query also capped the result at 100, but that limit had no corresponding signal; a project with more than 100 Candidate snapshots could appear to have a complete Candidate history.
- The read model now takes `CandidateSnapshotLimit + 1`, projects at most 100 snapshots and exposes a separate `CandidateSnapshotsTruncated` flag. The UI shows an independent informational warning and localizes it in EN/DE/JA/RU/ZH.
- Added regression coverage with 101 immutable Candidate snapshots, verifying that Candidate truncation is true while task truncation remains false.
- No Candidate snapshot is modified or deleted; the read-only limit and project-scoped authorization remain unchanged.


## 2026-12-12 — Enforce Chat session owner isolation for reads and mutations

### Confirmed privacy boundary and correction
- Human Chat requests already carried the authenticated `UserId`, and prompt submission checked the session device owner. However, the session list, single-session read, transcript read, Abort, Switch Agent, Reply Form, Rename and Archive handlers previously located a row by `SessionId` alone.
- A project member could therefore enumerate and read another member's workstation-backed conversation, and could attempt to mutate that session despite not owning the workstation's private provider connection.
- Added a shared Application predicate that joins `ChatSession.DeviceId` to `DaemonDevice.UserId`. Human session listing, reading and mutations now return only sessions whose workstation owner is the caller; foreign sessions return the same not-found result. Device callbacks remain bound to the exact `DeviceId`.
- Regression coverage creates two members and two private workstation sessions in one project. It verifies list/get/transcript isolation and denies rename, abort, switch, form reply and archive without changing the foreign session or queuing workstation commands.
- No schema migration. Project membership and explicit ProjectRuntime sharing do not transfer private Chat history or provider credentials.


## 2026-12-12 — Keep Chat device callbacks inside the resolved project scope

### Confirmed scope mismatch and correction
- `AppendChatPartHandler` already rejected a callback when a request's resolved `FilterProjectId` differed from the session's ProjectId. `MarkChatIdleHandler` and `ReportChatUsageHandler` checked the exact `DeviceId` but omitted the same project-scope comparison.
- A workstation attached to two projects could therefore send an Idle or Usage callback for its session in Project A while the request was scoped to Project B. Device ownership did not make that cross-project request valid.
- Idle and Usage now return the same not-found result when a resolved project scope does not match the session ProjectId. Unscoped device callback requests continue to use the exact session/device binding.
- Added regression coverage with one workstation attached to two projects; Append, Idle and Usage callbacks issued in the sibling-project scope all fail without changing session status, usage totals or transcript parts.
- No schema or route changes.


## 2026-12-12 — Reduce ChatDock to quick access

### Confirmed IA overlap and correction
- `ChatDock` shared the `ChatPane` presentation but still duplicated a large portion of `/chat`: session switching, model/Plan/Act controls and the full transcript/composer surface.
- The Dock selects the most recently active session every time it opens (including after being closed while a newer session is created) and provides only a bounded latest-assistant preview, phase/context-usage status and a short prompt using the account default model. Session history/switching, model configuration, Plan/Act, transcript/tool/form review, retry and abort stay in the full `/chat` workspace.
- Unanswered Chat questions disable the quick composer and direct the user to `/chat`; the Dock does not answer forms or mutate their state.
- `Open full chat` preserves the exact session and current task route context. The full page continues to revalidate the task under the authenticated actor and exact project before forwarding it on later prompts.
- Added BUnit regression coverage for quick-mode preview and boundaries, pending-question behavior, polling recovery, latest-session selection on repeated open, and session/task handoff. The existing hidden-Dock polling guard remains in place.
- Remaining: extract the duplicated host polling/session orchestration into a common controller where the ownership/lifecycle boundaries permit it, and perform browser-level mobile/visual-viewport/keyboard verification. No schema or API changes.


## 2026-12-12 — Reconcile authorization matrix with current lifecycle and tenancy controls

- The current-behavior matrix still described Project deletion as physical/no-retention, Project invite seats as unreserved, direct ProjectMember addition as bypassing seat capacity, and the project metadata/proxy-status scope checks as unresolved. Those entries predated merged PRs #396, #399 and the runtime-consent hardening work.
- Reconciled the project resource summary and exact Project DELETE/member/invite route entries with the current handlers: Org Owner/System Admin-only 30-day Trash lifecycle; shared Org/Project seat reservations and direct-add capacity checks; membership revocation detaches exact runtime bindings and cancels pending project commands only when no effective access remains.
- Closed the stale Project metadata read note against `GetProjectHandler`'s exact `Project/Read` check. Updated proxy status to reflect exact tenant-selected project scope and online `ProjectRuntime` consent.
- Kept the distinct Personal workspace lifecycle, self-service onboarding, payer/payment method and payment-provider work explicitly open. The shared Team seat evaluator is implemented; billing/business policy is not implied by that change.
- Documentation-only change; no authorization, persistence or runtime behavior changed.


## 2026-12-13 — Recheck Control Plane Audit authority for every in-circuit read

### Confirmed stale-actor gap and correction
- The Audit page cached an `AdminActor` during initial component loading and reused it for filter, clear and pagination reads. Unlike the other Control Plane views, those subsequent actions did not resolve a new permission set from the persisted operator role.
- A role revocation by another SystemAdministrator could therefore leave an already-open Blazor circuit using the previously issued AuditRead permissions until circuit/session revalidation. The HTTP CSV export endpoint had its own gate; the in-circuit list read did not.
- Every Audit page/list read now checks the current Control Plane host/session, reloads `AuditRead` from `IAdminGate`, and refreshes the separate `AuditExport` permission. Revoked access clears the cached actor, page data and export affordance. CSV navigation also performs a fresh gate check before leaving the page.
- Added a BUnit regression that opens Audit as SystemAdministrator, removes the persisted role while the circuit remains active, and verifies that the next filter action is denied without a second `IAuditReader` call or stale table output.
- No database schema or API route changes.



## 2026-12-13 — Serialize Chat prompt authorization with membership revocation

### Confirmed authorization race and correction
- `SendChatPromptHandler` checked the caller's `ProjectMember` row before acquiring the project mutation lock. `RemoveProjectMemberHandler` removes membership under that same project-row lock.
- Under a READ COMMITTED transaction, a membership removal could acquire and release the lock after the prompt's initial membership query but before the prompt acquired the lock. The prompt would then proceed using the stale pre-lock result.
- Moved the direct `ProjectMember` check after the prompt handler acquires the shared project lock. Membership revocation now serializes cleanly: either the prompt commits first or the removal commits first and the prompt observes the missing membership.
- Added regression coverage for a removed member whose own device/runtime remains attached; no user part, ChatPrompt command or Streaming transition is created.
- No schema or API changes.

## 2026-12-13 — Hold the project lifecycle lock for all Chat device callbacks

- The Chat device append path already held the active-project lock until commit, but the Idle and Usage callback handlers only validated the session/device/project tuple and then saved without the project lifecycle lock.
- A late Idle/Usage callback could therefore mutate a session after the project entered Trash, or race with DeleteProject between validation and save.
- Both handlers now use the database execution strategy and an explicit transaction, acquire the same active-project lock as AppendPart, commit the state change, and signal SSE only after commit. Deleted projects fail closed with the same not-found result.
- Added a regression test that places a session in a soft-deleted project and verifies Append, Idle and Usage all reject the callback without changing status, usage totals or transcript rows.
- No schema, API or route changes.

## 2026-12-13 — Apply December .NET 10 security servicing

- The December 8, 2026 .NET advisory `GHSA-jhxf-6qff-p2jg` / `CVE-2026-128145` identifies `Microsoft.Bcl.Cryptography` versions 10.0.0–10.0.15 as affected by a remotely triggerable denial-of-service condition in crafted JSON/CBOR validation. The patched standalone package is 10.0.16.
- Updated the coordinated ASP.NET Core, EF Core, SQLite, Microsoft.Extensions and System.Security.Cryptography package pins to 10.0.16, and the local `dotnet-ef` tool to 10.0.16. Explicit Central Package Management transitive pins now hold `Microsoft.Bcl.Cryptography`, `System.Formats.Cbor` and `System.Text.Json` at 10.0.16. Npgsql EF Core remains on its compatible 10.0.4 provider line.
- Updated `global.json`, CI and release workflows to SDK 10.0.405, which carries the .NET 10.0.16 runtime and the SDK dependency-resolution fixes for the December security servicing.
- Updated the EF model snapshot's ProductVersion only; no entity/model/schema changes are intended. The existing CI `has-pending-model-changes` guard must remain green.
- Container images remain on the floating .NET 10 Ubuntu Noble tags and must be rebuilt from the patched base before deployment. This PR does not deploy or claim production remediation until the image is rebuilt and rolled out.
- Advisory: https://github.com/advisories/GHSA-jhxf-6qff-p2jg


## 2026-12-13 — Reconcile authorization target matrix with delivered lifecycle and privacy controls

- Replaced stale implementation-gap notes with current evidence for the 30-day Project Trash/restore/purge lifecycle (PR #399), project-only invite consent and shared workspace seat accounting (PR #396), last-effective-access runtime revocation and owner self-detach (PR #330), and explicit first-run workstation selection (PR #321).
- Clarified that current TaskStep updates/deletes remain Project/Administer-only because TaskStep has no creator identity; human reviewer assignment is not persisted and human approval remains Owner/Admin-only.
- Clarified the Chat privacy boundary: human Chat history remains private to the workstation owner, project membership/runtime sharing does not grant transcript access, and participant-sharing is not implemented.
- No application behavior, permission, API, schema or route changed. This is a documentation reconciliation only.


## 2026-12-13 — Close the break-glass bootstrap/recovery route review

### Current behavior verified across handler, endpoint and host boundaries
- `POST /v1/auth/bootstrap` is an anonymous endpoint by route metadata, but not a customer/public API. Web `ControlHostMiddleware` is applied before static-file handling and routing; it allows bootstrap only on the configured Control Plane host and returns 404 on the customer host. The standalone API has an independent `PublicApiOperatorRouteMiddleware` that always returns 404 for bootstrap and recovery.
- Bootstrap requires the dedicated `BOOTSTRAP_ADMIN_TOKEN`, compares it using `CryptographicOperations.FixedTimeEquals`, and fails closed when absent. A process gate plus PostgreSQL transaction-scoped advisory lock serialize the one-time global transition across Web replicas. The administrator row and completion audit event are committed together; competing calls return Conflict and are audited.
- `POST /v1/auth/recover-admin` uses the independent `ADMIN_RECOVERY_TOKEN`; it does not fall back to the bootstrap secret. It selects only an active System Administrator, replaces the password, clears enabled or pending TOTP/recovery state, increments `SessionVersion`, invalidates the session-version cache and records success/denial/failure events without storing the supplied secret.
- Both routes use the shared fixed-window `auth` rate-limit policy. Anonymous callers are partitioned by trusted client IP; customer host and standalone API access are separately hidden by host middleware.
- Existing API/handler tests already covered bootstrap one-time concurrency/audit, recovery secret separation, missing/invalid secrets and recovery effects. Added direct HTTP rate-limit tests for both break-glass endpoints and positive Control Plane host allowlist tests; existing tests continue to assert customer-host and standalone-API 404 behavior.
- No production behavior or schema changes. The two stale `REVIEW REQUIRED` entries in the current-behavior matrix are replaced with the verified enforcement contract.

## 2026-12-13 — Reconcile Project Knowledge grouping and Delivery overview progress

### Project Knowledge
- Verified the shared Project Knowledge navigation group in the desktop drawer, mobile More menu and Ctrl+K Command Palette; `ShellChromeTests` covers the three surfaces.
- Kept the primary routes distinct: `/context` manages Context sections, revision/restore and Constraints; `/decisions` manages Decision lifecycle and history; `/inbox` aggregates revision-bound Proposals and other reviewable legacy items.
- Confirmed separate domain lifecycle and permission contracts. Project Members may submit knowledge proposals and review eligible Context drafts; Decision/Constraint governance actions remain Owner/Admin-only. Application handler tests cover the relevant allowed and denied paths.
- Checked the public integration consumers before considering route removal: Context and Decision HTTP endpoints remain distinct, while MCP exposes Context, Decision, Constraint and revision-bound Proposal tools through separate tool catalogs. These are not redundant CRUD links; the Inbox is a review aggregation surface. No route, endpoint or MCP tool was removed.
- Phase 3 diff/revision/conflict/restore/audit acceptance is closed by merged PR #512's Proposal Inbox diff regression, ProposalHandler stale-revision/atomic-audit tests and ContentVersionRestore regression coverage. The separate duplicate-entry-point review is closed: no safe redundant route or MCP/API consumer was found.

### Delivery
- Verified the existing `GetDeliveryOverviewHandler` and `/delivery` page as the read model and read-only overview. It requires `Task/Read`, scopes evidence to the exact project, links ReviewRun/LandingAttempt/RemoteLandingProof and immutable Candidate snapshots, and exposes no execution actions.
- Handler tests cover proof identity, authorization, Candidate snapshot linkage and separate truncation signaling for task and Candidate results.
- Marked the read-model, read-only overview and navigation items complete. PR #514 plus existing Application/CLI tests cover pinned review base, server authorization and rollback invariants. Full Hotfix/forward-port E2E remains open.

### Current review gap found
- Proposal Inbox revision-bound cards rendered `CreatedAt` through `DateTime.ToString("u")`, bypassing the selected browser timezone used by the shared `LocalTime` component elsewhere on the page. Merged PR #507 changes that display to `LocalTime`; exact-head Linux/Windows/macOS CI passed.

## 2026-12-13 — Delivery navigation connected

- Added bidirectional navigation between `/delivery`, `/roadmap` and Project Settings > Delivery. The settings route supports the `/project/settings?tab=delivery` deep link.
- The settings tab groups Git policy, Version policy and Git sync settings; no executor or authorization behavior was added.
- BUnit tests cover the links on Delivery and Roadmap plus direct selection of the Delivery settings tab.
- Marked Delivery navigation complete. Pinned review base, server authorization and GitLand rollback semantics were verified in PR #514 and its existing handler/CLI tests; only full Hotfix/forward-port E2E remains open.

## 2026-12-13 — Project Knowledge entry-point consumer review

- Reviewed the user-facing routes and all matching API/MCP consumers before considering route removal.
- `/context` owns Context sections and Constraints, `/decisions` owns Decision lifecycle/history, and `/inbox` is an aggregated review surface for revision-bound Proposals plus legacy review items. These routes expose different domain operations and permission boundaries.
- Context and Decisions retain distinct HTTP endpoint groups. MCP retains distinct Context, Decision, Constraint and revision-bound Proposal tools. No redundant operation was identified that could safely be removed without breaking a supported flow.
- Marked the conditional duplicate-entry-point item complete as a verified no-removal decision. No route, endpoint, MCP tool, data or authorization behavior changed.
- Corrected the stale audit note: PR #507 is merged and the Proposal Inbox timestamp now uses the browser-selected timezone.
- The diff/revision/conflict/restore/audit acceptance item is closed by merged PR #512's base-revision UI regression and the existing Application/restore test matrix.

## 2026-12-13 — Reconcile endpoint-classification documentation with current route policy

### Confirmed documentation drift and correction
- The static H1.3 route tables were an older snapshot. They described `SessionDrive` as unused, classified Pipeline drive as `TaskWrite`, and listed Model registry/proxy routes as API-token-accessible, despite current source using `SessionDrive` for Pipeline drive and Human-only filters for every `/v1/models` route.
- Replaced the stale copied route tables with the current actor-filter and capability contract. The document now points to the H1.1 current-behavior matrix for exact route and handler scope, and to the generated `EndpointAuthorizationInventory` for live route metadata.
- Pinned additional representative route policies in `EndpointAuthorizationInventoryTests`: TaskWrite landing request vs Human-only landing execute, SessionDrive Constraint proposal, TaskWrite finish_work, Human-only Chat SSE and Human-only Model registry.
- Updated README, AGENTS and SECURITY references; README now identifies .NET 10 LTS. Closed the stale C6 proposal in the original session-token plan: Model API remains Human-only, while SessionDrive is active on Pipeline and Actor-scoped Knowledge routes.
- No production route, Application permission, token capability or schema behavior changed. The broader route-by-route/handler-level audit remains open; this entry closes only the conflicting documentation snapshot.
- Reviewed the remaining H2 creator-identity note. API tokens remain `ActorType.ApiToken` even when `CreatedByUserId` is exposed as metadata in `ActorContext.UserId`; audit and content history identify the token by `TokenId`. `finish_work` adds comments only for Human actors. Added API regression assertions for null human audit author, token attribution in immutable ContentVersion and no human task comment, plus an ActorContextFactory assertion that a creator-bound token is still not Human.

## 2026-12-13 — Enforce Human identity for direct Project creation

### Confirmed Application-boundary gap and correction
- The HTTP `POST /v1/projects` route was already Human-only. However, `CreateProjectHandler` also supports a legacy fallback when no `AuthorizationService` is supplied; that fallback checked only `ActorContext.UserId` against OrgMember Owner/Admin rows.
- API-token actors may carry `CreatedByUserId` in `UserId` as creator metadata while remaining `ActorType.ApiToken`. A direct Application invocation using the fallback could therefore mistake the token owner for the acting Human and create a Project/ProjectMember.
- `CreateProjectHandler` now requires `ActorType.Human` before any database/tenant operation, and its fallback authorization predicate repeats the Human check.
- Added regression coverage for a creator-bound `Admin` token whose creator is an Org Owner and `AuthorizationService = null`. It must return Forbidden without inserting a Project or ProjectMember.
- No route or schema changes.

## 2026-12-13 — Chat polling and GitLand contract verification

- Merged PR #505's shared `ChatSessionPollController` for `/chat` and ChatDock event waits, safety-net polling, owner-scoped reads, stale-session handling and transient retry. Host-specific visibility, UI callbacks and error state remain local to each host.
- Merged PR #514 adds a completion regression proving that the workstation payload must retain the exact reviewed base branch when autonomy level 1 lands to `beacon/integration`.
- Existing tests additionally cover the full pinned review tuple, landing actor authorization, exact merge-commit rollback, idempotent retry and refusal to revert after the target branch advanced (`GitLandExecutorTests.GitLand_RevertRejectsTargetAdvancedAfterLanding`).
- Marked Phase 2 shared polling and Phase 4 pinned review-base/authorization/rollback checks complete. Mobile visualViewport/software-keyboard verification and the end-to-end Hotfix-to-forward-port workflow remain open.

## 2026-12-13 — Project Knowledge diff, revision, conflict, restore and audit acceptance

- Merged PR #512 adds a Proposal Inbox BUnit regression that expands Proposal details, loads the exact base revision and verifies removed/added diff lines and both base/proposed values.
- `ProposalHandlerTests.StaleBaseRevision_MarksProposalConflictedWithoutChangingTarget` verifies that a stale acceptance marks the Proposal Conflicted and leaves the target description/revision untouched.
- `ProposalHandlerTests.CreateThenAccept_AppendsRevisionAndAuditsInSameUnitOfWork` verifies a successful acceptance appends a ContentVersion and both created/accepted audit events in the same unit of work. `Accept_WhenContentVersionInsertFails_RollsBackTargetProposalAndAudit` verifies transactional rollback when history insertion fails.
- `ContentVersionRestoreTests` covers revision-checked restores and audit behavior for Project Description, task description, Context, Decision, Constraint and Milestone snapshots, including delete tombstone recreation and stale/unauthorized restore rejection.
- Marked the Phase 3 diff/revision/conflict/restore/audit item complete. The original domain permissions and separate API/MCP entry points remain unchanged.

## 2026-12-13 — Deterministic search, authorization and status guardrail

- Verified `ProjectSearchHandler` uses bounded EF substring queries; the access boundary is delegated to `AuthorizationService`. The search execution path has no LLM, embedding, model provider or filesystem call.
- Verified `AuthorizationService` derives decisions from actor identity, project/org scope, capability, membership and organization lifecycle. Operation status is read from persisted domain/application state, not generated model output.
- Marked the non-LLM guardrail complete. The Notifications/Readiness contract remains in design-only state until recipients, event kinds, retention/erasure and opt-in credential/device consent are approved. No feed table, notification bell or automatic provider/MCP probe was introduced.

## 2026-12-13 — Customer and Control Plane page-route inventory

- Added `docs/customer-control-page-route-matrix-2026-12-13.md`, covering 39 Razor page files and 40 route templates: 9 anonymous entry points, 22 authenticated customer routes and 9 operator Control Plane routes.
- Recorded each page route, layout, `[Authorize]` / `[AllowAnonymous]` metadata, ControlHostMiddleware and ControlPlaneHostGuard boundaries, resource/operator permission gates and the persisted operator role permission sets.
- Confirmed the important distinction: customer `[Authorize]` is authentication only; resource access and writes remain in Application handlers. Control Plane pages require the database-backed `IAdminGate`; individual action writes add their own permission and TOTP elevation.
- Linked the UI route map from the API authorization matrix without conflating the generated `/v1` endpoint inventory with Blazor page routes.
- Kept Phase 0 route-by-route acceptance open pending direct Application handler entry-point review and browser role/route verification. No application behavior changed in this documentation PR.

## 2026-12-13 — Hotfix to forward-port integration acceptance

- Merged PR #527 adds one Application integration scenario that creates a Hotfix through the real `CreateHotfixTaskHandler`, applies verified `GitLandCompletion` evidence, and asserts exactly one ordinary high-priority forward-port task with the source Release, deployed production SHA, landing merge commit and pinned workstation.
- Replaying the same completion is asserted idempotent; unverified landing still does not create forward-port work in the existing completion tests.
- Existing `ProjectBeacon.Cli.Tests/GitLandExecutorTests.cs` exercises Preview/Execute/Revert against a real temporary Git repository, including duplicate retry reconciliation, conflicts that do not mutate the target, target advancement between Preview and Execute, and target advancement after landing that blocks Revert.
- Marked the Phase 4 Hotfix/forward-port scenario complete as an Application/CLI integration contract. This is not a live enrolled-workstation or browser smoke test; operational deployment acceptance remains separate.

## 2026-12-13 — Role-aware navigation and deep-link preservation

- Verified customer shell role visibility: project-only Members do not see Organization entry points; Organization members see Organization; Billing navigation is shown only when the organization billing permission is available. `ShellChromeTests` also asserts the existing desktop/mobile primary navigation destinations.
- Verified Control Plane navigation against persisted operator roles through `ControlLayoutNavigationTests`: Support, Billing, Auditor and System Administrator receive only their allowed destinations; customer sessions receive no operator links. This test and implementation were merged in PR #530.
- No existing route was renamed or removed; the Control Plane layout only hides destinations the current operator cannot use. Marked the preservation checklist item complete.
- Direct URL authorization, actual browser navigation/redirect behavior and full per-role page acceptance remain open under Phase 0 and Phase 7. This documentation entry does not claim that browser acceptance has been run.

## 2026-12-13 — Strengthen mobile Chat keyboard/viewport acceptance

- Reviewed the existing Playwright `mobile chat composer follows visual viewport resize` scenario: it already models visualViewport height changes and checks composer/transcript geometry, but its short seed transcript did not prove independent message scrolling.
- Extended the scenario with an 80-paragraph transcript fixture, an explicit scroll-to-bottom assertion on `.beacon-chat-log`, and checks that document `window.scrollY` stays fixed when scrolling messages, focusing the composer and opening/closing the emulated keyboard.
- Added a CI syntax check for the Playwright spec. The normal CI does not start the Web host or execute this browser suite; the exact Playwright run and a real mobile-device/native-keyboard run remain outstanding. The audit checkbox stays open until browser evidence is available.

### Browser validation update
- First real CI Chromium run: 3/5 Chat tests passed and exposed two issues. The virtual keyboard changed the CSS variable but the more-specific fixed `100dvh` rule kept `.mud-main-content` at the layout viewport height; the FAB's mobile bottom offset was applied to the static child instead of its fixed anchor.
- Fixed both selectors in `app-chat-responsive.css`. The next CI browser run passed the visualViewport test and could open the Dock; four of five tests passed.
- The remaining assertion was stale: the Dock is intentionally positioned 5 px above the persistent mobile navigation, not at the physical viewport edge. Updated the assertion to validate this documented geometry. The refreshed run is the final acceptance evidence; native device keyboard testing remains separate.

- Follow-up browser run: the Dock is now measured 5 px above the persistent mobile nav as its CSS intends; the only remaining failure was a test selector looking for `input` although `ChatPane` renders a `textarea`. Updated the selector to target the actual composer element; final browser rerun pending.

## 2026-12-13 — Chat browser acceptance and Control Plane route matrix reconciliation

### Mobile Chat
- Merged PR #535 adds a dedicated Linux CI job that starts the actual Web host against a disposable PostgreSQL service, installs Chromium and runs `npx playwright test -c chat/chat.config.js`.
- The merged-head CI run completed all 5/5 Chat browser tests successfully. The strengthened mobile scenario uses an 80-paragraph transcript and verifies independent transcript scrolling, stable document scroll while focusing the composer, simulated `visualViewport` keyboard open/close and restored composer geometry.
- The Dock mobile test now checks the intended geometry: it ends 5 px above the persistent mobile navigation and the QuickAccess composer is a textarea. The CI job passed all five scenarios.
- This is browser automation on desktop Chromium with a mobile viewport and simulated visualViewport resizing. A physical phone/native on-screen keyboard run remains outstanding; Phase 2 and Phase 7 are not marked fully complete.

### Control Plane route matrix
- Updated the route matrix to reflect merged PR #530: ControlLayout uses persisted operator permissions for link visibility, consistent with the page-level `IAdminGate` boundary. PR #536 records navigation preservation as complete.
- Direct URL authorization remains a server/page permission concern; the route matrix does not claim that navigation hiding is authorization. PR #538 adds additional direct-page BUnit coverage for non-admin operator roles and is undergoing CI.

## 2026-12-13 — Phase 1 Agents/Workstations component-boundary review

- Reviewed the current `Agents.razor` composition: `AgentModelTable`, `AgentProfiles`, `TaskKindEditor`, `ProjectMcpServers` and `HostLoadView` are already separate feature components.
- The remaining Agents panels share user/contextual scope, model role bindings, template editing and runtime diagnostics state owned by the page. No independent state boundary or second consumer justifies further extraction at present.
- Reviewed `Workstations.razor`: its Workstation, Probe, Daemon Updates and Commands panels are compact. The page-level operations share selected-device lifecycle, probe state, command polling and update progress; extracting each panel would add parameter/callback plumbing without making state ownership clearer.
- Marked the two conditional extraction items evaluated: no further component split is required until behavior changes or a genuine second consumer appears.
- Pure UI decomposition/navigation work did not alter Application authorization contracts or persistence. Existing handlers remain the authorization boundary; that guardrail is preserved.

## 2026-12-13 — Recent audit PRs merged

- PR #523 fixed the GitLand command sanitizer to accept only validated server-pinned `reviewBaseBranch` and Preview-only `allowIntegrationFallback` metadata. The exact ProjectId→OrgId tenant metadata lookup is recorded in `docs/ignore-query-filters.allowlist`; the new Hotfix→GitLand integration scenario and all Linux/Windows/macOS CI lanes passed.
- PR #538 added direct-page BUnit coverage for persisted Support, Billing and Auditor role denial at `/admin/operators`, SystemAdministrator success, Support denial at Billing Plans, Auditor read-only Billing Plans access and Auditor denial at Email settings. Linux/Windows/macOS CI passed.
- PR #539 reconciled the route matrix and audit journal: PR #530 permission-aware Control Plane navigation is recorded as merged, and PR #535's dedicated Chromium Chat browser CI passed 5/5 scenarios. A native physical-device keyboard test remains outstanding.


## 2026-12-14 — Enforce Project Knowledge authorization against lifecycle

- Route/handler review found that `ProposalProjectAuthorization` used direct membership queries through `IgnoreQueryFilters()` and did not verify the active owning Organization or Project lifecycle. Global EF filters protect reads, but cannot reject a new write by themselves. This affected Human proposal/Context/Decision paths and the project-bound Actor `ContextRead` proposal path.
- Replaced Human membership checks with canonical `AuthorizationService` `Project/Read`, preserving direct ProjectMember and inherited Org Owner/Admin access while enforcing active Organization and non-deleted Project state. Actor submissions retain the exact project-bound `ContextRead` requirement and now also call canonical `Context/Read` authorization before content write.
- `CreateProposalHandler` now uses the shared submit predicate for both Human and ApiToken actors instead of separate membership/capability checks. The only remaining `IgnoreQueryFilters()` in `ProposalCommands.cs` is the exact ApplyProposalPatch command recheck used for idempotent approval retry; the allowlist count is reduced from 4 to 1.
- Added regression coverage for Human Proposal create/list and a live project-bound Actor against a Suspended Organization: new submission, own-proposal listing, content revision history and withdrawal all fail Forbidden. The pre-existing Actor Proposal remains Pending and no second Proposal is inserted. Exact-head CI pending; no local .NET test run is claimed.
- Follow-up hardening: the shared predicate is also used by Actor `knowledge_proposals`/withdraw and API-token content-history reads; task-scoped history uses `Task/Read`, other content history uses `Context/Read`, both through `AuthorizationService`. Context draft and both Decision creation paths have explicit Suspended-Org regressions. Human Accept/Reject/Withdraw now authorize before proposal lookup, with tests asserting the same Forbidden result for existing and missing IDs, preventing proposal-existence probing. Exact-head CI is rerunning after these additions; no local .NET test run is claimed.
- Decision Accept/Deprecate/Supersede now take the URL-bound `projectId`, authorize Project Administer before entity lookup, and require the Decision and replacement to belong to that same project. Proposal policy mutation now authorizes before reading the Project policy row; a member receives Forbidden for both an existing and a random project id.
- Constraint Activate/Reject now use the same route-bound pattern as Decision governance: authorize Project Administer before lookup and query the exact `(projectId, constraintId)` pair. Cross-project Constraint IDs return NotFound, unauthorized route projects return Forbidden, and no lifecycle state changes occur.
- Added `ContentVersionRestoreTests.ListContentVersions_RejectsHumanAndBoundReadTokensWhenOrganizationIsSuspended`: a suspended organization blocks Human project history, a manual project-bound `ContextRead` token and a project-bound `TaskRead` token from reading their respective histories.


## 2026-12-14 — Milestone history restore authorization

- Route/handler review against the approved authorization target matrix found that `RestoreContentVersionHandler` allowed any Project Member to restore a Milestone snapshot, even though all Milestone mutations require Project/Administer (project/organization Owner/Admin).
- Added the same canonical `Project/Administer` check already used for Decision/Constraint history restores before any Milestone restoration, preserving revision and release-mutation guards.
- Added an Application regression proving a Project Member receives Forbidden and the current Milestone name, description and revision remain unchanged. Updated the endpoint authorization matrix to distinguish ContextSection restore from governance/Milestone restores.
- Exact-head CI pending; no local .NET test run is claimed.


### Milestone route-matrix reconciliation
- Cross-checked `MilestoneAuthorizationTests` and `MilestoneMutationCoordinator`: Project Members can read milestones but receive Forbidden for create/update/delete/close/reopen. The canonical Milestone action policy maps those mutations to Project/Administer; inherited organization Owner/Admin is supported.
- Corrected the stale route matrix section that had described all milestone mutations as project-member actions and incorrectly claimed there was no role gate. The target matrix was already correct.

- Closed a target-level history exposure found during the lifecycle review: the generic ContentVersion handler previously treated every non-Task target as ContextRead, which could reveal tombstone/NeedsReview ContextSection snapshots and Milestone history despite their read policy. Token reads now map Decision/Constraint to their own resource permission, require a currently existing Reviewed ContextSection, require live Decision/Constraint/Task targets, bind ProjectDescription history to the project id, and rely on the Milestone policy (Human-only). Human member history behavior is unchanged. Added coverage for reviewed-vs-draft-vs-deleted ContextSection, Decision/Constraint availability and Milestone denial.


## 2026-12-14 — Proposal Inbox governance affordance parity

- UI review found that the Proposal Inbox displayed Accept/Reject actions to ordinary Project Members for Decision, Constraint, Milestone and ContextSection Delete proposals, even though the Application handlers require Project/Administer for those governance transitions.
- Added a public deterministic ProposalReviewPolicy in the Application layer and made backend authorization and Inbox affordance visibility use the same target/operation predicate. Members can still review ordinary content proposals; governance proposals remain visible with an Owner/Admin-only hint and no action controls. Owners/Admins retain all review actions.
- Added BUnit coverage with one ordinary proposal and four governance proposal shapes, asserting the Member sees exactly one action group and four read-only hints while the Owner sees five action groups and no hints.
- Updated the authorization matrix to distinguish Decision/Constraint/Milestone and ContextSection Delete review from ordinary project-member review. Exact-head CI pending; no local .NET test run is claimed.


- Batch-review hardening: the Inbox selection handler rejects non-reviewable governance proposals, and the batch accept loop rechecks the shared review policy before invoking Application handlers. BUnit now asserts disabled governance checkboxes for a Member and enabled review selection for an Owner.

## 2026-12-14 — Proposal Inbox pagination

- Route/Application review found that the human Proposal list was capped at the newest 100 rows, while the Inbox exposed local filters without a way to load older results. This could hide reviewable proposals behind unrelated newer records.
- Added bounded keyset paging to `ListProposalsQuery` and the human list API. The stable cursor is the last displayed `(CreatedAt, Id)` pair; ordering and the keyset predicate use the same direct `Guid` comparison already used by other Application orderings, so cursor pages are provider-consistent. Bounded offset paging remains available for compatibility, but a cursor cannot be combined with a non-zero offset. Actor-only `knowledge_proposals` remains scoped to the current Actor subtask and is unchanged.
- Inbox now loads 50 cards at a time, advances its cursor from the last card actually displayed (not the look-ahead row), and provides a localized Load more action. New inserts at the front therefore cannot shift or starve older pages; Refresh starts a new traversal that includes them. Filters and selection continue to operate across all loaded pages.
- Added Application coverage for deterministic cursor traversal across 101 equal-timestamp proposals and retained offset compatibility coverage. BUnit now inserts two waves of newer proposals between page requests and verifies that all 101 older proposals remain reachable with no duplicate cards.

### 2026-12-14 — Pagination CI fixes

- The first exact-head CI run failed both new Application pagination tests on Linux, Windows and macOS. Two independent defects were found and fixed:
- Offset pages: `Skip` was applied before `OrderByDescending`, and EF Core translates a pre-order `Skip` into an unordered `LIMIT/OFFSET` subquery. Pages could therefore overlap and drop rows (101 seeded proposals paged as 97 unique ids). Ordering is now built first and `Skip`/`Take` follow it, producing `ORDER BY ... LIMIT/OFFSET`.
- Cursor pages: the keyset predicate compared `Id.ToString()` text against the provider's stored GUID representation. EF Core SQLite stores `Guid` as uppercase TEXT while the cursor parameter arrives in the lowercase .NET format, so the tie comparison mis-ordered rows and the third page returned 50 rows instead of 1. The predicate and ordering now compare the `Guid` directly, which EF Core binds in the stored representation on SQLite and as a `uuid` comparison on PostgreSQL.
- Locally verified on the rebased branch: full `ProjectBeacon.Application.Tests` run passed (1552 passed, 0 failed, 3 skipped). `ProjectBeacon.Web.Tests` has pre-existing local failures unrelated to this change (they reproduce on the clean branch; the same head is green for Web in CI). Exact-head CI is rerunning after the fix; no browser or production check is claimed.

## 2026-12-14 — Control Plane transient notification service parity

- Unified the seven customer-operator Control Plane pages (Audit, Security, Operators, Email, Billing Plans, Billing Invoices and Organizations) on the already registered `IUiNotificationService`; removed their direct `ISnackbar` injection and calls.
- Success/info/warning messages and intentional validation detail remain transient operation feedback. Unexpected exceptions now go through `ReportException`, which logs the exception and presents a localized generic message with a diagnostic ID instead of exposing `Exception.Message` to the operator.
- This closes the UI-service usage gap only. It does not add a durable customer notification feed, bell, read/dismiss state, notification storage or delivery pipeline. Phase 6 remains blocked on approved event/recipient and retention/erasure contracts in `customer-attention-notifications-readiness-contract-2026-12-09.md`.
- Exact-head CI is pending; no local .NET build or test run is claimed.

## 2026-12-14 — Phase 6 source identity reconciliation

- Rechecked the current source models and handlers without changing runtime behavior: `WorkstationCommand.RequestedByUserId` is nullable, and user-initiated Release Prepare/Verify/Publish commands set it from the exact authenticated `Actor.UserId`. Release completion resolves the exact command and immutable evidence, records the Release state, and stages a Worker-attributed AuditEvent; the AuditEvent is not a customer notification source.
- Confirmed `DaemonDevice` carries a user owner, heartbeat/revocation state and diagnostic JSON; raw Probe/Workstation JSON is not suitable feed content. Online state uses the existing 45-second heartbeat rule.
- Confirmed OrgInvite/ProjectInvite have nullable inviter identity and email-only invitee identity, while the provider-neutral BillingInvoice has no payer UserId. Billing ledger `ActorUserId` and invoice `CreatedByUserId` are mutation attribution, not proof of customer recipients; customer invoice reads are limited to active Org Owner/Admin.
- Added these schema/handler facts to the Phase 6 design contract. No event kinds, audience, broadcast, retention, read/dismiss behavior, notification persistence, readiness probe or UI were approved or implemented. Missing recipient identity remains no recipient.

## 2026-12-14 — Project creation lifecycle fallback

- Reviewed CreateProjectHandler after finding that its optional IAuthorizationService constructor parameter selected a manual OrgMember/SystemAdmin fallback when omitted.
- The fallback checked role membership but did not call EnsureOrganizationActiveAsync; the per-request tenant context used for the requested Org deliberately did not enforce lifecycle query filters. A directly constructed Application handler could therefore create a project in a Suspended/Closed Organization even though normal DI supplied the shared authorization service.
- Replaced the manual fallback with a local AuthorizationService instance whenever no service is injected. Project creation now always uses Org/Administer, including the canonical active-Organization check, before entitlement evaluation or any project/owner/label/history writes.
- Added regression coverage for both Suspended and Closed Organizations using the no-injected-service constructor; an Org Owner must receive Forbidden and no Project/ProjectMember rows may be written. The existing direct-construction API-token denial test remains.
- Reduced ProjectHandlers IgnoreQueryFilters allowlist count from 7 to 5 by removing the fallback's direct OrgMember and User membership queries. Exact-head CI pending; no local .NET test run is claimed.

## 2026-12-14 — Enforce active tenant lifecycle before project-runtime command enqueue

- Chat/Pipeline review found that `EnqueueCommandHandler.HasProjectRuntimeAccessAsync` returned success immediately for a direct ProjectMember. That bypassed the canonical organization/project lifecycle check; `ProjectRuntimeMutationGate` separately checked only Project soft-delete, so a member of a Suspended organization could still enqueue `ChatEnsureSession` or another project-runtime command.
- Replaced the duplicated direct/inherited membership query with `AuthorizationService.CanAsync(ProjectRuntime, Execute)`. This preserves direct ProjectMember and inherited Organization Owner/Admin access while enforcing active Organization and non-deleted Project state at both preflight and the transaction-locked recheck.
- Added a regression proving a direct ProjectMember cannot enqueue ChatEnsureSession after Organization suspension, and Owner/Admin regressions proving inherited organization access still queues against an explicitly attached runtime.
- The `WorkstationCommandHandlers.cs` IgnoreQueryFilters count is reduced from 10 to 8; the remaining entries are separately scoped queue/completion metadata and are unchanged. Exact-head CI pending; no local .NET test run is claimed.

## 2026-12-14 — Reconcile Project Search inventory

- Cross-checked the 5.1 functional inventory against the shipped `ProjectSearchHandler`, `/search` page, Application tests and the already-completed Phase 6 checkbox / P1 backlog entry for merged PR #411.
- Replaced the stale “Global data search absent” GAP with the implemented project-scoped Search v1 contract: project metadata, Tasks, Context, Decisions, Reports and feature-gated Releases; Human + Project/Read; exact ProjectId, EF/RLS isolation; 2–120 character queries, up to 50 results and bounded snippets.
- Explicitly retained cross-project/Org search as unimplemented; no code or search scope changed. This is a documentation reconciliation only and does not change the formal audit checklist count.

## 2026-12-14 — Exclude inactive organizations from customer project read models

- Route/read-model review found that `CurrentProjectLookup`, `ListMyProjectsHandler` and the legacy `GetProjectOverviewHandler` used `IgnoreQueryFilters()` and checked Project membership/soft-delete, but did not consistently check the owning Organization lifecycle. A suspended or closed tenant could therefore still appear in the customer project switcher/current-project metadata, summaries, or pulse path. The path also allowed a preferred deleted project to resolve before the downstream DTO query hid it.
- Added explicit `Org.LifecycleStatus == Active` to every current-project candidate path, including preferred project, direct ProjectMember, inherited Org Owner/Admin and System Admin selection. Suspended/Closed org-only membership no longer binds a customer project/org tenant.
- `ListMyProjectsHandler` now filters non-active owning Organizations for both regular users and System Admin, before loading any project/task summaries. `GetProjectOverviewHandler` now uses canonical `AuthorizationService` `Project/Read` and explicitly bounds its summary to a non-deleted Project in an Active Org. `GetProjectPulseHandler` inherits the same guard through `CurrentProjectLookup`.
- Added regression coverage for Project Members and Org Owner/Admin, System Admin, and the integrated current-project/list/overview/pulse read models. Exact-head CI pending; no local .NET test run is claimed.
- Aligned live circuit revalidation with the fail-closed contract. `CurrentProjectLookup` now resolves active organizations only, so a suspended-only membership binds no tenant; a live InteractiveServer circuit whose organization was suspended is signed out unless another active membership remains. Updated the circuit regression that previously expected the suspended tenant to be retained with an inactive marker, and refreshed the revalidation comment that still described the old suspended-tenant fallback.


### Follow-up: all-project inventory API

- The route inventory identified a separate System Admin branch in `ListProjectsHandler` behind `GET /v1/projects`. Because it deliberately uses `IgnoreQueryFilters()`, it also needed an explicit active owning-Org predicate; the regular member branch now states the same condition explicitly rather than relying only on ambient tenant filters.
- Added a handler regression covering System Admin, direct ProjectMember and inherited Org Admin lists against active and suspended organizations. The existing `ProjectHandlers.cs` allowlist count remains 7, with the reviewed lifecycle constraint recorded.

## 2026-12-14 — Block device Chat callbacks after Organization suspension

- Further Chat boundary review found that device-originated `AppendChatPart`, `MarkChatIdle` and `ReportChatUsage` intentionally read session rows through `IgnoreQueryFilters()` and used the ordinary project mutation lock. That lock rejected soft-deleted Projects, but did not check the owning Organization lifecycle, so a late device callback could still update a session after Organization suspension.
- Added a separate exact-ProjectId active-tenant row lock that requires `DeletedAtUtc == null` and `Project.Org.LifecycleStatus == Active`. Applied it only to the three device callback handlers; the original lock remains unchanged for runtime detach/revocation cleanup paths.
- Added a regression that suspends the owning Organization and verifies all three callbacks are rejected without changing Chat status, adding parts or storing usage totals. Existing Project Trash and wrong-device callback regressions remain intact.
- Updated the reviewed `ProjectRuntimeHandlers.cs` IgnoreQueryFilters count from 25 to 26 for the one additional exact-project lock query. Exact-head CI pending; no local .NET test run is claimed.


## 2026-12-14 — Block harness credential refresh for inactive tenants

- Follow-up review of the device-only harness endpoint found that `IssueHarnessTokenHandler` validated the running command/session and runtime binding, but read Project MCP configuration via `IgnoreQueryFilters()` and could return a fresh harness token after Organization suspension.
- The handler now revokes any previous harness credential first, then requires the exact active-tenant project lock before reading MCP configuration. It repeats that gate inside the final token-persistence transaction before locking the exact ProjectRuntime and inserting the replacement token.
- Added a regression that issues a valid token, suspends its owning Organization, retries the same command generation, and verifies the refresh is Forbidden and the previous token is revoked with no replacement credential.
- The existing `HarnessTokenCommands.cs` IgnoreQueryFilters count remains 10; its reviewed allowlist entry now documents the active project/organization gate. Exact-head CI pending; no local .NET test run is claimed.

## 2026-12-15 — Reconcile audit plan, feature index and authorization matrix after the lifecycle merge wave

- After merging #548–#555 and #556/#557, reconciled the audit documentation against final `main` (`0d8a3c30`). The current authorization matrix now records: every customer project read model (discovery, switcher, current-project binding, overview/pulse and the `/v1/projects` inventory including the System Admin branch) includes only non-deleted projects in Active organizations, and System Admin does not bypass Suspended/Closed lifecycle in customer read models (PRs #549/#552); workstation command enqueue authorizes through canonical `AuthorizationService.CanAsync(ProjectRuntime, Execute)` with active Project/Org checks at preflight and inside the transaction-locked recheck (PR #554); device-originated Chat callbacks (`AppendChatPart`/`MarkChatIdle`/`ReportChatUsage`) and harness credential refresh require the exact active-tenant project row lock (PR #555). The target matrix already stated the inactive-organization deny contract; only the current matrix lagged.
- Recorded the completed direct Application handler entry-point review in the audit plan (Phase 0 progress note): Worker landing dispatch is guarded through `EnqueueCommandHandler` (#554); `ExpiredRecordsCleanupService` 22 `IgnoreQueryFilters()` call sites are covered by the reviewed allowlist; `PipelineActorQueueDispatcher` carries no internal authorization and relies on its callers, and the open question whether a Suspended organization's pipeline should keep advancing Actor turns is recorded as a product decision, not a code gap; CLI/OpsAgent/Infrastructure have no direct Application handler entry points outside the UI/API call graph.
- Closed the Phase 7 documentation-sync checklist item: the feature index was verified current (updated in #552), README/UI spec were reconciled in Phase 0, and the contract docs were updated by this PR. Checkbox progress recalculated; browser/device acceptance, screenshots baseline, the Notification/Readiness contract and the product-decision items remain explicitly open.
- Documentation-only reconciliation; no code, schema or behavior changed. Exact-head CI pending; no local .NET test run is claimed.


## 2026-12-15 — Browser route acceptance and screenshot baseline refresh

- Brought up the local acceptance environment: `beacon-postgres` container on port 5433 over the existing `pgdata` volume (the fleetcore-dev stack keeps 5432), `ConnectionStrings__Default` overridden to 5433, Web on http://localhost:5083 in Development.
- Seeded isolated acceptance fixtures: `Accept-Org` (active) with Owner/Admin/Member accounts, `Accept-Suspended-Org` (suspended) with an Owner account, and a platform operator account with a persisted `SystemAdministrator` role. Acceptance logins use the shared test password already published in the p15/chat seed scripts; no real secret was created or printed.
- Ran direct-URL role-by-route acceptance (`tests/playwright/acceptance/role-route-matrix.js`): 20 customer routes for three active roles plus the suspended-org owner.
- Found and fixed a real defect: `Dashboard.razor` built `ListTasksByStatusCommand` without an `ActorContext`, so the Task/Read authorization check rejected an anonymous actor; the "Currently running" panel stayed empty for every role and a spurious "You don't have permission to Load in Dashboard" toast appeared. The call now passes the caller actor and a BUnit regression test (`DashboardRenderTests`) guards it.
- Verified correct boundaries in the same run: billing renders a restriction notice for Members without leaking data; `/projects/new` renders for authenticated users with creation gated in the Application handler; the suspended-org owner is signed out fail-closed on every customer route, confirming the #552 lifecycle behavior live.
- Ran Control Plane acceptance (`tests/playwright/acceptance/control-plane-matrix.js` against an app started with `CONTROL_HOST=localhost`): unauthenticated `/admin/audit` redirects to `/control/login`; the operator login reaches all eight allowlisted control routes; customer routes 404 on the control host and `/admin/*` 404s on the customer host.
- Regenerated the committed screenshot baseline (120 shots across six breakpoints with `BEACON_SCREENSHOT_UPDATE=1`); the previous baseline was stale, even on anonymous pages. The refreshed baseline is reproducible from the documented acceptance seed and shows the fixed dashboard.
## 2026-12-15 — Dependency-migration spike: Bunit 2.x + HtmlSanitizer 11 deferred

- Investigated dependabot #565 (Bunit 1.40 -> 2.15.2) and #566 (HtmlSanitizer 9.2.1039 -> 11.0.88) as one coordinated spike on a scratch branch; the branch was discarded and no repository change is claimed.
- The two bumps are interdependent through AngleSharp: HtmlSanitizer 11 pulls a newer AngleSharp whose interface changes break the Bunit.Web 1.40 AngleSharp wrappers at runtime (`TypeLoadException: add_BeforeToggle ... does not have an implementation`), so #566 cannot be green with Bunit 1.40.
- Bunit 2.x compiles after mechanical renames (`RenderComponent` -> `Render`, `FakeAuthenticationStateProvider` -> `BunitAuthenticationStateProvider`, `SetParametersAndRender` -> `Render`), but ~150 render tests then fail at runtime: MudBlazor `KeyInterceptorService` disposal semantics and changed markup-rendering expectations.
- Decision: defer to a dedicated dependency-migration workstream (bump both together, migrate `BUnitRenderBase` disposal and markup expectations, exact-head CI green). Both PRs remain open with diagnostic comments; this is hygiene, not an audit gap.
## 2026-12-15 — Locale and accessibility matrix for the main customer flows

- Locale matrix (`tests/playwright/acceptance/locale-matrix.js`): five supported cultures (en, ru, de, ja, zh) over dashboard, board, settings and organization. Page text differs from the en baseline in every culture (localization applied), zero console errors across the run, and the ru spot check renders a fully localized shell and content without layout breakage.
- Accessibility matrix (`tests/playwright/acceptance/a11y-matrix.js`; axe-core added as a tests/playwright devDependency): anonymous landing/login plus authenticated dashboard, board, settings, organization and chat. Findings are recorded as follow-up UI work and are deliberately not fixed here:
  - `color-contrast` (serious) on every authenticated page (28 nodes on dashboard) - secondary text on the dark theme;
  - `aria-required-attr` (critical, 3 nodes) on /settings;
  - `nested-interactive` (serious) on dashboard, board, settings, organization and chat;
  - `document-title` (serious) on every page, anonymous included;
  - moderate rules: region (content outside landmarks), landmark-one-main, page-has-heading-one, heading-order, label-content-name-mismatch, aria-progressbar-name, aria-input-field-name (organization) and empty-table-header (organization).
- These are automated-rule evidence only; a manual screen-reader pass remains open, and the physical-device Chat keyboard acceptance remains open because no device is available in this environment.

## 2026-12-15 — a11y follow-ups: aria-checked fixed; nested-interactive and document-title recorded as open

- Fixed the critical `aria-required-attr` violation on /settings: the appearance radios rendered `aria-checked=""` (selected) or no attribute (unselected) because Blazor renders bool-valued attributes as empty or omitted; they are now bound to explicit `"true"`/`"false"` strings. Verified with axe (0 violations) and live: clicking Light moves `aria-checked` to `Light=true` and clears the others.
- `nested-interactive` on MudMenu activators is a library pattern constraint, not app markup: MudBlazor renders the activator wrapper as `role="button"` and expects the activator content to carry its own toggle handler. Replacing the inner button with a non-interactive span removes the axe violation but breaks menu toggling (verified live: `aria-expanded` stays false after clicking the wrapper), so the original markup was kept. Upstream candidate for MudBlazor.
- `document-title` (serious) remains open: the rendered document has no `<title>` element at all. App.razor is the root document with `<HeadOutlet />`, but Routes use `InteractiveServerRenderMode(prerender: false)` and no head content reaches the outlet even though all 38 pages declare `<PageTitle>`. This needs deeper investigation (render-mode/prerender interaction, or a scripted title fallback); it is deliberately not guessed at here.
- `color-contrast` (serious, dark-theme secondary text) is deferred: a palette change would affect every page and the screenshot baseline and needs a design decision.


## 2026-12-15 — Cold review of the acceptance wave (four isolated rounds)

- Round 1 (two isolated reviewers over the branch diff): the code hunk (Dashboard ActorContext fix plus the bUnit regression test) returned 0 findings; the reviewer independently confirmed the defect and that the test fails before the fix. The four new acceptance scripts returned 8 findings: 7 confirmed (a DENIED substring heuristic that misfired on the /projects/new creation hint and inverted the owner/member verdicts; missing login-success checks in the a11y and locale matrices; an undetected operator-login failure in the control-plane matrix; unlabeled DOM after a swallowed networkidle timeout; a locale hash comparison that cannot distinguish localization from transient UI; fixed settle sleeps; a single-role login throw that discarded the whole report) and 1 rejected (a claimed lockfile desync: the branch lockfile does contain axe-core; the reviewer had read the base).
- Round 2 (fix diff): 5 findings - the replacement DENIED regex matched no string in any culture (dead verdict); the per-role login catch flipped the exit code to 0 on total login failure; the ja/zh locale tokens were the Dashboard resx values instead of shell-nav labels (false token-miss evidence on six lines); the unauthenticated boundary check was not wired into the failures list; login throws discarded already-computed anonymous/UNAUTH evidence.
- Round 3 (fix diff): 1 high timing-dependent finding - the UNAUTH boundary gate sampled the URL after a fixed 500 ms sleep while the /admin/audit to /control/login redirect is client-side (prerender:false circuit), so a slow circuit chain would fail a healthy run; plus two minor notes (de/ja/zh PageNotFound copy absent from the DENIED regex, unreachable in the en-culture run; the locale matrix exits 0 on token-miss by design as an evidence-only tool).
- Round 4 (fix diff): 0 findings; the reviewer verified the waitForURL semantics against the installed Playwright 1.63 bundle, the client-side redirect mechanism in App.razor/Routes.razor, and every new regex literal against the de/ja/zh resx PageNotFound values. It also noted, as pre-existing and unchanged, that the role matrix exit code reflects login failures only: per-route verdicts feed the report, because REDIRECT is the expected good outcome for the suspended role and cannot gate the exit code.
- Every script fix was re-verified live against the seeded acceptance environment after each round: /projects/new is ACCESS for the three active roles with the suspended owner REDIRECT to /login; ja/zh report lang-ok and token-ok on all four pages; a11y lines carry the settled URL; exit codes are honest on healthy runs.
## 2026-12-15 — Accessibility wave: titles, progressbar names, organization labels, composite names, contrast palette

- `document-title` (serious, every page): the prerender approach (PR #572) was closed after three CI attempts each failed a different mobile chat assertion - transcript pane `boundingBox` null, login `waitForURL` timeout amid a migration race, dock bottom-sheet element not found - because re-enabling prerender hands off SSR DOM to the interactive circuit and races mobile layout assertions (and risks a desktop-layout flash on phones). The replacement, PR #577, mounts a `PageTitleSync` component inside the interactive Routes tree that mirrors the per-page `<PageTitle>` declarations through a route table and applies them via `beaconShell.setTitle` on first render and on every `LocationChanged`. Verified live: landing/login/dashboard render their titles, board and settings update after SPA navigation, axe `document-title` is clean on every scanned page, console error-free.
- `aria-progressbar-name` (PR #573): `PbProgress` gained an `AriaLabel` parameter; the Dashboard pipeline-substage and system-load bars pass localized `Pipeline` / `SystemLoad`, and the board task card's determinate `MudProgressLinear` splats the localized `Pipeline` label. Rule reports 0 on /dashboard and /board.
- /organization (PR #574): the inline member-role `MudSelect` carries the localized `Role` accessible name; the actions column's empty `<th>` gets a visually-hidden localized `Actions` label via a new `.beacon-sr-only` utility. Both rules report 0.
- `label-content-name-mismatch` (PR #575): the appbar avatar's accessible name now leads with the visible initials ("AC acc-orgowner"); the project switcher drops its `aria-label` so the visible kicker and project name form the name. Rule reports 0 and both menus still open.
- `color-contrast` (PR #576): dark-theme tokens moved to measured WCAG AA values - `TextMuted` #707b8b -> #87919f, `SidebarMuted` #596474 -> #7e8896, `InfoDarken` #4d8ec9 -> #4f90cb, accent tint #29284c -> #262547. The a11y matrix shows zero color-contrast violations on dashboard, board, settings, organization and chat (previously 29/9/9/13/11). Light theme untouched.
- Still open after this wave: `nested-interactive` on MudBlazor menu activators (library constraint, upstream candidate); the moderate structural rules (`heading-order`, `page-has-heading-one`, `region`, `landmark-one-main`) which need a landmark/heading markup redesign; and the manual screen-reader pass. Determinate `MudProgressLinear` instances on pages outside the a11y matrix (context, roadmap, chat, workstations, agents) await a follow-up label sweep.

## 2026-12-15 — Cold-review follow-up: PageTitleSync cuts the #fragment too

The wave's cold diff review confirmed one regression: CurrentPath() stripped the query string but not the #fragment, and NavigationManager.ToBaseRelativePath keeps fragments, so a refreshed or bookmarked /page#anchor URL (the app's own in-page links generate them on /organization, /roadmap and the landing page) fell through to the localized Page-not-found title while the page itself worked. CurrentPath now cuts at the first of '?' or '#'; verified live on fresh loads with fragments and with query+fragment, with no regression on plain or SPA-navigated routes. A second isolated cold review of the fix diff reported 0 findings.

## 2026-12-15 — Structural accessibility wave: landmarks, headings, and the missing landing stylesheet

- Landmarks: MainLayout and ControlLayout wrap the page body in `<main>`, AuthLayout splits into `<header>` (language switcher) and `<main>`, so `region` and `landmark-one-main` clear on every scanned page. The `<main>` is always present in MainLayout so the landmark exists even before the body gate opens. 
- Headings: the shell page title (MainLayout), the shared PageHeader, the landing hero, and the eight auth pages become semantic `h1` carrying the MudBlazor typography classes so nothing restyles; landing section headings become `h2`/`h3` and the settings sections `h2` in the same typography-preserving way, clearing `page-has-heading-one` and `heading-order`. 
- Status chips inherited muted row text and measured 4.1:1 on the info tint; chip content now uses the secondary text token, which clears every chip tint (dashboard color-contrast back to 0). 
- Found while screenshot-verifying the change: the landing page had been rendering without its stylesheet since prerender was switched off (f786afd3) - landing.css was linked through `<HeadContent>`, which only reaches the document via the prerendered HeadOutlet and never renders with prerender: false (the same dotnet/aspnetcore#53917 limitation as the missing PageTitle). The link moved to the static App.razor head with a comment; the dead HeadContent block was removed. Live screenshot confirms the styled landing returns. 
- Remaining after this wave: `nested-interactive` on MudBlazor menu activators (library constraint, upstream candidate) and the manual screen-reader pass.

## 2026-12-15 — a11y matrix coverage wave: six more pages, seven fixes

- The a11y matrix now scans backlog, roadmap, context, settings/workstations, settings/agents and the task detail page (the task id is taken from the first dashboard link so no database row is hardcoded); the dashboard probe waits for the task anchor instead of networkidle, which never settles under SignalR and silently skipped the page on one run. 
- First scan of the new pages found seven defects, all fixed: the backlog delete-actions column had an empty `<th>` (visually-hidden localized Actions label, same pattern as the organization table); context, workstations and the task page jumped from h1 to h6 section headings (semantic h2 carrying the h6 typography classes, including the four task panels used only by the task page); the shell breadcrumb link was distinguished by color alone (`.beacon-page-subtitle a` now underlines); the task attachment `InputFile` had no accessible name (critical `label`; now aria-labels with the localized panel title); and the task page rendered two unnamed complementary landmarks (the drawer aside and the page aside) which now carries a localized aria-label. 
- After the fixes every scanned page reports only the upstream `nested-interactive` constraint; screenshot confirms the underlined breadcrumb reads as a link without breaking the appbar design.

## 2026-12-15 — Coverage wave merged; nested-interactive recorded upstream

PR #582 merged: the a11y matrix now scans thirteen pages (backlog, roadmap, context, workstations, agents and the task detail page added); every page reports only the upstream `nested-interactive` constraint. The wave's two cold-review follow-ups landed in the same PR: discovery failures and URL mismatches are now loud (NOT SCANNED lines + non-zero exit), and the report is written from a `finally` block so a mid-run crash cannot leave a stale artifact. The `nested-interactive` pattern on MudMenu activators was filed upstream as MudBlazor/MudBlazor#14567 (user-approved); the app keeps the working markup and the matrix keeps reporting the violation as known upstream debt.

## 2026-12-15 — Locale matrix coverage wave; upstream issue text corrected

- The locale matrix now scans the same nine authenticated pages as the extended a11y matrix (backlog, roadmap, context, settings/workstations, settings/agents added next to the original four). Five cultures times nine pages: every row reports lang-ok, token-ok and a hash that differs from the en baseline, with zero console errors - localization misses on secondary pages were exactly what this matrix should catch, and there are none. 
- The MudBlazor upstream issue for the nested-interactive activator pattern (MudBlazor/MudBlazor#14567) was republished with corrected text: the first publication went through a PowerShell here-string where backticks are escape characters, which corrupted the code spans (and injected a BEL character); the corrected body carries intact code spans, the real activator markup verified against the live axe target (`div.mud-menu-activator[role=button]` wrapping the inner control), the current page count (13 scanned pages, not 5) and .NET 10 instead of the wrong .NET 9.

## 2026-12-15 — MudBlazor 9.9.0 to 9.15.0 bump wave

- Dependency bump verified on a local build of the bump branch: clean build, Web.Tests run side-by-side with main (the failing HttpTests/bUnit subset fails identically on main in this environment - local https-port and parallelism noise, not a bump regression), a11y matrix identical to pre-bump (only the upstream nested-interactive constraint remains), role-route matrix exit 0, dashboard/settings screenshots intact, zero console errors. 
- The nested-interactive activator pattern is still open upstream (MudBlazor/MudBlazor#13983) and is not addressed by 9.15.0; the bump is dependency hygiene, not a fix for that violation. 
- Environment note for future local runs: starting the web app against the docker postgres now requires POSTGRES_PASSWORD (migration/superuser role) and POSTGRES_APP_PASSWORD (application role) to be set to different values - PostgresConnection.EnsureAppRoleAsync rejects equal passwords; the local dev app role password was set to the new independent value during this wave.

## 2026-12-16 — .NET 11 runtime wave (PR #586)

- PR #586 merged as `3d5d4861`: all 16 production/test projects retargeted to `net11.0`; `global.json` and the CI/release SDK pins moved to 11.0.101; the Docker sdk/aspnet stages moved to 11.0; the Microsoft/EF/System package line moved to 11.0.1, the Npgsql EF provider to 11.0.0 and `dotnet-ef` to 11.0.1; patch-level third-party bumps (xunit.v3 4.0.4, BCrypt.Net-Next 4.2.1, SharpToken 2.0.6) and Roslyn 5.13.0 / MSBuild-StringTools 18.13.1.
- This wave supersedes the 2026-12-08 baseline statement for the live tree: .NET 10 LTS was the migration target because .NET 11 is STS, and that journal line stays as the historical record of the 9→10 migration; the .NET 11 move is a later, separate runtime decision. AGENTS.md, README.md and docs/development/test-environment.md were aligned to the .NET 11 baseline inside the PR.
- EF Core 11 API adaptation: `TenantFilterTests` uses `IReadOnlyEntityType.FindDeclaredQueryFilter(null)` instead of the removed `GetQueryFilter()` accessor. The EF model snapshot changes only its auto-generated `ProductVersion` annotation — no schema change and no new migration.
- The direct `Microsoft.Extensions.Hosting.Abstractions` reference was dropped from `ProjectBeacon.Application`; the resolved .NET 11 graph supplies `Hosting.Abstractions` 11.0.x transitively, so the `IHostEnvironment` use in `OrgHandlers.cs` still compiles. An isolated cold diff review before the merge flagged exactly this as a potential build break; the exact-head local build (0 errors) and the resolved dependency graph refuted it.
- Verification: exact-head CI green (build-test Linux/Windows, Chat Playwright E2E — run 49620128599); the PR reports a clean solution build on SDK 11.0.101 and Application.Tests 1570 passed / 0 failed on net11; the new BL0013 diagnostic is suppressed at its single intentional call site in `CircuitTenantRebindHandler`.
- Still deferred to the dedicated dependency-migration workstream recorded above: the bUnit 2.x, Tomlyn 2.x, HtmlSanitizer 11, QRCoder 1.9 and Spectre 0.57 bumps; dependabot #565/#566 remain open with their diagnostic comments.

## 2026-12-16 — Phase 7 browser-verification wave (states, widths, keyboard) and documentation closure

- Added two acceptance scripts and ran the full verification set against a local acceptance build of the current `main`: `tests/playwright/acceptance/state-matrix.js` (task/device/command state surfaces) and `tests/playwright/acceptance/responsive-matrix.js` (eight-width overflow contract, keyboard pass, optional culture override for long-translation evidence).
- Environment: the pre-existing `pb-net11` instance on 5083 was left untouched; the current build was started as a second instance on 5084 against the shared `beacon-postgres` (5433). One login per matrix run: the auth endpoints are rate limited and repeated logins produced a 429 on `cookie-login`, so the responsive matrix reuses one session cookie through a temporary storageState file that is deleted after the run.
- Results on the current build, zero console errors in every run: role-route matrix — 19 customer routes × three active roles all ACCESS, suspended-org owner fail-closed on every route; state matrix — running/success/failed/queued/offline/empty/error verified live on seeded ST-* fixtures plus the existing marker tasks, the pipeline-internal waiting state recorded as covered by the Application waiting-form tests and the Chat Playwright suite (not seeded); responsive matrix — 48/48 page/width pairs with `scrollWidth == innerWidth`, keyboard Tasks link activated with Enter at 1440 and 12 focus stops at 390; German overflow pass at 430/360 clean; a11y matrix — 11 pages clean apart from the recorded upstream MudBlazor nested-interactive constraint; locale matrix — 5 cultures × 9 pages lang-ok/token-ok.
- Documentation closure: UI-COMPOSITION-REFACTOR items 21/54/55 checked with evidence; the UI implementation journal gained the closing 2026-12-16 section; plan Phase 7 checkboxes for visual verification, long translations, state verification and route/role verification checked with evidence; the archive-only-replaced-plans item closed by adding status headers to the four §11 documents (master roadmap v1 historical, UI/UX review v1.1 note updated, Import snapshot already historical, UI journal extended). No historical decision or ADR was removed.
- Still open after this wave: the manual screen-reader pass (requires a human operator), the UI/API/MCP parity check for changed functions, the physical-device chat keyboard acceptance, the product decisions (Notification/Readiness contract approval, reviewer-assignment contract, model-backend ownership, suspended-org pipeline continuation), and the deferred dependency-migration wave (#565/#566).
- ProjectBeacon MCP was not available as a tool in this context; the repository, the database and the live HTTP acceptance environment were used as the documented fallback.
- UI/API/MCP parity check for the changed functions (plan Phase 7 item), verified by entry-point review: workstation command enqueue — UI, `/v1` and the Worker all route through the single `EnqueueCommandHandler` with `AuthorizationService.CanAsync(ProjectRuntime, Execute)`; MCP intentionally exposes no command-enqueue tool. Device-originated chat callbacks and harness tokens — device routes are `RequireDevice` onto the same tenant-row-locked handlers (`AppendChatPart`/`MarkChatIdle`/`ReportChatUsage`, `IssueHarnessToken`), harness-token validation is enforced in `ApiTokenAuthMiddleware` with active-tenant and capability scopes, and MCP consumes the same `/v1` API; human chat routes stay user-scoped on the same session handlers. Lifecycle read model — UI, `/v1/projects` and MCP `GetProject`/`ListTasks` all resolve through `GetProjectHandler`/`ListProjectsHandler`, the single query carrying the active-org/non-deleted filter. Proposal accept/reject — UI and `/v1` share `ListProposalsHandler`/`AcceptProposalHandler`/`RejectProposalHandler`; MCP exposes no proposal tools. Project search — UI-only surface via `ProjectSearchHandler`; no API or MCP surface exists, so no divergence is possible. Together with the Phase 0 finding that CLI/OpsAgent/Infrastructure have no direct Application handler entry points outside the UI/API call graph, every changed customer function has at most one authorization path per surface. The plan item is checked with exactly this scope.
- The two new matrices went through three isolated cold reviews before merge. Round 1 returned six findings, all fixed and re-verified: the loading check counted the persistent pipeline track as a loading indicator (false OK); the culture override was never verified although `/culture` coerces unknown values to en; an empty width list produced "MATRIX PASSED" with zero coverage; the running check was page-scoped instead of fixture-scoped; the ST-* fixtures were seeded before cleanup was armed, so a browser-launch failure would leak rows into the shared acceptance DB; and a stale not-yet-run paragraph in the UI journal contradicted the closing section. Guard sanity checks confirm an empty width list and an unsupported culture value (`de-DE`) now exit 2. Round 2 returned one latent finding: the exact `[aria-label="Loading"]` selector could never match the "Loading..." resource value; fixed with a prefix match. Round 3 returned zero findings on that one-line fix and corrected the inline claim that the board loading bar is unreachable — .NET 11 renders the transient bar while `OnInitializedAsync` is pending — so the comment and the NOT-CAPTURED detail were reworded; the re-run records loading as NOT-CAPTURED with the polling-window reason and the matrix still passes with exit 0.

## 2026-12-16 — Device-emulation and screen-reader consumption audit wave

- Mobile Chat item (Phase 2): new `tests/playwright/acceptance/mobile-chat-keyboard.js` runs the mobile Chat surface under iPhone 13 Playwright device emulation (touch, device UA, 390x664) against the acceptance host: seeded session opens; the composer commit-on-blur contract is verified (draft uncommitted while typing, committed on blur, send button tracks it); the mobile send button reaches `SendChatPromptHandler`, which fails closed for a session without an external OpenCode session; software-keyboard open and close through visualViewport resize; send stays enabled and tappable under the open keyboard; no horizontal overflow; cleanup is itself a verdict. Dispatching to a live daemon is out of scope, matching the CI Chat suite which keeps its device offline. Two diagnosis facts recorded: MudTextField is not Immediate, so the draft reaches the component on blur (what a real device does when the software keyboard is dismissed); and during emulated navigation the init script can observe a transient pre-emulation innerHeight, so the mock viewport height is taken from the live innerHeight at resize time instead of the mock's initial value. A native-device spot-check remains recommended.
- The wave-2 cold review returned three findings, all fixed before merge. The high one: the first version asserted a sent part via `waitForSelector('text=<typed text>')` after tapping Send, but the seeded session fails the `SendChatPromptHandler` external-session guard, the draft stays in the composer textarea, and Playwright's text engine matched the textarea value — the verdict passed vacuously while no part was ever sent (the run screenshot shows the "Failed" session chip and the retained draft). The script now asserts the composer commit contract and the fail-closed notification instead. Two low findings: a cleanup failure printed but did not affect the exit code (now a FAIL verdict), and the a11y-tree audit lacked the settled-URL guard its sibling matrix has (added).
- Screen-reader consumption audit: new `tests/playwright/acceptance/a11y-tree-audit.js` dumps the Chromium accessibility tree — the structure a screen reader consumes — for eight customer pages: every interactive node carries an accessible name, navigation and main landmarks present, no heading skips, no aria-hidden focusables — 8/8 OK, with tap-target metrics as informational detail. The visual-browser design audit on the login surface reports zero contrast/overflow/broken-image issues (password entry is blocked in that tool for safety, so authenticated pages were audited through Playwright). New finding recorded, not fixed in this wave: ten sub-24px interactive targets on /settings/workstations (eight 22x21 icon buttons, two 15px-high inline links) — filed as a UI follow-up in UI-COMPOSITION-REFACTOR.
- The plan's mobile Chat and keyboard/screen-reader items are checked with the evidence above; the voice screen-reader pass (Narrator/NVDA) is recorded as a recommended human spot-check, not a blocker.

## 2026-12-16 — Dependency-migration wave (bUnit 2 and HtmlSanitizer 11)

- Bumped `bunit` 1.40.0 → 2.15.2 and `HtmlSanitizer` 9.2.1039 → 11.0.88 together: the pair is interdependent — HtmlSanitizer 11 pulls a newer AngleSharp whose API bUnit 1.40's wrappers no longer match (TypeLoadException `add_BeforeToggle`, 55 Web.Tests failures), while bUnit 2 removes those wrappers; neither bump is green alone. Supersedes #565 and #566.
- Applied the official bUnit 1→2 migration to ProjectBeacon.Web.Tests: `RenderComponent<T>`/`SetParametersAndRender` unified into `Render` (on the context and on the rendered fragment), `FakeAuthenticationStateProvider` → `BunitAuthenticationStateProvider`, the file-local `TestContext` alias repointed to `Bunit.BunitContext` so existing signatures keep working, `BUnitRenderBase` switched from `IDisposable` to `IAsyncDisposable` (bUnit 2's container owns IAsyncDisposable MudBlazor services, so the synchronous Dispose path throws during teardown), `UiNotificationServiceTests` switched to `await using`.
- The render tests pin an `en` culture: their assertions are English resource strings, and on a non-en machine (this dev host is ru-RU) the localizer produced translated markup — the same tests fail on plain `main` locally for this reason, recorded here so a CI diff is not misread as a regression. The pin sets the process-wide default at module init (`TestCultureInitializer`), pins the current thread in the render-test base and restores the previous culture in `DisposeAsync` (xunit v3 disposes on the same thread), so pool threads and later tests on a reused thread are not polluted.
- Verification: full `dotnet test ProjectBeacon.Web.Tests` on this host with the CI skip-lane environment (`BEACON_TEST_SKIP_POSTGRES=1` and `POSTGRES_APP_PASSWORD` set) — 425 tests, 0 failures, 3 reported postgres skips; the cold review ran the suite twice (once without the postgres env var, where 30 HTTP integration tests fail in `PostgresConnection.Resolve` for environmental reasons unrelated to the diff, once with it, 0 failures) and probed xunit v3 async disposal, bUnit 2 `Render` parameter retention and .NET 11 culture inheritance. The postgres-backed lanes run in CI with the CI environment variables.
- Still deferred after this wave: Tomlyn 2.x, QRCoder 1.9 and Spectre.Console 0.57 — no upstream pressure, and the majors need their own validation wave.

## 2026-12-16 — Product decisions recorded: notifications contract, readiness frame, model backend, reviewer contract

- The product owner approved the recommendations made after the audit-fix waves. The decisions are recorded as §10 of [customer-attention-notifications-readiness-contract-2026-12-09.md](customer-attention-notifications-readiness-contract-2026-12-09.md) and cross-referenced from the audit plan; no runtime behavior, schema or permission changes are included.
- Notifications: first-release event family fixed to Proposal Inbox review transitions — ordinary proposals and NeedsReview context drafts notify the Inbox review gate holders (every project member in current code, approved as a derived audience), everything whose approval requires Project/Administer under its own approval handler (Proposed Decision/Constraint entities via their Decision/Constraint handlers; proposals targeting Decision, Constraint or Milestone and ContextSection delete proposals via ProposalReviewPolicy) notifies manager-only because the Inbox list shows them to every member while their approval is admin-gated; a "project-wide broadcast" is defined as a membership-only audience, so a derived all-members audience is allowed and resolver tests prove the derivation. Pipeline form waiting events come second (recipient = the owner of the bound non-revoked workstation, the reconciled responder rule); every other source family stays event-less until its own recipient contract and resolver tests exist, and missing recipient identity means "no recipient", never a broadcast. Idempotency key, per-recipient read/dismiss, source re-authorization on every open and a single 30-day purge rule for hidden and dismissed pointers (§10.5) approved; no history view (§10.3/§10.5) and no bell in the first release (§10.9).
- Readiness: approved as a separate opt-in, non-blocking diagnostic per §6 of the contract — checks on the credential-owning device, sanitized metadata only, account-private vs minimal project-shared signal, per-test consent for anything that can create provider cost.
- Personal model backend configuration stays account-owned; revisit triggers (billing/quota enforcement, org-level model governance) recorded. Approval rights for non-admin Members stay forbidden; the reviewer assignment contract is drafted in §10.8 for the task-verdict surface (assignment row per TaskId and ReviewerUserId, Owner/Admin-only assignment controls, re-validation inside the mutation coordinator, AuditEvent on assignment) and must be persisted before any rights change.
- Plan items 678 and 794 checked with the decision notes; 680/681/804 annotated as approved-contract-pending-implementation. Implementation waves for the feed, readiness and the reviewer contract follow the contract doc §9 order and §8 gates.

## 2026-12-16 — CLI progress-revocation flake hardened (PR #592)

- The Windows CI lane failed twice on `RunPipelineSession_AbortsSelectedRuntimeWhenProgressAuthorizationIsRevoked` at the bare `Assert.True(provider.CancellationObserved)`. Hand-trace (cold review) confirmed the interleaving: on the MAF path the provider token is cancelled in `MafChatClient.GetStreamingResponseAsync`'s `finally`, a thread-pool continuation the executor's wait chain does not necessarily await before `ExecuteAsync` returns, so the flag can land just after the assert. The native path cancels synchronously and never hit the race. (Correction 2026-12-19, PR #622 CI: this claim proved incomplete — the native path (useMaf: False) failed this same assert once on the Linux lane; a rerun of the job passed, so the race is transient on the native path too, not MAF-only. The 5 s polling window — not the choice of path — is the mitigation.)
- The assertion now polls the flag for up to five seconds (100 × 50 ms) before failing, with a message naming the expected behavior; review follow-up makes the poll honour `TestContext.Current.CancellationToken` so an aborted MTP run does not overshoot. The check's outcome is unchanged: cancellation must still be observed, and the test still fails (later) if the product stops cancelling.
- Local full `ProjectBeacon.Cli.Tests` run with the fix: the dispatch test passes; the only local failure is the pre-existing environment-dependent `AgentTaskGitOperationsTests.GitPublish_RefusesLocalOriginWithoutPushingTaskBranch`, which fails identically without the change on this ru-RU host. Exact-head CI is the gate for the Windows lane.

## 2026-12-16 — Workstations tap-target wave (WCAG 2.2 target size)

- Closed the sub-24px follow-up filed by the a11y-tree audit: eight 22x21 numeric-field spin buttons and two 15px-high inline links on /settings/workstations.
- MudBlazor resets the spin buttons with `min-width/min-height: unset` at a higher specificity than a bare class selector, and the reset was verified live through CSSOM before the fix; the override now names the same control chain plus the page-scoped `beacon-numeric-field` class on the control root (compound selector, no `!important`). The four dense numeric inputs on the page grow to 48px so the two 24px arrows fit the column; screenshot confirms the chevrons are not clipped and the layout is unchanged.
- The shell parent breadcrumb link (`.beacon-page-subtitle a`) and the caption link to Project settings become `inline-flex` boxes at least 24px high via `beacon-parent-link` / `beacon-inline-link`; both stay in text flow and keep their underline/label styling.
- Verification: one-off DOM probe reports zero sub-24px interactive targets on the page; the committed `a11y-tree-audit.js` run against the local acceptance host reports 8/8 OK with `tap-targets<24px: 0` on every page including /settings/workstations; screenshots of the page head and the numeric fields area show no visual regression. UI-COMPOSITION-REFACTOR item checked with this evidence.

## 2026-12-16 — Customer attention feed wave 1 (schema, resolver, staging, feed queries, purge)

- Implemented step 3-4 of the notifications contract §9 for the first event family: a recipient-scoped pointer table `CustomerAttentionItems` (entity + EF configuration + migration `AddCustomerAttentionItems` with the Postgres RLS policy `tenant_project_isolation`), the audience resolver, the transactional stager, the feed query handlers and the 30-day retention purge. No bell, no history view, no broadcast: the pointer stores only source kind/id, event kind, source revision and per-recipient read/dismiss/hide state; content is never copied.
- Audience derivation (§10.1, §8): review-gate sources (ordinary proposals, NeedsReview context drafts) resolve through the same canonical project read boundary the Inbox uses — in current code that includes the inherited org Admin, which the resolver tests pin; governance sources (Proposed Decision/Constraint, governance proposal targets) resolve manager-only through Project/Administer. Disabled accounts and users without membership never enter the audience, so removing access changes the derived audience instead of being ignored.
- Staging happens inside each source mutation's unit of work before its save: proposal creation and conflict marking, RepoPatch apply-conflict, context NeedsReview upserts and history restores, and Proposed Decision/Constraint creation. Idempotency key (source kind, source id, event kind, source revision, recipient) is enforced by a unique index, so a repeated delivery or a re-run of an idempotent create cannot duplicate a pointer.
- Feed queries: list collapses pointers to the newest revision per source slot (§10.2), paginates with an opaque cursor bounded at 50 rows, re-runs each source's own read/action authorization per item and hides stale pointers (source resolved, expired, soft-deleted, access removed) instead of disclosing them; read and dismiss are recipient-scoped and never mutate the source; the unread count counts collapsed unread pointers. The worker cleanup service deletes hidden or dismissed pointers 30 days after they left the active feed (§10.5); project purge removes pointers through the Projects cascade.
- Gates verified: full `ProjectBeacon.Application.Tests` (1579 passed, 3 skipped, 0 failed) including eight new wave-1 tests, and `ProjectBeacon.Worker.Tests` (31 passed) including the purge test. Cross-Org isolation is enforced by the Postgres RLS policy (migration reviewed cold); the Sqlite lane covers the application-level gates. The `IBeaconDb` port grew the new set, so the FinishWorkHandlerTests forwarding fakes and the TenantFilterTests scoped-entity count (40 → 41) follow the model.
- Still open after this wave: the Inbox UI surface and endpoints for the feed (contract §9 step 6), pipeline-form waiting events (family 2), the readiness diagnostic and the reviewer-assignment contract persistence.
- Cold review passes over this wave (four isolated reviews of the schema, the staging/query/worker diff and two fix passes) produced five applied fixes: a full page of stale pointers now still yields a cursor so a cursor-following client reaches older live items; imported NeedsReview drafts and history restores back into Proposed stage their pointer in the same unit of work as the content; `UpsertContextNodeHandler` stages before the content writer's save so source and pointer commit together; an expired Pending proposal is inert in the feed visibility check, the unread count and the purge actionability expression; and the unread count mirrors the feed's audience split per source kind (governance sources require Project/Administer, ordinary sources Project/Read), so a demotion or an access revocation drops the pointer from the badge the same way the list hides it. Each fix carries a regression test; the import test forces a save failure through a SQLite trigger to prove a failed unit of work leaves neither content nor pointer.

## 2026-12-16 — Readiness diagnostic wave 2 (opt-in, sanitized, non-blocking)

- Implemented contract §9 step 5 / §6 / §10.6 as a separate diagnostic surface: `ReadinessChecks` stores one latest sanitized run row per (user, target kind, target id) — status enum, reason code, check version, SHA-256 configuration fingerprint, consent text version and timestamps. No secrets, provider bodies, prompts or raw exceptions are persisted; the row is private to the credential owner and application-filtered by UserId (the account-owned precedent of `AgentProviderConnections`; no RLS needed because no cross-tenant read path exists).
- Runs happen only with an explicit opt-in: the command carries `ConsentConfirmed` plus the consent text version, a mismatch is refused with `ConsentRequired` and stores nothing, and the consent is recorded with the run. Runs are rate-limited per user and target (five-minute cooldown returns the recorded result without re-running), and the diagnostic never gates task creation, editing or chat.
- The first wave evaluates sanitized persisted facts only: provider configuration completeness plus credential presence, and for the project MCP target the enabled server set, the workstation `allowProjectMcpServers` master switch and workstation-reported MCP approvals (`ProjectMcpApprovalFingerprint`). It performs no outbound provider probe, so `Ready` means "configured and locally verified complete", never live reachability; the outbound probe on the credential-owning device stays a follow-up. Staleness is detected by recomputing the configuration fingerprint at read time and presenting a mismatch as `Stale`, so configuration changes invalidate the last-tested state without touching every mutation site.
- Gates: thirteen new application tests (consent refusal, sanitized metadata, missing credential, cooldown, staleness after a config change, account privacy, MCP forbidden / NotConfigured / BlockedByPolicy, plus the cold-review regressions: revoked-access cooldown, single consistent checklist entry after a run, unknown master switch as Unavailable/WorkstationNotReported, and skipped rows for deleted targets) plus the full Application (1604 passed, 3 skipped) and Worker (31 passed) suites; migration `AddReadinessChecks` adds the unique (user, kind, target) index and the (user, tested-at) index. The row is account-owned and deliberately carries no tenant column or project foreign key: the RLS drift guard in `RlsRuntimeRoleTests` requires allow-listed tables to stay out of tenant scope, so the table joins the closed allowlist next to `AgentProviderConnections` and the checklist derives the project reference from the target at read time. A cold review of the wave diff found five defects (cooldown-path authorization, duplicate checklist entry, unique-index race, unknown-vs-off master switch, deleted-target rows); all five are fixed with regression tests, a second cold review of the fix diff gated the merge, and its two follow-ups (race recovery narrowed to the insert branch, vacuous sanitization assertion removed) are included.
- Still open after this wave: the readiness UI surface (opt-in confirmation dialog and checklist with links to the authoritative screens), the outbound credential-owner probe via workstation commands, and the Attention UI ship gate (§9 step 6, §10.9 refresh measurement).

## 2026-12-17 — Customer attention feed wave 3 (family 2: pipeline waiting-form events)

- Implemented contract §10.1 family 2: a pipeline session that enters WaitingForUser with an unanswered form now stages a customer attention pointer for exactly the responders of the form-pinned workstation — the owner of the non-revoked device named in the activity snapshot, still attached to the session's project runtime, holding effective Pipeline/Execute access. The audience resolver and the feed visibility check share one helper so the badge and the list cannot disagree about who is eligible; the resolver re-runs the canonical authorization rather than re-implementing the responder rules.
- Staging happens inside the workstation progress transaction on a NEW transition into WaitingForUser (re-polls of an already waiting session do not restage), with a per-session waiting-cycle counter as the source revision (the highest existing revision for the session plus one), flushed with an explicit SaveChanges because the lane otherwise persists only through guarded ExecuteUpdate calls.
- Feed visibility re-runs the responder rule per item and hides the pointer once the form is answered, the session closes, the project is soft-deleted or the responder binding breaks; the unread count mirrors the list by re-running the same per-item check for pipeline pointers, because the responder rule depends on the activity snapshot and cannot be expressed as a column condition. The worker retention purge treats a pipeline pointer as inert once its session leaves WaitingForUser.
- The workstation progress lane gained one more reviewed IgnoreQueryFilters bypass (resolving the owning org of the exact progress-report project for the staging hook); the tenant-filter allowlist grew two entries for the family-2 helpers and the count entry for the progress lane was reviewed and updated.
- Gates: eight new application tests (staging to the pinned responder, new revision when a waiting cycle's snapshot loses an unanswered form, revoked/unattached responder stages nothing, list and count mirror the responder rule, pointer hidden once answered, plus an end-to-end progress-lane test that pins the transition guard: a new transition stages once and a re-poll of an already waiting session does not restage) plus the full Application (1612 passed, 3 skipped) and Worker (31 passed) suites. The cold review of the wave diff found five findings; the two substantive ones are fixed here: the source revision is now a per-session waiting-cycle counter instead of the snapshot's form count (the total form count can shrink when an unanswered form is dropped, which could silently dedupe a genuinely new waiting cycle), and the progress-lane staging hook now flushes the tracked pointer rows with an explicit SaveChanges before committing — without it the commit silently dropped the pointer, which the new end-to-end guard test caught. The helpers also now require the workstation session id, mirroring the canonical waiting screen and reply path. A second cold review of the fix diff gates the merge.
- Still open after this wave: the Attention UI surface (§9 step 6, gated on the §10.9 refresh measurement), the readiness UI surface, reviewer-assignment contract persistence (§10.8), and the outbound credential-owner readiness probe.

## 2026-12-17 — Human reviewer assignment contract persisted (§10.8)

- Implemented contract §10.8: a human reviewer assignment is now an explicit persisted row, not an implicit right. TaskReviewerAssignments stores one row per (task, reviewer) with the assigner, timestamps and a revocation timestamp; the unique partial index allows only one active row per pair, so a re-assignment after revocation appends a new row instead of mutating history. The migration carries the project-tenant RLS policy 	enant_project_isolation like every other tenant-scoped table (RLS drift guard green).
- Assignment lifecycle handlers (AssignTaskReviewerHandler, RevokeTaskReviewerHandler, ListTaskReviewerAssignmentsHandler): only Owner/Admin holders may assign or revoke; self-assignment is refused; the reviewer must be a current project member; the list is readable by any project reader and returns nothing to outsiders. Both mutations stage their audit event (	ask.reviewer.assigned / 	ask.reviewer.revoked) inside the same unit of work as the row change.
- The verdict gate (PipelineExecutionAuthorization.CanSubmitReviewVerdictAsync) now grants a non-admin Member the Approve/Reopen right only while an active assignment row exists AND the reviewer is still a project member, re-evaluated on every attempt inside the pipeline coordinator; losing membership lapses the right without an explicit revocation. Owner/Admin and task-scoped Review tokens keep their existing paths.
- The task detail permissions DTO gained an optional task id: with it, the Approve/Reopen affordance is resolved through the same per-task gate, so an assigned member sees the controls exactly when the handler would accept their verdict; without it the page-level Owner/Admin fallback is unchanged.
- UI: the task detail page now lists active assigned reviewers and, for Owner/Admin holders, an assign select (project members without an active assignment) and a revoke button per reviewer; five locale resource files gained the new strings.
- Gates: eight new application tests (assign by owner with audit row, member denial, self-assignment and non-member refusal, double-assign refusal, revoke lapse, re-assign after revoke keeps one active row, verdict gate grant/lapse/revoke, permissions DTO task-scoped vs project-level) plus the full Application suite (1620 passed, 3 skipped) and the Web.Tests BUnit lane; the TenantFilterTests scoped-entity count follows the model (41 → 42). The local Web.Tests Http lane (cookie/login/switch/forwarded-headers) requires a Postgres environment and is exercised by CI; it is unchanged by this wave.
- Still open after this wave: the Attention UI surface (§9 step 6, gated on the §10.9 refresh measurement), the readiness UI surface, and the outbound credential-owner readiness probe.
- Cold review of this wave ran as five isolated reads (infrastructure, application+tests, web+docs, then one pass per fix round) and produced six applied fixes: the reviewer panel was wired only into the task-load recovery path (it now loads on the primary path, pinned by a bUnit guard); the reviewer login rides in the list DTO so non-admin readers see names instead of GUIDs; the concurrent-assign save violation is converted into the Result rejection instead of escaping into the Blazor circuit, filtered to confirmed unique conflicts with the generic fallback kept contained (ChatHandlers shape); the panel surfaces a failed reviewer-list fetch as a warning with a retry instead of degrading to a silently empty or stale list, and assign/revoke announce their outcome; the unique-conflict and generic save-failure messages are distinguishable so the regression test pins the classification. Each fix carries its own regression test and its own isolated review pass.

## 2026-12-17 — Attention UI surface (§9 step 6, §10.9)

- Refresh measurement (§5): the shipped Blazor circuit refresh mechanism is per-page bounded polling — Dashboard runs a 5s PeriodicTimer, Chat a 5s safety-net poll, TaskDetail a 4s pipeline poll, ProjectManage 1–5s git-sync polls — and no push or circuit-notification channel exists for customer surfaces. The attention route therefore ships navigation load plus bounded 30s polling; no new SignalR/push channel was introduced merely to refresh the feed.
- New /attention route: the authenticated recipient's active pointers with the unread count chip, a per-item event label, a link into the source screen (Proposal Inbox, Context, Decisions, or the task detail page via the session's resolved task id), recipient-scoped read and dismiss actions that never touch the source record, cursor load-more, manual refresh, and an error state with a diagnostic id when the feed fails to load. Bounded polling refreshes quietly and keeps the last known list on failure instead of degrading to a silently empty feed.
- AttentionItemDto carries an optional TaskId resolved for PipelineSession pointers, bounded by the visible pointers' source ids, so the route links into task detail; the tenant-filter allowlist entry for the query handler grew 2 → 3 with the reviewed rationale.
- Navigation: the desktop drawer and the mobile bottom nav gain an Attention link; no bell or badge is added (§10.9 keeps the prohibition until this surface ships with the read/dismiss model; the pre-existing Inbox badge is unchanged).
- DI: the four attention handlers are registered in AddApplicationHandlers, which both the production host and the bUnit base consume.
- Gates: a new application test pins the TaskId navigation resolution for pipeline pointers; two new bUnit render tests cover the unread count with actions and dismiss removing the pointer from the active feed, plus the empty state. Application suite 1624 passed / 3 skipped; Web.Tests BUnit lane green with only the 30 known environmental Http-lane failures (they require a Postgres environment and are exercised by CI); whitespace format clean.
- Still open after this wave: the readiness UI surface and the outbound credential-owner readiness probe; human-only manual Narrator/NVDA and physical-device chat keyboard passes.

## 2026-12-17 — Readiness UI surface (§9 step 5, §10.6)

- New /readiness route: the explanatory, opt-in diagnostic checklist from contract §6. It lists the caller's own sanitized targets (own provider connections plus the current project's shared MCP configuration), shows the status enum chip, sanitized reason code, tested-at and stale hint per item, links each item into the authoritative configuration screen (provider connections or project settings), and never gates task work.
- Runs happen only through an explicit opt-in confirmation panel that shows what will be contacted (ReadinessConsent prompt text) and the consent version; the command carries ConsentConfirmed + ConsentVersion, so a run without the recorded current-version consent is refused server-side (§10.6). Cancel hides the panel without running.
- Navigation: desktop drawer link in the AI-runtime section, mobile More-menu entry, mobile More active state and shell page title recognize the route; five locale resource files gained the readiness strings.
- DI: EvaluateReadinessQueryHandler and RunReadinessCheckHandler registered in AddApplicationHandlers for concrete injection (the dispatchable scan registers contract interfaces only).
- Gates: two new bUnit render tests (checklist row with status/reason/link and the confirmation-gated run reaching Tested-at; cancel hides the panel) plus the full Web.Tests BUnit lane; Application suite unchanged and green from the previous wave. The outbound credential-owner probe remains a follow-up wave.

## 2026-12-17 — Outbound provider probe (§10.6.1)

- Contract §10.6.1 added to the readiness contract: the outbound provider probe runs only on an enrolled, non-revoked, currently reporting device owned by the credential owner; the server stores ciphertext only and never decrypts or contacts providers itself; the command payload carries sanitized target references only; exactly one bounded request per probe; no response body or header is retained; the readiness row moves to Checking when the command is queued and to the mapped result when the command completes; an incomplete configuration keeps the synchronous persisted-facts path; without an online device the run records Unavailable with WorkstationNotReported.
- Server: new WorkstationCommandKind.ProviderReadinessProbe with a catalog entry (device scope, AtMostOnce), new ReadinessReason values CredentialRejected and ProviderUnreachable, and the opt-in consent version bumped to readiness-optin-v2 with prompt text describing the bounded outbound request. RunReadinessCheckHandler's provider branch computes the fingerprint and applies the cooldown first; a fully configured connection selects the owner's newest non-revoked device, and when it is online (45s heartbeat window) queues the probe and records Checking, otherwise records Unavailable/WorkstationNotReported; an incomplete configuration keeps the synchronous evaluation and queues nothing.
- ReadinessProbeCompletion maps the device's sanitized outcome onto the readiness enums (ok → Ready, authRejected → Failed/CredentialRejected, credentialMissing → Failed/CredentialMissing, rateLimited → Degraded/RateLimited, unreachable or an unparseable report → Unavailable/ProviderUnreachable) and a failed or cancelled command → Unavailable/WorkstationNotReported; it updates the owner's existing row keeping its stored fingerprint and never fabricates a row or fingerprint.
- Daemon: WorkstationReadinessProbe loads the owner's credential from the existing owner-scoped provider-connections endpoint, makes one GET to the provider's model endpoint with a 10s timeout and no retries, classifies 2xx/401/403/429/other into the outcome classes and reports only the outcome plus at most the HTTP status; the exception message and any response body are never carried into the result. Wired into DaemonCommandExecutor as a dedicated branch.
- UI: the readiness checklist gained labels for the two new reason codes in all five locales; the bUnit consent-version assertions follow readiness-optin-v2.
- Gates: new application tests pin the no-device/offline/revoked unavailable path with nothing queued, the synchronous incomplete-config path, the completion outcome mapping theory (including unparseable reports and failed commands) and the ignore-other-kinds guard; the wave-2 sanitized-metadata test now exercises the device-probe path; the command-catalog exhaustiveness test follows 28 → 29 kinds. Eight new Cli probe tests run against a stub control-plane handler (bearer header, outcome classification, transport failure without body retention, missing credential skipping the provider call, invalid payload rejection). Application suite 1636 passed / 3 skipped; the Cli probe lane 8/8 with the suite's known local-only git-publish failure unchanged; Web.Tests BUnit lane green with only the 30 known environmental Http-lane failures; whitespace format clean.
- Still open after this wave: human-only manual Narrator/NVDA and physical-device chat keyboard passes.
- Cold review of the wave diff found five defects (online-device selection shadowed by a never-heartbeated enrolled device under PostgreSQL NULLS-FIRST ordering; a pending probe command with no repair path leaving the row Checking forever; never-run connections rendered Ready from configuration facts; an empty BaseUrl taking the probe path with a misleading reason; an unbounded credential fetch whose timeout cancellation could exit the daemon command loop). All five are fixed with regression tests in a follow-up commit on this branch, and a second isolated cold review of the fixes diff gates the merge.
- The second cold review of the fixes diff found one regression and one pre-existing low. Regression: the new pending-probe expiry could overwrite a newer recorded result — a re-run after the cooldown queues a second probe on another device, the second probe resolves Ready, and the first device's still-pending command expiring afterwards rewrote the row to Unavailable/WorkstationNotReported with no further repair path. At base the same unguarded effect write was reachable only through the stale Running-lease recovery, which requires a claim first; the new pending tier widened the surface, so the diff made the latent overwrite live. Fixed in ReadinessProbeCompletion with a freshness guard: a resolution is suppressed when the row was stamped materially newer than the command's creation (one-minute tolerance, far inside the five-minute cooldown that separates runs for one connection). Two regression tests pin the behavior: the expired pending probe resolves its command but leaves a newer Ready result intact, and it leaves a newer pending run's Checking row undisturbed while that probe is still in flight. The same guard also closes the pre-existing stale Running-lease overwrite of the same shape. Pre-existing low, tracked separately and not fixed inline: CommandRecovery resolves the command with a committed guarded update and applies the readiness effect in a separate statement (CommandRecovery.cs pending and Running tiers); a crash or DB failure between the two leaves the row Checking forever because the terminal command no longer matches any recovery predicate. The shape is identical at base in the Running tier, so fixing it properly (transactional effects or a sweeper) is a command-recovery-wide change rather than part of this wave.

## 2026-12-17 — Wave 7 probe merged and the AuditEvents feed-separation guardrail closes the last Phase 6 item

- PR #601 merged (squash fd796b5f): the outbound credential-owner readiness probe (contract §10.6.1), the last open product item of the audit wave. Three isolated cold-review passes: pass 1 found five defects, all fixed with regression tests; pass 2 on the fixes diff found one regression (the pending-probe expiry could overwrite a newer recorded result — fixed with the ReadinessProbeCompletion freshness guard plus two regression tests; the same guard closes the pre-existing stale Running-lease overwrite) and one pre-existing low (the two-step recovery write can leave the row Checking when a crash lands between the statements — recorded above for separate handling); pass 3 on the guard-fix diff returned zero regressions. CI green on the merged head; Application suite 1645 / 0 failed / 3 skips.
- Closed the last open Phase 6 checklist item (keep transient toast, actionable notification and security/operator AuditEvent separate; do not query raw AuditEvents as a customer feed; no notification bell before a real source exists) by verification plus a source guard. Verified separation: the customer attention surface is the CustomerAttentionItems source-reference feed with read/dismiss on /attention and no bell or badge (MainLayout records the contract 10.9 constraint); the Proposal Inbox badge counts real proposal/decision/constraint/review sources through InboxSummary; readiness is a separate opt-in diagnostic; toasts are non-persistent UX feedback; AuditEvents are append-only (database trigger) and RLS-isolated and are read in production only through two reviewed sites — the operator-only EfAuditReader behind the control-host /v1/admin/audit endpoints (RequireHuman, operator AuditRead/AuditExport permissions) and the bootstrap denied-event idempotency check.
- Added docs/audit-events-read-sites.allowlist and AuditEventsReadSiteAllowlistTests: every production access of the AuditEvents port — a read chain, a captured set (`var set = db.AuditEvents`), a DbSet passed as an argument, or a `Set<AuditEvent>()` source — must be an explicit reviewed allowlist entry with a rationale; append-only Add/AddRange/AddAsync write chains are not read sites. The cold review of this diff demonstrated two fail-open vectors in the first guard version (intermediate-variable reads invisible to the chained regex; ProjectBeacon.OpsAgent ships in the solution but was absent from the scanned project list); the hardened guard pins member access on the property, scans all shipped solution projects, and was re-verified with temporary probe files: both demonstrated vectors now fail the suite listing the exact paths, an AddRange write does not, and the pinned site counts are unchanged. Raw SQL and reflection are not machine-detectable and stay manual-review vectors recorded in the manifest header. The sibling IgnoreQueryFiltersAllowlistTests scans the same original seven-project list and shares the OpsAgent gap for IgnoreQueryFilters() calls (0 references there today) — recorded as a follow-up, out of scope for this item. Application suite 1646 / 0 failed / 3 skips with the guard.
- Third review round on the guardrail caught two more issues, both fixed on this branch: (a) the drift assertion pinning the project list to the solution failed deterministically on the authoritative Linux CI lane — the solution carries Windows backslash paths and Unix `Path.GetFileNameWithoutExtension` does not strip them, so every production project was reported missing while the Windows lane stayed green; fixed by normalizing separators before extraction, and re-verified by running the exact parse pipeline in an Ubuntu 24.04 container (9 clean names, zero drift). (b) ProjectBeacon.DockerLogProxy ships in the Docker image (published at Dockerfile line 30) but was absent from both the solution and the scanned list, so the sln-anchored drift test could not see it; it is now in the solution and the scanned list (format-clean, full-solution build green), closing the shipped-but-unscanned blind spot rather than recording it as an exclusion. The scanned list is now 9 projects and the drift assertion fails on any future divergence in either direction. Application suite 1647 / 0 failed / 3 skips with the guard.

## 2026-12-17 — IgnoreQueryFilters tenant-bypass guard extended to all nine shipped projects with a drift assertion

- Closed the follow-up recorded in the AuditEvents guardrail entry: `IgnoreQueryFiltersAllowlistTests` now scans all nine shipped solution projects (`ProjectBeacon.OpsAgent` and `ProjectBeacon.DockerLogProxy` join the original seven). Both projects carry 0 bypass calls today, so no new manifest entries were needed; the existing 61 reviewed sites in `docs/ignore-query-filters.allowlist` are unchanged.
- Added the same drift assertion proven on the AuditEvents guard: the scanned project list is compared against the non-test projects of `ProjectBeacon.sln` in both directions, with backslash-to-slash normalization so the parse is platform-stable on the Linux CI lane. Reflection and .razor sources remain manual-review vectors, recorded in the manifest header.
- Verified with temporary probe files: an `IgnoreQueryFilters()` call in each newly scanned project fails the suite listing the exact path; after probe removal the guard class is 2/2 green. Application suite 1648 / 0 failed / 3 skips.
- The cold review of this diff returned zero regressions but flagged one latent coverage gap: the drift assertion identifies projects by csproj file name while the scan identified them by the first path segment of the file, so a project placed under a subdirectory (e.g. `src/` or `tools/`) would never match the scan filter and both tests could stay green while its bypasses went unscanned. The scan now derives coverage from the solution's own production project directories — the same predicate as the drift assertion — and probe re-verification confirms an `IgnoreQueryFilters()` call in a newly scanned project still fails the suite with the exact path. Application suite 1648 / 0 failed / 3 skips.
- The second review pass on the alignment fix returned zero regressions: predicate equivalence was verified by simulation (both filters scan an identical 781-file set, symmetric difference 0), the trailing-slash prefix correctly excludes same-name `.Tests` siblings, and the unchanged drift test stays fail-closed. Two latent conditional notes are recorded, neither reachable in the current flat layout: (a) the sln-to-coverage mapping would silently drop a root-level csproj or a `.\`-prefixed solution path — shapes the `dotnet sln` tooling does not emit; (b) the sibling AuditEventsReadSiteAllowlistTests still uses the old first-path-segment predicate, so the nested-layout coverage gap fixed here remains there for new read sites; aligning its predicate to the same solution-derived-directory predicate is an optional follow-up.

## 2026-12-17 — Command recovery commits the transition and its completion effects atomically

- Closed the pre-existing follow-up recorded in the readiness wave: `CommandRecovery.RecoverAsync` applied the terminal command-row transition (`ExecuteUpdateAsync`) and the completion effects (`CommandCompletions.ApplyAsync`, which resolve eval/review/chat/pipeline/readiness state) as two separate commits, so a crash between the statements could leave a Failed command row with dangling dependent state — for example a readiness row stuck in Checking — that no later tick would repair, because the row was no longer a stale-Running candidate.
- The transition and effects now run inside a single transaction using the codebase's `CreateExecutionStrategy` + `BeginTransactionAsync` pattern — the same shape as the live `CompleteCommandHandler` path, which was already transactional. A crash mid-tick rolls the whole recovery back; the next Worker tick re-applies the same guarded transitions, which re-verify the full stale predicate in the same statement, so concurrent ticks still mutate a row at most once. Queue dispatch stays after the commit so effects are durable before the pipeline advances.
- The internal `RecoverAsync` overload accepts an optional effects list for test injection; the public surface is unchanged. A new regression test injects a throwing completion effect: the terminal transition rolls back with it, the row stays stale-Running, and the next recovery pass without the injected failure resolves it. The other recovery tests pass unchanged; Application suite 1650 / 0 failed / 3 skips.
- The cold review of this diff confirmed the atomicity mechanism (all ten effects write through the same injected db, the strategy wraps the whole transaction, a retried tick clears the change tracker and the pipeline-session set, at-most-once is preserved by the guarded transitions, and the public surface is unchanged) and surfaced one behavior change to record: whole-tick atomicity couples the tick's candidates, so one deterministically failing completion effect — an effect-code bug or corrupted dependent data, e.g. a malformed stored ConfigFingerprint reaching `ReadinessCheck.RecordRun` — rolls back the entire tick and leaves every other stale command unrecovered until the cause is fixed out-of-band. This is the deliberate trade-off of one-transaction-per-tick: it converts the pre-existing silent dangling-state failure into a loud, logged stall that self-heals once the cause is fixed. Per-row transactions with per-row failure isolation would bound the blast radius to the failing row, but they require distinguishing transient from permanent failures inside the retry strategy, so that is recorded as a follow-up rather than folded into this change. A characterization test now pins the coupling: with a throwing effect on one candidate every candidate in the tick stays Running, and all recover on the next pass once the failure is gone.
- The same review recorded a pre-existing gap this diff does not change and that the live `CompleteCommandHandler` path shares: if the post-commit queue-advance dispatch throws, nothing retries it and no periodic watchdog re-advances a stalled Actor queue, so the queue stalls until an unrelated event calls the dispatcher. That is a Worker-level concern and out of scope here.

## 2026-12-17 — CLI test log-sink race hardened after the #604 Linux-lane failure

- The CI run on the #604 merge head failed on the authoritative Linux lane: `NativeAgentRuntimeTests.ExplorerPlanModeRetriesContextOverflowAfterCompactionAndStillReportsSubtask` threw `InvalidOperationException: Collection was modified` while its assertions enumerated the runtime log sink. The #604 diff touches only the Application layer, so the race is pre-existing and structural, surfaced by Linux runner timing: the turn coordinator emits its `native metrics turn=` entry after `FinalizeTurnAsync` has flipped the turn status to ended and written the end delta that releases the test's stream wait, so the runtime can append to its log callback while the test enumerates a plain `List<string>`.
- Both runtime log sinks in `NativeAgentRuntimeTests` (the compaction-retry test and `NativeRuntimeReusesRepeatedReadOnlyCallsAndContinuesToFinalAnswer`, the same latent shape) now use `ConcurrentQueue<string>` with `.Enqueue` — the pattern the file already uses for diagnostic logs. Queue enumeration is a safe snapshot that never throws on concurrent adds. The assertion semantics are unchanged: every asserted entry (tool-cache hit, context-length retry, per-step usage) is emitted during the turn before finalization, and the only post-ended entry (the metrics line) matches none of the asserted predicates.
- The cold review of the race fix returned zero regressions and verified the mechanism in product code (the end delta is the last statement of `FinalizeTurnAsync`; `DisposeAsync` awaits the turn task, so no enqueue survives teardown; the file's other four `List<string>` sites are stream collectors written only on the awaited stream task). It also found one pre-existing vacuous assertion adjacent to the fix: `DoesNotContain(logs, "was not advertised")` can never fail, because that string is only ever produced as a tool-result string in `NativeAgentToolExecutor` — it reaches the transcript, and no harness log call site can emit it.
- The vacuous guard was replaced in a separate commit with a transcript-based check: no runtime part with `Kind == "tool"` may carry a `ToolResult` containing "was not advertised" — the same surface the sibling `NativeRuntimeRejectsMcpToolThatWasNotAdvertised` test asserts. The second isolated review of the fix diff returned zero findings and traced that the predicate has teeth: the tool coordinator appends a tool part for every executed call including rejected ones, tool parts are appended before the end delta so the snapshot cannot miss a late violation, and the transcript-messages path stays guarded by the provider-side `SawWasNotAdvertised` check.
- Verification: both targeted tests green locally, including 40 consecutive runs of the compaction test during review; the full `Cli.Tests` suite (GPU lane excluded) reports 929 total with the single documented environment-dependent failure `AgentTaskGitOperationsTests.GitPublish_RefusesLocalOriginWithoutPushingTaskBranch` that fails identically on this ru-RU host without the change (recorded 2026-12-16). CI on the exact head is the gate for the Linux lane.

## 2026-12-17 — Plan §5.5 creation rows synced with the merged multi-Org selector

- The §5.5 "Project creation" and "Organization creation" rows still described the pre-#401 state ("PARTIAL — multi-Org selector gap", "A selector for another Org the same actor administers is not present") although PR #401 merged the bounded administrable-Org selector on 2026-12-09 (`93b4470f`, RLS follow-up `279a05cc`) and §6.9 records the closure. Both rows now state the merged state with the PR references: the wizard enumerates active Orgs where the actor is Owner/Admin through the bounded `ListAdministrableOrgs` discovery, defaults to the current managed Org, and `CreateProjectHandler` re-validates the selected OrgId before creating the Project. New-Org onboarding stays a separate checkbox path, and the InviteOnly deployment constraint is unchanged. No code, schema or permission changes are included.

## 2026-12-17 — AuditEvents guard aligned to solution-derived scan coverage, with a loud coverage assertion

- Closed the optional follow-up recorded in the #603 review: `AuditEventsReadSiteAllowlistTests` identified scanned files by the first path segment of their relative path, while the sibling `IgnoreQueryFiltersAllowlistTests` derives coverage from the solution's own production project directories. In a nested layout the first-segment predicate would never match a moved project, so both guard tests could stay green while its read sites went unscanned. The AuditEvents scan now uses the same solution-derived directory predicate; equivalence in the current flat layout was verified by simulation (identical 781-file set, symmetric difference 0; the trailing-slash prefixes exclude same-name `.Tests` siblings).
- The cold review of the alignment diff found one low-severity regression: the solution-derived prefixes match ordinally against on-disk paths, so a solution entry whose csproj directory case differs from the on-disk folder silently drops that project from the scan, and the name-only drift test cannot see it. Reproduced live in both directions: a case-mangled sln entry plus an `AuditEvents` read site in the dropped project passed the guard clean, while the same read site fails the allowlist assertion with the exact path when the sln is intact.
- The regression is fixed with a fail-closed coverage assertion: `EverySolutionProductionDir_ContributesScannedSources` fails, naming the directory, when any solution production directory contributes no scanned source file. The check uses the same ordinal prefix matching as the scan itself, because a case-insensitive filesystem check would not see the divergence on Windows. Verified: the guard classes are 6/6 green on the clean tree; a corrupted-sln probe fails both coverage assertions naming the mangled directory; the control run after restoration is green.
- The sibling `IgnoreQueryFiltersAllowlistTests` carries the identical predicate and the identical latent trigger (pre-existing since #603, not introduced by the alignment); the same coverage assertion was added in a separate commit so the mirrored guards stay behaviorally identical. The second isolated review of the two coverage commits returned zero regressions and re-recorded the latent root-level csproj note already recorded in the #603 entry: `ReadSolutionProductionDirs` filters out csproj entries with an empty directory, so a root-level production project would be unscanned by both guards while every test passes. The `dotnet sln` tooling does not emit that shape and the current solution has none; it stays unfixed and would need a guard-side predicate change if it ever becomes reachable.

## 2026-12-17 — Operations drill wave: migration lifecycle, purge rehearsal, Trash/Restore acceptance (local subset)

- Scope: the local subset of the Control Plane operational drills was chosen (migration forward/rollback + purge rehearsal on a disposable database + Trash/Restore browser acceptance), without VPS access; the VPS-dependent items stay pending and are tracked in the new `docs/operations-readiness-checklist.md`.
- Drill 1 (migration lifecycle) GREEN on a disposable postgres:16 container: a fresh database applied all 85 migrations with no model drift; a two-step rollback removed `ReadinessChecks` and `TaskReviewerAssignments` together with their RLS policies; forward re-apply and an upgrade path from the September schema (16 history rows) both reached an identical final state; Web startup bootstrapped the `beacon_app` role non-superuser and non-BYPASSRLS with table grants.
- Drill 3 (Trash/Restore acceptance) GREEN 7/7 with the new Playwright script `tests/playwright/acceptance/trash-restore-matrix.js`: cookie login; the wizard's administrable-Org selector (#401) lists the seeded Drill Org; project creation; delete to Trash with a 30-day deadline; Trash row carrying the Organization column; restore to Trash (0); re-delete leaving the purge-drill input. The script needed several iterations against real DOM/UX facts: the wizard routes through `/project/switch?projectId=` and lands on `/board`; the settings list offers Delete only for non-current projects (the current one deletes via `project-settings-delete-project`); the MudBlazor panel header class is `mud-expand-panel-header`; dialog action buttons need a settle wait after the opening animation or the click is swallowed.
- The drill found a real defect: `CreateProjectHandler` opened its entitlement-capacity transaction (`BeginTransactionAsync` + the organization advisory lock) outside the EF execution strategy, so under the production Npgsql options (`EnableRetryOnFailure`) the retrying strategy rejected the user-initiated transaction and every project creation on PostgreSQL failed deterministically in the wizard. Introduced by #401 (`93b4470f`).
- The fix wraps the whole capacity section — transaction, advisory lock, quota evaluation, project/member/label/audit writes, the content-version save, and the commit — in `authDb.Database.CreateExecutionStrategy().ExecuteAsync`, capturing failures into a local `Result<ProjectDto>?` returned after the strategy; the lock is still held until commit and every failure message and code is unchanged, matching the already-wrapped ClaimTaskHandler and Worker purge shape.
- Regression test `ExecutionStrategyPostgresTests.CreateProject_CapacityTransactionPath_Succeeds_UnderRetryOptions` (Testcontainers Postgres, same fixture and serial collection as the other strategy tests): seeds user + Org + Owner membership, creates the unmapped `OrganizationEntitlements` table with the migration DDL (the fixture schema comes from EnsureCreated and the entity is not in the model; RLS omitted because the fixture carries no policies), grants it to the runtime role, seeds one active `core` grant (project creation requires an effective entitlement — `EvaluateAsync` reports `entitlement_missing` otherwise), then runs `CreateProjectHandler` under the production retry options and asserts success plus the stored row. Class 5/5 green.
- Drill 2 (purge rehearsal) GREEN: the trashed project's `PurgeAtUtc` was moved into the past and the Worker's first cleanup tick logged "Permanently purged 1 projects after their 30-day recovery window"; the full FK-safe delete order ran with the four pre-delete guards (active workstation commands, live pipeline sessions, streaming chat, external context refs); Org, User and OrgMembers were retained.
- Provisioning observation: an Org needs an active operator grant containing the `core` feature to create projects; the drill seeds the grant via SQL as a simulation of operator provisioning during the SaaS alpha (Org creation itself remains operator-only outside Testing by design).
- Observation (recurrence, pre-existing): `ObjectDisposedException (IServiceProvider)` from `MainLayout.BindShell` into `GetCurrentProjectHandler` and from `ChatDock.ReloadWaitingTasks` during post-login render and background reloads; contained by UiNotificationService and the ChatDock retry with page recovery observed, recurred in every drill run; recorded as a separate investigation item.
- Observation (drill environment): the Worker instance reported `Hosting environment: Production` despite `ASPNETCORE_ENVIRONMENT=Development`, and its `StaleCommandRecoveryService` tick requires `DATA_PROTECTION_KEY` outside Development; the cleanup service is not environment-gated and ran normally. Not a product defect.
- Execution-strategy audit follow-up: 41 wrap sites against ~60 `BeginTransactionAsync` sites; unwrapped candidates recorded in the checklist — OperatorRoleAdminService, the LoginHandlers registration path, TotpHandlers, BillingInvoiceAdminService, BillingPlanAdminService, InviteHandlers, OrgMemberHandlers, ProjectMemberHandlers, PipelineControlHandlers, TaskWorkspaceHandlers (uncertain). Only CreateProjectHandler was reached by this wave; the rest need the same audit before being trusted under the retrying strategy.
- The checklist document `docs/operations-readiness-checklist.md` was created with the drill evidence, the VPS-pending items and the recorded observations.
- The isolated cold review of this wave's diff returned one high-severity lead mid-run: the retried delegate commits the project row on `writeDb` (a separate connection from `authDb`) before the capacity transaction commits on `authDb`, so a transient failure between the two commits re-enters the delegate and inserts a second project — a doubled reservation, doubled capacity consumption and duplicate audit events. Before the diff, creation on PostgreSQL always threw (the retry path did not exist), so the window is introduced by the fix, not pre-existing.
- The guard makes the insert at-most-once across strategy retries: a closure flag is set immediately after a successful content save, and a re-entered delegate that sees the flag returns the already-committed reservation instead of minting a second row. The residual window — the server commits the save while the client throws before the flag is set (ambiguous commit) — stays inherent to retry-on-commit designs repo-wide (the Worker purge and ClaimTask share the shape) and would need a DB-level idempotency key to close; it is recorded rather than fixed here.
- The test factory's fail-once flag moved from per-context to per-factory: handlers that open a fresh write context per strategy attempt would otherwise fail every attempt instead of exactly the first save. The new regression test `CreateProject_TransientSaveFailureBeforeCommit_Retries_WithoutDuplicateProject` asserts exactly one project row (and the returned id) after a transient pre-commit save failure under the production retry options. Strategy class 6/6 green; Application suite 1652 / 0 failed / 3 skips.
- The first isolated cold review's final report carried three findings. (1) Regression, racy, unfixed by the guard: a retried attempt reused `authDb`'s dropped connection, whose RLS tenant GUCs the connection interceptor resets from the empty ambient scope on reopen; the re-entered capacity count then ran under FORCE RLS with an empty org GUC, read zero and silently bypassed the project limit. (2) Deterministic test gap: the retry regression test injects the failure before anything reaches the server, so the `savedProject` guard's re-entry branch never executes — deleting the guard would still pass that test. (3) Regression, racy, fixed in the working tree and kept for record: the pre-guard diff re-executed the committed project write on retry and could leave a duplicate or orphan project.
- Finding 1 is fixed here: the capacity transaction, advisory lock, count and commit now run on a fresh context created inside the strategy delegate per attempt (`capWindow`/`capDb` through `IBeaconDbFactory`), so every re-entered attempt gets a connection whose RLS GUCs are applied at `CreateDbContext` time; `authDb` remains for the pre-strategy org-membership check only. Strategy class 6/6 and AuditInstrumentation 10/10 green after the change.
- Finding 2 is recorded as a verification gap, not fixed here: the guard's re-entry branch reads correct on inspection (it returns before `BeginTransactionAsync`, so no orphan transaction, and the per-attempt `await using` releases the failed attempt's lock) but injecting a failure between the save commit and the capacity commit needs connection-level fault injection the test factory cannot express. The residual ambiguous-commit window — the server commits the save while the client throws before the flag is set — is inherent to retry-on-commit designs repo-wide (the Worker purge and ClaimTask share the shape); closing it and the unverified branch together needs a DB-level idempotency key on the project write. Recorded as a follow-up in the operations-readiness checklist.
- Finding 3 is closed by the `savedProject` at-most-once guard landed earlier in this wave; the retry regression test exercises the pre-commit retry path (single project row under the production retry options), and the guard branch itself stays inspection-verified per the finding-2 note.
- The final isolated cold review of the wave diff found no high- or medium-severity regressions. It verified by tracing: every exit path unwinds the `await using` locals (lock released, capacity transaction rolled back); exactly one of `capacityFailure` / `created` is set on normal completion and every failure assignment returns immediately, so no stale failure can coexist with a later success across retries; the `savedProject` re-entry branch is safe because the capacity transaction carries only reads plus the advisory lock; a fresh capacity context per attempt re-applies the organization RLS GUCs; the xact-scoped advisory lock spans count-save-commit while `EvaluateAsync` takes no org lock, so there is no self-deadlock; the cancellation token is honoured on every slow path; and the test wiring genuinely exercises the capacity path (ContentWriter registered, seeded Active `core` grant satisfies the evaluator).
- One low-severity coverage finding was dispositioned by rewording: the retry regression test's injected failure lands before anything reaches the server, so the test verifies the pre-commit retry path (fresh per-attempt contexts, rolled-back first attempt, single project row) and not the guard's re-entry branch. Its comment now says exactly that. Execution-level closure of the guard branch and of the residual ambiguous-commit window needs a DB-level idempotency key on the project write; that follow-up stays recorded in the checklist.
- The same review recorded two fail-loud fragilities in the Playwright drill script (trash-count assertions assume the drill Org's Trash is otherwise empty; step 6 assumes the restored project is not the shell's current project). Both surface as RED, never as a silent pass; the assumptions are now documented in the script header.
- The reviewer also considered and rejected, for the record: duplicate-on-lost-commit-response retry (multi-condition; realistic sub-cases end in a loud failure or an orphaned row charged against quota by the recount; the guard adds coverage without widening the window), mid-attempt connection drop during the count (the failure escapes to the outer strategy which re-enters with a fresh capacity context), and the test factory's unlocked check-then-set fail flag (the test flow is strictly sequential).
- Investigation of the recurring `ObjectDisposedException (IServiceProvider)` in the Blazor circuits (MainLayout.BindShell and ChatDock.ReloadWaitingTasks), recorded from the drill logs, is closed as investigated and contained. Two fresh reproductions against the current build (slow navigation login-dashboard-board-settings, and fast navigation with circuit replacement at 400ms intervals) produced zero `fail:` lines, zero ChatDock warnings, zero error snackbars and zero error-boundary fallbacks; the containment paths (LoggingErrorBoundary log-only, ChatDock retry) hold. The earlier drill observations are attributed to stale-instance overlap during the drill's Web restarts (an old instance kept listening on the drill port while a new one was started), which is consistent with the port conflict observed when restarting the drill Web afterwards; that attribution stays a hypothesis, not a proven cause. No code change in this wave: the containment is correct, and the exception shape (background or initialization continuations resolving scoped services after circuit disposal) is inherent to Blazor circuit lifetimes and already contained.
- Readiness audit follow-up (unwrapped transaction sites): the highest-exposure user-initiated sites now run inside the execution strategy — billing invoice issue/mark-paid/void-uncollectible, billing plan save, operator-role assign/remove, operator TOTP recovery-code rotate/recover, registration (fresh write context per attempt; a commit-ambiguous retry collides on the user primary key instead of minting a second account), and entitlement grant (the id is minted once outside the retried section, so a retry's re-insert collides on the primary key and rolls back). All follow the MilestoneMutationCoordinator idiom (ChangeTracker.Clear per attempt); state-guarded sites keep their existing idempotent early returns on retry.
- Remaining unwrapped user-initiated transaction sites, recorded for the next wave in priority order: EfOrganizationAdminService CreateAsync (mints Org + invite token before the transaction — needs the registration-style discipline), InviteOwnerAsync, RevokeInviteAsync, ChangeMemberRoleAsync, SetAccountDisabledAsync, SetLifecycleStatusAsync; InviteHandlers CreateOrgInvite/CreateProjectInvite (keep the email send outside the delegate) and AcceptInvite org/project branches; OrgMemberHandlers ChangeOrgMemberRole/RemoveOrgMember; ProjectMemberHandlers Add/ChangeRole/Remove; PostgresEntitlementService RevokeAsync and ConvertAlphaToProductionAsync (the latter is already retry-safe via its idempotency-key replay check); EfOrganizationDataExportService ExportAsync (read-only snapshot plus one audit event). None of these needs the two-context pattern; all are single-context wraps.
- RlsRuntimeRoleTests hygiene: the soft-delete retention test now deletes its retained project/task/release in an unscoped window after asserting bounded-scope visibility. Without this the exact-count unscoped raw-SQL test failed whenever the retention test ran first (class shares one database across serial cases). Class rerun green 27/27 on the final tree.
- Cold review of the transaction-wrap wave found three commit-ambiguity hazards, all fixed in this wave. The trigger for all three is the same: the first attempt's COMMIT applies server-side while the client observes a transient failure, and the strategy re-enters against already-committed state; the sequences are deterministic given that trigger, and verification would need fault injection (a connection drop after COMMIT reaches the server), which no existing test harness provides — the fixes are inspection-verified like the #608 guard branch.
- BillingInvoiceAdminService.IssueAsync (high): the invoice id was minted inside the retried section, so a commit-ambiguous retry could issue a second invoice with a second ledger entry for one call. The id is now minted once outside the delegate; a retry re-inserts the same primary key, collides loudly, and rolls back, matching the registration and entitlement-grant discipline. The invoice number still comes from nextval per attempt, so a rolled-back attempt can burn one PB-series number; the gap is accepted and documented at the site (numbers are financial identifiers, not contiguous counters).
- RecoverOperatorTotpHandler (medium-high): after a commit-ambiguous success the retry saw TotpEnabled=false and reported "Recovery code is invalid or has already been used" while the recovery had actually succeeded, and skipped session invalidation (stale sessions up to the 30s cache TTL). A maybeCommitted flag set right before the commit now lets the re-entry recognize this request's already-committed success, invalidate sessions, and report Ok.
- OperatorRoleAdminService (low-medium): the same shape in AssignAsync (early Ok skipped session invalidation) and RemoveAsync (a Conflict failure reported after the removal had actually succeeded). The same maybeCommitted discipline now finishes the post-commit contract on re-entry.
- Verified clean by the same review: MarkPaid/Transition idempotent re-read plus guarded UPDATE; TOTP rotate consistency (DB hashes and the returned DTO both from the final attempt; only a duplicate audit row); plan save end state; entitlement grant and registration PK guards; and the RlsRuntimeRoleTests cleanup being order-independent.
- Tests after the fixes: OperatorRoleAdminServiceTests 3/3, TotpHandlerKeyTests 12/12, RlsRuntimeRoleTests 27/27 (billing invoice lifecycle) all green.
- The cold review of the commit-ambiguity fixes confirmed the guard logic in the three maybeCommitted handlers (session invalidation, audit staging, closure semantics, locks, cancellation, TOTP short-circuit order) and found one remaining shape in IssueAsync: relying on the primary-key collision alone converts the committed-success case into a caller-visible PostgresException (23505 is not transient for Npgsql, so the strategy rethrows), and a client retry would then duplicate the invoice across two requests. Fixed here: IssueAsync now carries the same maybeCommitted flag, and the re-entered delegate first looks up the invoice by its stable id and returns the committed row instead of re-inserting. The review also recorded a low-severity interleaving note on all maybeCommitted guards — they cannot distinguish "my commit applied" from "a concurrent actor committed an identical change while my commit rolled back"; the end state still matches the request and the invalidation is idempotent, so the residual harm is audit attribution only.

## 2026-12-18 — v0.8.0.1 released; zero-warnings batch 1 merged; local debug DB crash closed as environmental

- The v0.8.0.0 release (tag on #611, `c92479ca`) was blocked by the fail-closed Trivy gate: 8 HIGH findings on `/usr/bin/pebble`, a Go binary shipped by the Ubuntu 26.04 runtime base that no apt package owns, the image never invokes it (entrypoint is `dotnet ProjectBeacon.Web.dll`) and `apt-get upgrade` cannot patch it (golang.org/x/net v0.62.0 and Go stdlib 1.27.4 CVEs; verified against the actual Trivy scan artifact — exactly the 8 findings, no other target carries them). The v0.8.0.1 patch (#612, merged `c1650323`) removes the binary in the runtime stage (`RUN rm -f /usr/bin/pebble`) and bumps Version/InformationalVersion to 0.8.0.1. CI green on main, tag pushed on the merge commit; the release run finished green end-to-end — tests, image, scan (the gate that blocked), client archives, deploy — and GitHub Release v0.8.0.1 published with the five client archives plus SHA256SUMS at 07:35 UTC.
- Zero-warnings batch 1 (#613, merged `610899ea`): duplicate `using` directives removed in API.Tests and Web.Tests (CS0105); the runtime-excluded `Microsoft.Build.Framework`/`Microsoft.Build.Utilities.Core`/`Microsoft.NET.StringTools` package references dropped from Application.csproj (they flow transitively through the retained `Microsoft.Build.Tasks.Core` reference; full solution builds clean); `[EnumeratorCancellation]` added to the `IAsyncEnumerable` test doubles in DaemonChatSessionTests; the unused `abortHandled` constructor parameter removed from the ControlLaneApi test double; ChatDock's never-assigned `_effort` field removed (the send path passes `null` — the same value the field always held); `NativeServiceManager.PersistRegistry` serializes the `Id` property instead of capturing the primary-constructor parameter (the property is initialized from it and never reassigned — identical value, no closure); MudTabs `PanelClass` → `TabPanelsClass` in Context/ProjectManage/Settings/Workstations (MUD0002: `PanelClass` was removed in MudBlazor 9, so the attribute was illegal and styled nothing — `TabPanelsClass` takes the same value and styles the wrapper around all panels, so the intended `pa-4` padding now actually renders); the stale duplicate `ChatUsage` resx entries removed from ru/de/ja/zh (each culture carried two entries — a stale single-word translation and the current `Токены/Tokens/トークン/令牌: {0} · {1}` form matching the neutral `{0} tokens · {1}` used by the ChatPane usage meter; the stale duplicate is removed, the current entry and the neutral resource are unchanged, and `L["ChatUsage"]` keeps rendering).
- Batch 1 verification: full solution build 0 errors; local DaemonChatSessionTests 14/14, DaemonCommandLoopTests 9/9, LocalizationParityTests 3/3, LocalizationTests 19/19, TenantIsolationMiddlewareTests 41/41 green; the API HTTP test class needs a live Postgres unavailable in the local environment and its only change is the compile-verified duplicate-using removal; CI green on the exact head. The remaining warning families (BL0013 auth-state subscriptions, xUnit1051, …) stay for later batches.
- The local debug DB startup crash observed during the audit day is closed as environmental: the debug Web instance resolved the default `127.0.0.1:5432` while the shared `beacon-postgres` listens on 5433 (the fleetcore-dev stack keeps 5432); with the connection string overridden to 5433 the instance starts cleanly (migrations applied, listening on 5083). No code change.
- Five current tasks state: release — closed (v0.8.0.1 published and deployed); snapshot — closed (committed with #611); local debug DB crash — closed (environmental, above); 0-warnings — in progress (batch 1 merged; later batches remain); refactoring wave — not started.

## 2026-12-18 — Production incident: v0.8.0.1 deployed blank pages and mis-assembled services; hotfixed in place, deploy gates hardened

- The v0.8.0.1 deploy (image `ghcr.io/vitalykl/projectbeacon-web@sha256:ed0e41e4ac31…`, rollout ~08:37 server time) passed every gate — CI tests, image build, Trivy scan, release run, and `upgrade.sh`'s health gate — yet both customer hosts (`projectbeacon.tech`, `control.projectbeacon.tech`) rendered blank pages: the HTML and all app/package assets served 200, but `/_framework/blazor.web.js` 404'd from Kestrel because the image's `/app/wwwroot/_framework` directory does not exist. A local `dotnet publish -c Release` of the same tree produces the twelve framework scripts and forty `_framework` entries in `ProjectBeacon.Web.staticwebassets.endpoints.json`; the container's manifest carries zero — the in-image publish resolved no framework static web assets at all, while NuGet package assets (`_content/MudBlazor…`) published fine. Root cause is NOT yet identified (leading hypotheses: the `sdk:11.0` image's SDK patch differing from local 11.0.101 under `rollForward: latestPatch`, or the restore-with-csproj-only + `--no-restore` interaction); reproducing it needs a local Docker build. This was the first .NET 11 deploy to production (previous images were .NET 9.0.23; the v0.8.0.0 release never shipped because the Trivy gate blocked it).
- A second, older latent bug surfaced in the same incident: the image carries `ENTRYPOINT ["dotnet","ProjectBeacon.Web.dll"]` (added 2026-09-18, `1b865d34`), and Docker APPENDS a compose `command:` to the entrypoint rather than replacing it. The worker/ops-agent/docker-log-proxy services only set `command:`, so they ran the WEB app with stray arguments instead of their own assemblies — PID 1 of the worker container was literally `dotnet ProjectBeacon.Web.dll dotnet /app/worker/ProjectBeacon.Worker.dll`. On the old image this went unnoticed (the Web app started and idled; the ops containers carried no DB env and the old startup path tolerated that), but the new image's fail-closed startup validation (`Set ConnectionStrings:Default with an app-role password…`, `PostgresConnection.Resolve`) made ops-agent and docker-log-proxy crash-loop with exit 139, and the worker silently ran Web — its background processing (expired-records purge, pipeline dispatch, stale-command recovery) was dead. The trap has been live since the December 1 compose state at the latest.
- Recovery was an in-place hotfix, not a rebuild or rollback (the deploy's migrate pass had already brought the database to the 16.12 schema — 85 migrations — and the old .NET 9 images predate the fail-closed app-role startup validation and the latest migrations, so a rollback carried schema/credential compatibility risk without a drill): (1) the twelve `_framework` scripts from the publish-verified local Release build (SDK 11.0.101; container runtime is 11.0.1 — same major.minor, protocol-compatible) were placed under `/opt/beacon/deploy/compose/fix/_framework` and bind-mounted read-only into web and control-plane (both containers run read-only rootfs, so `docker cp` was not an option; the container manifest references no `_framework` entries, so the mount is served by plain static files with no manifest mismatch); (2) the three service definitions switched from `command:` to `entrypoint:` overrides; (3) the stale `FORWARDEDHEADERS__KNOWNNETWORKS__0` keys were synced to `KNOWNIPNETWORKS` (renamed in the .NET 10 migration `5dd1afd1`; `ForwardedHeadersOptionsFactory` still reads the legacy key, so behavior is unchanged); (4) services recreated and verified: PID 1 runs the correct assemblies, `blazor.web.js` serves 200 (247354 bytes) on both hosts, the landing page, login page and interactive Blazor navigation render in a real browser, the control host's operator login page renders, the worker executes its pipeline-recovery queries, and ops-agent/docker-log-proxy stay up. `upgrade.sh` does not sync the compose from the repo, so the hotfix survives future deploys; the repo copy was updated to the same canonical state.
- Repo hardening in this change: the deploy compose carries the entrypoint overrides and the `_framework` mount with incident comments; `upgrade.sh`'s health gate now also requires `/_framework/blazor.web.js` to return 200 (a white-screen-class deploy would now fail the gate and roll back automatically instead of "succeeding" over blank pages); and a new `verify_service_assembly` gate checks the live PID 1 command line of worker, ops-agent and docker-log-proxy after rollout (a wrong-assembly deploy would fail the gate — this is exactly the check that would have caught today's worker/ops breakage). The gate function was exercised against the live production containers before the change landed.
- Follow-ups recorded: (a) root-cause the Docker-publish `_framework` omission with a local Docker build — until then the image stays masked by the compose mount, so every future web deploy depends on `./fix/_framework` existing on the server (the mount is now part of the canonical compose); (b) consider switching the Dockerfile from `ENTRYPOINT` to `CMD` so compose `command:` overrides work by default (defense in depth against the same trap class); (c) rollback to a pre-migration image is not schema-safe today — a rollback drill needs a schema-compatible target or a down-migration path; (d) the operations-readiness checklist should carry the service-assembly gate as a standing post-deploy check.
- The cold review of this change found three defects in the hotfix itself, all fixed before merge. (1) HIGH — the `./fix/_framework` mount was an unrecoverable dead-end when absent or empty: Docker auto-creates the missing host directory empty, `/health` stays green over blank pages, and the rollback deadlocks on the same empty mount shadowing the fallback image's own scripts; `upgrade.sh` now fails a preflight before touching `.env` when the mount source is missing, and the README documents provisioning. (2) MEDIUM — with the mount populated, the asset gate is answered by the frozen host copy for any image and cannot fail on an image regression; a new step-5c gate now inspects the deployed image's own endpoints manifest (a file the mount does not shadow) for `_framework` entries. (3) LOW, timing-dependent — the assembly gate was a one-shot observation that could pass inside a crash-looping service's brief running window; it now requires the container's restart counter to stay unchanged across a five-second window. Two pre-existing issues the review recorded were fixed in the same change: the gate/version curls had no `--max-time` (a hung DB-backed `/health` broke the 120s bound and could let the SSH deploy die mid-run), and the README still described the gate as `/health`-only (it also claimed `release.yml` does not reach the VPS, which the SSH-based deploy job contradicts). The release workflow's public gate now also fetches `/_framework/blazor.web.js` on both hosts. Rollback caveat recorded in the README: the mounted scripts belong to the runtime line they were extracted from; rolling back to an image with a different major/minor serves mismatched Blazor scripts.
- The second isolated cold review of the fixes returned one remaining finding, fixed before merge: the restart-counter liveness window can still be escaped by a crash-looping container whose Docker restart back-off (100ms doubling, capped around a minute) has grown past the 5-second window, when the one-shot command-line sample happens to land inside the loop's brief running window — the deploy would record success while a background service crash-loops unwatched. The fix adds a deterministic batched window: after the assembly gate, every background service must report `State.Status == running` continuously for 15s (sampled every 3s), which a startup crasher — the 2026-12-18 shape — never satisfies whatever its back-off has grown to; the restart-counter check stays as a secondary net for restarts hidden between samples. The same review verified the rest of the fixes clean (preflight ordering before any state is touched, the `--max-time` bounds, the step-5c manifest gate against every failure mode it could construct, and the release.yml asset gate against a 200-fallback path) and rejected the partial-mount and manifest/files-divergence stories against this app's single referenced script and this Dockerfile's publish/copy structure.
- The third isolated cold review of the liveness window found a residual phase-dependent band, fixed before merge: with discrete status samples, a service whose Up window is ~5–15s and whose Docker back-off is still short can pass both the counter window and the status window (the reviewer computed ≈30–40% false-pass for an 8s Up window) — the deploy would record success while the service crash-loops unwatched. The fix spans the restart-counter check across the full 15s window (counters sampled before and after it): any crash loop whose period is ≤15s increments its counter at least once inside the window, which closes the band; loops with a period >15s remain outside any short gate's reach, and the comment now states that boundary instead of claiming closure. The same review recorded a pre-existing hazard class — unbounded docker CLI calls can stall a deploy if the daemon hangs (the SSH session then kills the script with only the ERR trap, leaving `.env` on the new image and the state file on the old) — present throughout the script at base; the new block's docker calls are timeout-wrapped so they fail closed, and the pre-existing instances stay recorded rather than swept into this change. It also noted a pre-existing gap (control-plane is health-checked once, before the gates, and never re-checked before success is recorded), unchanged by this work.

## 2026-12-18 — UI/UX-аудит: реестр и батч 1 (этап 1 «быстрые победы»)

- Получен внешний UI/UX-аудит веб-клиента (три отчёта: основной на 57 находок PB-01…PB-57 — 6 критичных, 9 высоких, 21 средняя, 21 низкая; дополнение I «плотность и визуальный шум»; дополнение II «компоновка и ориентация»; зрелость 6,6/10 при целевом 8). Аудит статический, по `main` `610899ea`. Полностью записан в рабочий реестр `docs/ui/UIUX-AUDIT-2026-12-18.md`: сводка, оба дополнения, план из 11 батчей плюс процессный пункт, реестр всех 57 находок с локациями и статусами, верификационный лог, метрики успеха из аудита.
- Ключевые находки верифицированы по текущему коду перед исправлением (отчёт статический, строки могли сместиться): PB-18 (битый токен `--color-text-on-accent` в `.beacon-mobile-badge` — определён только `--color-on-accent`), PB-20 (два H1: `MainLayout` рендерит h1 безусловно плюс `PageHeader` со вторым h1), PB-21 (skip-link во всём проекте отсутствует), PB-22 (`role="log"`/`aria-live` отсутствуют), PB-38 (нет `viewport-fit=cover`), PB-12 (все пять деструктивных операций подтверждены: `OnDeleteStep`, `OnRevokeReviewer`, `RemoveRole`, сброс профиля агента, `ReviewDraft` — прямые вызовы handler'ов без подтверждения), PB-01 (тихий `return` в `PipelineDialog.Save()` при `!IsValid`), PB-34 (три русские строки с плюрализацией).
- Реализован батч 1 (этап 1 аудита, 10 находок). PB-18: определён токен `--color-on-warning` в обеих темах (light `#ffffff` на warning-фоне `#a56810` даёт 4,6:1, dark `#2a1c08` на `#e0a64c` — 7,7:1, обе пары AA) и применён в бейдже. PB-20: заголовок `PageHeader` переведён с h1 на h2 (оболочка уже рендерит h1 страницы). PB-21: skip-link — первый табуем страницы, скрыт до фокуса, якорь на `<main id="beacon-main-content">`, ключ `SkipToContent` во всех пяти языках. PB-22: `role="log" aria-live="polite"` на потоке сообщений `ChatPane` полной страницы (ветка дока рендерит не полный лог, а превью последнего сообщения — см. буллет про review-раунд ниже). PB-27: явный `aria-label` поисковому полю (ключ `SearchProjectData` уже существовал) и `aria-hidden` на декоративных флаговых эмодзи. PB-34: три русские строки приведены к колоночной форме («Задач: {0}», «Открытых вех: {0} / Закрытых: {1}», «Открытых задач у закрытой вехи: {0}.») — форма нечувствительна к числительному. PB-38: `viewport-fit=cover` в meta viewport (11 использований `env(safe-area-inset-*)` оживают на notch-устройствах). PB-40: брейкпойнты `app-shell.css` сведены к соглашению 599.98/479.98px (мажоритет: workspace и landing уже его держат), мёртвая зона на ровно 600/480px устранена, соглашение зафиксировано комментарием. PB-43: `beaconTheme.apply` обновляет `meta[name=theme-color]` под активную тему (статический тёмный meta остаётся pre-circuit дефолтом). PB-08: `RenameChatSessionDialog` получил флаг `_saving` с `Disabled` на Save (двойной клик больше не отправляет два запроса) и открыт с `FullWidth = true` как все остальные диалоги приложения.
- Проверка: сборка решения чистая (0 ошибок); полный прогон `ProjectBeacon.Web.Tests` — 399 успешно, включая bUnit-набор, покрывающий изменённую разметку; 30 сбоев — исключительно `*HttpTests` с одной средовой ошибкой инициализации («Set ConnectionStrings:Default with an app-role password…»: нужен живой Postgres, Docker Desktop на рабочей машине остановлен — известное ограничение, зафиксированное ранее; в CI эти тесты идут с настоящим Postgres-сервисом). К изменениям отношения не имеют: правки затрагивают только разметку, CSS, JS, resx и токены.
- Холодный review батча 1 (изолированный агент, дифф против main) нашёл три дефекта самого батча — все исправлены в том же PR. (1) Высоко: skip-link `href="#beacon-main-content"` резолвится относительно `<base href="/">` в корень сайта, поэтому активация на любой странице кроме корневой уводила бы пользователя с текущей страницы (проверено эмпирически в браузере и по исходникам click-интерцептора blazor.web.js: in-page-скролл срабатывает только при совпадении pathname); исправление: href теперь несёт текущий путь (`Navigation.ToBaseRelativePath`), а `<main>` получил `tabindex="-1"`, чтобы фокус действительно перемещался. (2) Средне: перевод PageHeader с h1 на h2 оставил восемь админ-страниц ControlLayout вообще без h1 (заголовок аппбара ControlLayout был div'ом); исправление: заголовок аппбара ControlLayout стал семантическим h1 — тот же паттерн, что уже применён в MainLayout. (3) Низко: `role="log"` покрыл только ветку полной страницы ChatPane; докинутый QuickAccess-чат рендерит не полный лог, а превью последнего сообщения; исправление: превью получило `role="status"` (имплицитный polite live region), док объявляет каждое новое сообщение. Review также подтвердил чистоту resx (валидный XML, по 1652 записи, без дублей), брейкпойнтов (без зазоров), обоих контрастных заявлений (4,58:1 и 7,67:1), токена в обеих темах и отсутствие сломанных тест-контрактов; подозрение на aria-label поискового поля отклонено после сверки с исходниками MudBlazor (атрибуты splat'ятся на реальный `<input>`). Отмечено как pre-existing (вне батча 1): та же ловушка base-href у внутристраничных якорей `Organizations.razor` и `Roadmap.razor` — записана в реестр как PB-58.
- Холодный review раунд 2 (сами исправления) подтвердил: все три фикса работают в рантайме, регрессий нет. Три низкие находки исправлены там же: (1) href skip-link мог получить удвоенный фрагмент, если пользователь вернулся по истории на URI уже с фрагментом (blazor.web.js делает pushState без уведомления circuit, а popstate отдаёт circuit полный href) — выражение теперь отрезает фрагмент (`.Split('#')[0]`); (2) UA-`margin-bottom` аппбарного h1 (0,67em) раздвигал заголовок и подзаголовок в обеих оболочках — классу `.beacon-appbar .beacon-page-title` добавлен `margin-bottom: 0`; (3) `SkipToMain` был единственным interop-вызовом MainLayout без try/catch — теперь по конвенции файла (JSException/InvalidOperationException/JSDisconnectedException), при отсутствии shell.js остаётся обычная фрагментная навигация. Известное ограничение (задокументировано, не исправлено): live-регион дока (`role="status"` на превью) вставляется в DOM в момент появления первого сообщения, поэтому первое сообщение могло не озвучиваться screen-reader'ом — последующие озвучиваются; полный потребовал бы постоянно смонтированного live-региона, что нельзя визуально проверить в среде без живого Postgres/Docker. Сборка чистая; 399 тестов прошло, 33 сбоя — все средовые («PostgreSQL test infrastructure unavailable»).
- План продолжения: батч 2 — PB-12 (подтверждения пяти деструктивных операций через существующий механизм `ConfirmActionAsync`/`ShowMessageBoxAsync`, с дифференциацией для Delete-предложений и предупреждением об инвалидации сессий); затем батчи 3–11 по реестру. Статусы в реестре переводятся в `закрыт` с номерами PR в следующем батч-PR.

## 2026-12-18 — UI/UX-аудит: батч 2 (PB-12 — подтверждения деструктивных операций)

- Реализован PB-12 (критично): подтверждения добавлены всем пяти деструктивным операциям, ранее срабатывавшим по одному клику, на существующем в приложении механизме (`IDialogService.ShowMessageBoxAsync`; в TaskDetail — обёртка `ConfirmActionAsync` с флагом `Destructive`). (1) `TaskDetail.OnDeleteStep` — удаление шага задачи; (2) `TaskDetail.OnRevokeReviewer` — отзыв ревьюера с задачи (потеря доступа); (3) `Admin/Operators.RemoveRole` — снятие роли оператора с предупреждением, что все активные сессии учётной записи будут инвалидированы (ранее это говорилось только в success-уведомлении после факта); (4) `AgentProfiles.Reset` — сброс профиля агента к значениям по умолчанию (пользовательские настройки теряются); (5) одобрение предложений в Inbox — `AcceptOne` (для Delete-предложений сообщение явно называет затрагиваемый объект: `TargetKind` + `TargetId` — тот же идентификатор, что показывает карточка предложения), `AcceptSelected` (пакетное подтверждение с числом и отдельным предупреждением, если в выборке есть Delete-предложения) и accept-ветка `ReviewDraft` (одобрение черновика контекста). Reject-опции намеренно оставлены одношаговыми — они не деструктивны (ничего не применяется).
- `Operators.razor` и `AgentProfiles.razor` не имели инъекции `IDialogService` — добавлена; `Operators` не имел и `IStringLocalizer` (страница на хардкод-английском — территория PB-33) — внедрён, все новые строки идут через resx (нового хардкода не добавлено). 10 новых ключей × 5 языков (en/ru/de/ja/zh): `DeleteTaskStepConfirm`, `RevokeReviewerConfirm`, `RemoveRole`, `RemoveOperatorRoleConfirm`, `ResetProfileConfirm`, `AcceptProposalConfirm`, `AcceptDeleteProposalConfirm`, `AcceptSelectedConfirm`, `AcceptSelectedWithDeleteConfirm`, `ReviewDraftConfirm`. Проверено: все пять resx — валидный XML, по 1662 записи, без дублей. Числовые строки используют форму, нечувствительную к числительному («({0})», «({0}件)», «({0} 项)») — плюрализационная ловушка (урок PB-34) не повторена.
- Тесты: два bUnit-теста Inbox кликали кнопки, теперь требующие подтверждения (`Inbox_DeleteProposal_AcceptsWithoutSendingEditedPayload`, `Inbox_BatchAcceptance_RefreshesConflictsAndShowsEachItemResult`) — обновлены под обработку диалога по паттерну репозитория (`WaitForAssertion` + `.mud-dialog-actions button`); создан `InboxDialogTestHost` (с `MudDialogProvider`) по образцу `ContextDialogTestHost`, поскольку `BUnitRenderBase` регистрирует сервисы MudBlazor, но компонент диалога-провайдера в голое дерево рендера не входит. Тесты теперь дополнительно проверяют, что диалог подтверждения действительно появляется с нужным сообщением (включая «PERMANENTLY deletes» для Delete-предложения).
- Проверка: сборка чистая; полный прогон `ProjectBeacon.Web.Tests` — 399 успешно (InboxRenderTests 16/16, включая два обновлённых), 33 сбоя — все средовые (Postgres/Docker недоступны, та же базовая линия, что и до батча). В реестре статусы десяти находок батча 1 переведены в `закрыт (#616)`, PB-12 — в `закрыт (#617)`.
- Холодный review батча 2 (изолированный агент; эмпирически: сборка + InboxRenderTests 16/16, TaskDetailRenderTests 21/21, ControlLayoutNavigationTests 12/12): подтверждённых дефектов нет ни в одной из шести проверенных форм — все пять подтверждений стоят до побочных эффектов, каждый результат диалога читается как `confirmed != true` (null = отмена), у каждого handler'а ровно один вызывающий (grep по всем command-типам — обходного пути нет), reject-остался одношаговым, все 10 ключей на месте во всех пяти resx с согласованными `{0}`, тесты не ослаблены (сохранены все исходные DB-утверждения плюс проверка появления диалога), документация соответствует коду, все четыре прод-оболочки несут `MudDialogProvider`. Два низких наблюдения: (A) теоретический double-click в пределах одного round-trip до рендера диалога мог бы наслоить два экземпляра — принято как безвредное, поскольку AcceptProposalHandler идемпотентен (ужеAccepted → Ok, non-Pending → ошибка), худший исход — дублирующий snackbar, никогда двойное применение; (B) детерминированный косметический дефект — устаревшая выборка могла дать подтверждение «(0)?» и пустой пакетный результат; исправлено guard'ом `selected.Count == 0` (пропуск диалога + очистка устаревшей выборки, чтобы чекбоксы отражали реальность).
- План продолжения: батч 3 — PB-19 (контраст светлой темы: `--color-text-muted` #818b99 = 3,45:1 плюс четыре пары чипов/алертов 3,8–4,16:1), затем батчи 4–11 по реестру.

## 2026-12-18 — UI/UX-аудит: батч 3 (PB-19 — контраст светлой темы, критично)

- Реализован PB-19 (критично): контраст светлой темы приведён к WCAG 2.1 AA (4,5:1 для обычного текста) правками на уровне токенов в `DesignTokens.cs` — единственном источнике и для CSS-переменных, и для палитры MudBlazor (`BeaconTheme`), поэтому чинятся все места использования сразу (подзаголовки страниц, плейсхолдеры, счётчики канбана, залитые чипы, алерты, кнопки): `TextMuted` #818b99→#666d78 (было 3,45:1 на белом / 3,16:1 на фоне приложения — стало 5,22/4,78); `Success` #168567→#157c60, `Warning` #a56810→#9c620f, `Danger` #cf4d55→#ba454d, `Info` #2877c7→#256eb9 — четыре пары «чипов/алертов» (семантический текст на тонированном фоне, `app-workspace.css:439-457`) были 3,80–4,16:1, стали 4,55–4,58:1. Затемнение умеренное (5–10%, тон сохранён) и даёт только положительные побочные эффекты: белый-на-цвете (залитые кнопки) 4,33–4,61→5,04–5,24, иерархия primary/secondary/muted сохранена (17,3/6,67/5,22 на белом), Darken-варианты остались темнее новых базовых значений.
- Дополнительная пара, пропущенная аудитом: `.kanban-count` (`app-shell.css:695-704`) рендерит 11-пиксельный muted-текст на surface-3 — было 2,99:1 (хуже порога даже для крупного текста); с новым muted стало 4,53:1. Именно поэтому токен muted обязан проходить 4,5:1 не только на белом/фоне приложения (пары, которые мерил аудит), но и на surface-3.
- Тёмная тема проверена: аудит правомерно ограничил PB-19 светлой — все тёмные пары уже проходят (семантические 4,91–6,18:1, muted 4,51–5,88:1, залитые контролы 5,92–7,67:1), правок не потребовала. `ChipPalette.cs` правки не потребовал (отображает именованные цвета MudBlazor; залитые чипы переопределяются CSS на переменные токенов). Хардкода старых hex-значений в исходниках не осталось (grep по `.cs`/`.razor`/`.css` — ноль); таблица токенов дизайн-контракта `specs/ui/UI-0-DESIGN-CONTRACT.md` описывала shipped-значения `DesignTokens` и устарела от этих правок — обновлена в этом же PR (плюс попутно исправлена ранее устаревшая тёмная ячейка TextMuted: #707b8b → фактический #87919f).
- Регрессионный тест `ThemeContrastTests` (24 кейса): вычисляет WCAG-контраст из констант токенов — светлый muted ×4 фона, светлые семантические ×4 тонированных фона, светлые залитые контролы ×4, плюс 12 закреплённых тёмных пар (чтобы последующие правки токенов не могли уронить контраст обеих тем). Все проходят; сборка чистая; полный прогон `ProjectBeacon.Web.Tests` — 423 успешно (399 + 24 новых), 33 сбоя — все средовые (Postgres/Docker), базовая линия не изменилась.
- В реестре: PB-19 → `закрыт (#618)`.
- Холодный review батча 3 (изолированный агент; независимо пересчитал все WCAG-коэффициенты отдельным скриптом и фактически собрал/запустил `ThemeContrastTests` — 24/24, плюс `ThemePreferenceTests` 20/20): дефектов кода нет — все 24 закреплённые пары проходят по независимому расчёту, каждый изменённый токен участвует хотя бы в одном утверждении (регрессия уронила бы набор), тёмные константы не задеты и все 12 тёмных пар проходят (самая низкая — 4,51:1), порядок Darken/Lighten относительно новых баз сохранён, все токены `const` (легальны в `InlineData`), все CSS-потребители используют `var(--color-*)`. Два низких документационных наблюдения исправлены там же: (1) в журнале верхняя граница «белый-на-цвете» была 5,19 вместо 5,24 (в диапазон не попал Info #256eb9 = 5,24:1); (2) таблица токенов дизайн-контракта `specs/ui/UI-0-DESIGN-CONTRACT.md` всё ещё несла старые светлые значения — обновлена (плюс попутно исправлена ранее устаревшая тёмная ячейка TextMuted #707b8b → фактический #87919f), а формулировку journal-«гардкода не осталось» уточнена до исходников (`.cs`/`.razor`/`.css`). Старые hex остались только в исторических записях (описания находок реестра/журнала) и в Figma-справочнике — это корректно как историческая запись.
- План продолжения: батч 4 — фреймворк валидации форм (PB-01/02/03), затем батчи 5–11 по реестру `docs/ui/UIUX-AUDIT-2026-12-18.md`.

## 2026-12-18 — UI/UX-аудит: батч 4a (PB-01/PB-02/PB-03 — валидационный каркас форм, два критичных)

- Батч 4 разбит на два под-PR, чтобы диффы оставались обозримыми для холодного review: 4a = валидационный каркас + два критичных (PB-01, PB-02, PB-03); 4b = UX диалогов (PB-04/07/09) + FolderPicker (PB-06). Ниже — 4a (PR #619).
- Реализован PB-01 (критично): тихие no-op сабмиты исправлены в четырёх местах — `PipelineDialog`, `TaskDialog`, `ProjectLabelsPanel`, `ProjectMembersPanel`. `Save()`/`SendInvite()` больше не возвращаются молча при невалидных полях: `await _form.ValidateAsync(); if (!_form.IsValid) return;` — MudForm показывает локализованные inline-ошибки (RequiredError) на полях, диалог/панель остаются открыты. Per-mode правила `IsValid` у PipelineDialog честно перенесены на уровень полей (CreateSubtask: инструкции + allowed-paths только для FromPlanner-профиля через `AllowedPathsValidation`; ReportResult: diffRef + summary; FailSubtask/ForceClose: reason; ReviewApprove: note; ReviewReopen: субзадача + note; ConfirmClose: note опционален). Мёртвое свойство `IsValid` удалено.
- Реализован PB-02 (критично): клиентская валидация auth-форм — `Register`/`Reset`/`Forgot` обёрнуты в MudForm (логин/почта/пароль обязательны; пароль ≥ 8 символов через кастомный `Validation`-func, зеркалящий серверный handler; правил формата не выдумано — на сервере их нет). `Login`/`ControlLogin` — обычные HTML-формы (`method=post`), опираются на нативный HTML `required` + маппинг ошибки rate-limit: `?error=rate_limited` → локализованное «Слишком много попыток». `AuthRateLimiter.OnRejected` теперь редиректит browser-form POST'ы (Accept: text/html) на соответствующую страницу логина (`/v1/auth/cookie-login` → `/login?error=rate_limited`, `/v1/auth/control-cookie-login` → `/control/login?error=rate_limited`) вместо сырого problem+json; API-клиенты (non-HTML Accept) по-прежнему получают 429 problem+json. Цели редиректа захардкожены — open redirect исключён.
- Реализован PB-03 (средне): валидационный каркас введён — MudForm во всём проекте отсутствовал, теперь используется в перечисленных формах. `MarkdownEditor` получил параметры `Required`/`RequiredError` (дефолты false/пусто — обратная совместимость) + `KeepPanelsAlive="true"`, чтобы поле оставалось зарегистрированным в форме при переключении вкладок Edit/Preview. `CancelLabelEdit` у ProjectLabelsPanel вызывает `ResetValidationAsync()`, чтобы устаревшие ошибки не висели после отмены правки. Замечание: каркас применён к формам батча 4; прочие формы с декоративным `Required` (Roadmap, Projects/New и др.) — кандидаты на последующую итерацию, не регрессия.
- 14 новых resx-ключей × 5 языков (TitleRequired, InstructionsRequired, AllowedPathsRequired, DiffRefRequired, SummaryRequired, ReasonRequired, NoteRequired, SubtaskRequired, LabelNameRequired, EmailRequired, LoginRequired, PasswordRequired, PasswordTooShort, RateLimited). Проверено: все пять resx — BOM=False, чистый CRLF, валидный XML, по 1676 записей, без дублей, все ключи на месте.
- Тесты: 6 новых файлов (PipelineDialogValidationTests 7, TaskDialogValidationTests 2, AuthFormValidationTests 7, ProjectMembersPanelValidationTests 1 + два test-host'а) + 2 изменённых (ProjectLabelsPanelRenderTests +1 тест пустого имени метки; RateLimitPartitioningHttpTests +2 теста редиректа: HTML-Accept → 302 + Location, non-HTML → 429 problem+json). Тесты валидации рендерят настоящие компоненты, кликают submit при пустых/невалидных полях и утверждают, что точная локализованная ошибка появляется, а диалог остаётся открыт; позитивные контролы заполняют валидный ввод и подтверждают, что handler срабатывает и запись сохраняется (счётчик растёт) — доказано, что валидация не блокирует лишнего. Подход MudForm для обычных `@bind-Value`-полей без `For` проверен эмпирически (ValidateAsync возвращает Task; затем проверяется IsValid).
- Проверка (независимо повторена родительским агентом): сборка чистая (0 ошибок); полный прогон — 443 успешно / 33 сбоя, все 33 — средовые (Docker/Postgres недоступны, 45 упоминаний средовой ошибки в логе), базовая линия не изменилась; все 17 новых тестов валидации проходят. Flaky `DeletedContentRenderTests.ProjectSettings_...` (гонка дизайна теста: утверждение markup сразу после клика, триггерящего async-загрузку, без WaitForAssertion) батчем не затрагивался — подтверждено git status; изолированно проходит 5/5 и проявляется как транзиентный 34-й сбой лишь под параллельной нагрузкой всего набора. Однострочное усиление (обернуть утверждение в `cut.WaitForAssertion`) оставлено отдельной заметкой — вне объёма этого батча.
- В реестре: PB-01, PB-02 → `закрыт (#619)`; PB-03 → `закрыт (#619, каркас + формы батча 4)`.
- План продолжения: батч 4b — UX диалогов (PB-04 autofocus/Enter/Escape, PB-07 прокрутка высоких диалогов, PB-09 Cancel во время сохранения) + FolderPicker (PB-06), затем батчи 5–11 по реестру.

## 2026-12-18 — UI/UX-аудит: батч 4b (UX диалогов PB-04/06/07/09 + Finding 1 из review 4a)

- Батч 4b продолжает батч 4 (разделён на 4a — валидационный каркас + два критичных, PR #619). Здесь — UX диалогов плюс один валидационный follow-up из холодного review 4a. PR #620.
- Итоги холодного review 4a (изолированный агент, нейтральный шаблон): дефектов high/medium/critical нет — редирект rate-limiter проверен по исходникам ASP.NET (429 ставится первым, затем `Response.Redirect` → чистый 302, не 429-с-Location; API-клиенты с non-HTML Accept по-прежнему получают 429 problem+json; цели редиректа захардкожены — open redirect исключён), per-mode валидация faithful, resx цел (5 файлов, BOM=False, CRLF, 1676 записей, 14 новых ключей на месте), тесты настоящие (реальные handler'ы + SQLite, не тавтология). Два пункта: (1) low — stale-ошибка «Enter an email address» после успешного приглашения (исправлен здесь); (2) наблюдение — 13 ключей `L["..."]`, референсящихся в коде, отсутствуют во всех пяти resx (занесено как PB-59, предсуществующий баг, не из 4a).
- Реализован PB-09 (низко): у четырёх диалогов с Cancel + сохранение-в-процессе кнопка Cancel отключается во время `_saving` (TaskDialog, PipelineDialog, BackendDialog, RenameChatSessionDialog) + guard в `Cancel()` (`if (_saving) return;` — guard важен, т.к. тест кликает Cancel до re-render markup). Inventory-проверка: это все диалоги с паттерном «Cancel + сохранение формы»; инлайн-MudDialog в Decisions/Roadmap — read-only детальные view'ы (governance-действия fire-and-forget), ChatModelSettingsDialog/TaskActionConfirmDialog не имеют состояния сохранения — корректно вне объёма.
- Реализован PB-07 (средне): тело BackendDialog обёрнуто в `.beacon-dialog-body` (max-height, привязанный к вьюпорту, + `overflow-y:auto` + `overscroll-behavior:contain`), ряд действий (Cancel/Save) намеренно оставлен ВНЕ обёртки — кнопки остаются доступными на коротких вьюпортах. Shared-базы диалогов нет, поэтому применено к именованному диалогу. Честное ограничение: фактическая прокрутка требует layout-движка и не наблюдаема в bUnit — тест утверждает markup-структуру, на которую опирается CSS.
- Реализован PB-06 (средне): FolderPicker — удалены обе ветки `@if (AdvancedPath)` и параметр `AdvancedPath`; поле пути + Browse теперь unconditional first-class (ранее в режиме AdvancedPath редактируемое поле пряталось за expansion-панелью AdvancedDiagnostics). Все 4 call-site обновлены (New, ProjectManage, Workstations ×2); ссылок AdvancedPath не осталось (сборка чистая). Осиротевший resx-ключ `NoFolderSelected` оставлен (отмечен к удалению); `AdvancedDiagnostics` всё ещё используется Workstations (сохранён).
- Реализован PB-04 (средне, частично): RenameChatSessionDialog — `AutoFocus` на поле, Enter-to-submit через `MudForm OnEnterPressed="Save"`, Escape-to-close через `@onkeydown` на обёртке (гейт по `!_saving`). Встроенный CloseOnEscapeKey MudBlazor намеренно не использовался (не гейтится по состоянию сохранения). Проверено по исходникам MudBlazor 9.15.0, что конфликта нет: `MudDialogContainer.HandleEscapeAsync` вызывает Cancel только `if (GetCloseOnEscapeKey())`, а fallback этого метода — `false`; RenameChatSessionDialog не включает CloseOnEscapeKey (ни per-dialog, ни глобально — все `<MudDialogProvider />` голые), и `HandleAnyKeyDownAsync` вообще пропускает Escape — поэтому кастомный гейтированный хендлер единственный путь Escape. Scope control: остальные 8 ShowAsync-использований (TaskDialog из Board/Backlog/TaskDetail, PipelineDialog из TaskDetail, TaskActionConfirmDialog, ChatModelSettingsDialog, BackendDialog из Agents ×2) не конвертировались — follow-up. Честное ограничение: истинный DOM-фокус — JS-interop, не наблюдаем в bUnit (Loose JS) — тест утверждает wiring параметра AutoFocus + наблюдаемое поведение клавиш/закрытия.
- Реализован Finding 1 (из cold review 4a, low/косметика) — stale required-ошибка после успешного сабмита. Разрешено эмпирически (3 изолированных теста, MudForm + required MudTextField): (1) очистка значения Touched-поля из родителя действительно ре-показывает ошибку (баг воспроизведён); (2) `form.ResetValidationAsync()` НЕ подавляет её (стирает ошибки, но не Touched; ре-валидация происходит при render, уже после reset) — это подтвердило, что mitigation у LabelsPanel из 4a был неполон; (3) `field.ResetAsync()` подавляет (стирает value + Touched + ошибки до того, как придёт parent-change). Проверенный фикс применён и в ProjectMembersPanel.SendInvite, и в ProjectLabelsPanel.CancelLabelEdit (там был тот же неполный reset): `await field.ResetAsync()` перед очисткой bound-значения. End-to-end тест меток подтверждает, что «Enter a label name.» не возникает после успешного сохранения. Реальный путь CreateInvite — только Postgres (advisory locks), поэтому механизм + фикс проверены в изоляции.
- Тесты: 8 новых файлов (DialogCancelDuringSaveTests 3, FolderPickerRenderTests 2, InviteFieldResetMechanismTests 3, ProjectLabelsPanelStaleErrorTests 1, RenameChatSessionDialogInteractionTests 5 + RenameChatSessionDialogTestHost, GatedAuthenticationStateProvider, GatedAuthorizationService) + 2 изменённых (TaskDialogTestHost, PipelineDialogTestHost — expose IDialogReference). 14 новых тестов.
- Проверка (независимо повторена родительским агентом): сборка чистая (0 ошибок); полный прогон — 490 всего / 457 успешно / 33 сбоя = ровно базовая линия (443) + 14 новых тестов, все прошли; 33 средовых сбоя не изменились (регрессий существующих тестов нет). Самая рискованная правка (PB-04 Escape) независимо проверена по исходникам MudBlazor.
- **Cold review 4b** (изолированный агент, нейтральный шаблон, декомпилированный MudBlazor 9.15.0 + эмпирический bUnit-тест): дефектов high/critical нет. Проверено чисто: Escape-обработка (единый путь, без двойного срабатывания), удаление FolderPicker AdvancedPath (нет остаточных ссылок), порядок validation-reset, CSS-обёртка `.beacon-dialog-body`, literal-пины тестов, строка PB-59. Полный прогон 490/457/33 — регрессий нет. Четыре находки:
  1. [Средне] Диалоги всё ещё закрывались кликом по backdrop во время сохранения — MudBlazor `BackdropClick` по умолчанию `true` и нигде в проекте не задан; вызывающий код получал `Canceled` и пропускал NavigateTo/reload (save коммитился server-side, UI рассинхронизировался). Подтверждено эмпирически (временный bUnit-тест).
  2. [Низко] У BackendDialog фикс PB-09 был без теста; комментарий «covered structurally» вводил в заблуждение (обёртка тела — это PB-07, а не PB-09).
  3. [Низко] Статус PB-04 «закрыт» завышен — тронут 1 диалог из 9 ShowAsync-использований.
  4. [Низко] ScanGguf переиспользовал `_saving` → в связке с фиксом backdrop это сделало бы диалог ~20-секундным тупиком без выхода.
- **CI-фикс** (отдельный коммит `69c1775f`): шаг CI «Verify formatting» (`dotnet format --verify-no-changes`) падал на xUnit1031 (блокирующий `Task.Result` в 6 тестах) + MUD0012 (прямой доступ к параметру состояния MudBlazor). 6 тестов переведены на `async/await` + `GetState`; прод-код не менялся; верификация exit 0.
- **Фиксы по review** (этот коммит): (1) `BackdropClick = false` во всех 7 ShowAsync call-site четырёх диалогов (смержен в существующие DialogOptions, глобальные опции не тронуты) — mid-save lock теперь полон (Cancel + backdrop + Escape). (4) ScanGguf развязан от `_saving`: отдельный `_scanning` + `CancellationTokenSource`, `@implements IDisposable`, `Dispose()` отменяет poll, токен проверяется на каждой итерации + `Task.Delay(500, token)`, фильтрованный `catch (OperationCanceledException)`; Cancel остаётся активным во время скана (залочена только кнопка Scan) — тупика нет. (2) Комментарий теста исправлен честно + новый тест `BackendDialog_GgufScanInFlight_KeepsCancelEnabledAndDismissable` (Cancel активен во время скана, dismiss посреди скана работает, poll-цикл выходит чисто) + `BackendDialogTestHost`. ChatModelSettingsDialog/TaskActionConfirmDialog оставлены по умолчанию (вне scope четырёх диалогов; отмечены в follow-up PB-04).
- Проверка фиксов (независимо повторена): полный прогон 491/458/33 = базовая линия (457) + 1 новый тест, все прошли; формат-верификация exit 0, 0 warning'ов.
- В реестре: PB-06, PB-07, PB-09 → `закрыт (#620)`; PB-04 → `закрыт частично (#620)` (тронут RenameChatSessionDialog + паттерн; остальные ShowAsync-диалоги — follow-up).
- Замечание: PB-05 (пароли: show/hide, подсказки надёжности, autocomplete) входит в батч 4, но выпал из разбивки 4a/4b — запланирован как 4c. PB-59 (13 отсутствующих resx-ключей) — батч 6 (локализация).
- План продолжения: 4c — PB-05 (парольный UX), затем батч 5 (состояния PB-13…17), далее батчи 6–11 по реестру.

## 2026-12-19 — UI/UX-аудит: батч 4c (PB-05 парольный UX)

- Реализован PB-05 (средне): парольный UX в трёх auth-формах (Register.razor, Reset.razor, Bootstrap.razor).
  - Show/hide toggle для паролей Register/Reset и bootstrap-токена Bootstrap. У MudTextField 9.15.0 нет встроенного toggle и нет параметра AppendIcon (проверено декопиляцией) — использован поддерживаемый end-adornment механизм: `InputType` переключается bool-тернарным образом (Text/Password), `Adornment="Adornment.End"` + `AdornmentIcon` (Visibility/VisibilityOff) + `OnAdornmentClick`, локализованные `AdornmentAriaLabel`/`AdornmentTooltip`. Adornment рендерит `MudIconButton` с `type="button"` — клик по toggle не может имплицитно засабмитить форму (MudForm рендерит реальный `<form>`).
  - autocomplete: Register login→username, email→email, password→new-password; Reset password→new-password. Механизм проверен декопиляцией MudBlazor 9.15.0: unmatched-атрибуты попадают в `UserAttributes` (CaptureUnmatchedValues) и splat'ятся на внутренний `<input>` (MudTextField→MudInput→input); подтверждено в bUnit (селектор `input[autocomplete=…]`), атрибут выживает re-render после toggle.
  - Честная подсказка надёжности: HelperText «минимум 8 символов» — только реальное правило бэкенда (Length < 8 в PasswordValidation + RegisterHandler/ResetPasswordHandler). Ложный complexity-метр не делался (вводил бы в заблуждение — бэкенд сложность не проверяет). Формулировка подсказки отличается от ошибки PasswordTooShort (нет дублирования при провале валидации).
  - Bootstrap: success-state read-only пароль не тронут (интенциональный разовый показ); autocomplete туда не добавлялся (не запрашивался).
- resx: 5 новых ключей (PasswordHint, ShowPassword, HidePassword, ShowToken, HideToken) × 5 файлов (Web.resx + ru/de/ja/zh), UTF-8 no BOM, CRLF, перед `</root>`; по 1681 записи в каждом, 0 дублей; LocalizationParityTests 3/3.
- Тесты: AuthPasswordVisibilityTests (5) — autocomplete на input, hint text, toggle flips InputType + DOM type + aria-label (Register/Reset), Bootstrap token toggle. Gotcha: bUnit 2 element references ре-резолвят исходный CSS-селектор при каждом access (ElementRemovedFromDomException, если селектор перестаёт match'ить) — тесты ре-queriaт по стабильному `autocomplete`-атрибуту.
- Проверка: build 0 errors; формат-верификация exit 0; новые тесты 5/5; регрессии — AuthFormValidationTests 7/7 + LocalizationParityTests 3/3 + LocalizationTests/ResourceInspect 20 (ревьюер: 35/35).
- Cold review 4c (изолированный агент, нейтральный шаблон): 0 подтверждённых регрессий. Эмпирически: сборка + 35/35 тестов, механизмы MudBlazor 9.15.0 подтверждены, все восемь failure shapes сняты. Два «обсуждено и отклонено» (не дефекты): (1) Web.Designer.cs — stale legacy-файл без новых ключей, никем не используется (страницы резолвят через IStringLocalizer→ResourceManager); (2) второй IConfiguration в тест-хосте — last-registration-wins, как в AuthFormValidationTests.
- Наблюдение (вне scope PB-05): пароли в Login.razor и ControlLogin.razor всё ещё без show/hide (autocomplete там уже есть через UserAttributes-словари). Если аудит intends их — отдельный батч.
- В реестре: PB-05 → `закрыт (#621)`.
- План продолжения: батч 5 (состояния PB-13…17), далее батчи 6–11 по реестру.

## 2026-12-19 — UI/UX-аудит: батч 5a (состояния PB-13/PB-15 — загрузка/пустота)

- Реализован PB-13 (высоко, flash-of-empty): все пять поверхностей подтверждены реальными в текущем коде и исправлены. Добавлен one-shot `_loading`-флаг (init true, сбрасывается в конце OnInitializedAsync) + `<LoadingState />` во время загрузки; empty/«no permission»/«off»-состояния появляются только после завершения загрузки. Поверхности: ContextCostReport (блок «No tasks» из аудита), AgentProviderConnections («No connections yet.» до ListConnections), Settings (аутентификатор «off» + пустой chat-model select), Admin/Security (ложный «no permission» + «TOTP not enabled» во время AdminGate/TotpStatus), Agents («No project available»/«No template selected»/«0 models»). Механизм подтверждён по исходникам Blazor ComponentBase: RunInitAndSetParametersAsync вызывает StateHasChanged, когда OnInitializedAsync уступает поток → промежуточное empty-состояние рендерится.
- Реализован PB-15 (средне): Backlog/Board/Dashboard — hand-rolled `MudProgressLinear` заменён на `<LoadingState />` (guard уже существовал). ContextCostReport:14-17 из аудита — **не воспроизводится**: эти строки — error `MudAlert`, файл не менялся с 2026-12-09 (до аудита), hand-rolled loading-разметки нигде нет; получил PB-13 guard, так что тоже использует общий loader (сообщено честно, не форсировалось).
- Паттерн следует существующему (Reports.razor, ~20 страниц): `_loading` → `<LoadingState />` (= `Shared/BeaconLoader`, div.beacon-loader role="status"); Reload() в event-handler'ах флаг не трогает (только initial load). Novoго loading UI/CSS/строк нет → resx не тронут.
- Judgment call: Settings.razor — per-panel guards (аутентификатор + chat-форма) вместо full-page обёртки, чтобы статичная вкладка Preferences (тема/часовой пояс, без handler-данных) оставалась видимой во время загрузки. Точнее, чем full-page guard; cold review не возразил.
- Тесты: LoadingStateSurfaceTests (10) — gated-auth паттерн (GatedAuthenticationStateProvider): arm gate → Render → страница блокируется на первом auth await → Blazor рисует промежуточное состояние → assert .beacon-loader присутствует + empty/false-состояние отсутствует → Release() → WaitForAssertion загруженного состояния. Все поверхности покрыты (Settings утверждает обе панели + что Preferences остаётся; Security зеркалит ControlPlaneAuditAuthorizationTests с claim isAdmin=true, нужным для DatabaseAdminGate).
- Проверка: build 0 errors; формат-верификация exit 0; новые тесты 10/10; полный прогон 506/473/33 = базовая линия (496/463/33) + 10 новых тестов, все прошли; 33 средовых сбоя (Docker/Postgres) не изменились.
- Cold review 5a (изолированный агент, нейтральный шаблон): 0 подтверждённых регрессий. Построчный аудит failure-shape 9 (stuck loader): `_loading = false` выполняется на всех нормальных выходах (успех, Result-failure, unauthorized-ветка Security); единственные пути с `_loading=true` — два `_blocked`-редиректа Security, которые скрывают область + forceLoad-навигация — stuck-поверхности нет. Исключения прокидываются (circuit завершается / route-level error boundary) — идентично до и после диффа. Ревьюер прогнал тесты (10/10) + сверил assertions с resx/сигнатурами.
- Наблюдение (предсуществующее, вне scope 5a): по cold review, дублирующиеся недостижимые блоки `if (!current.Success)` в Backlog.razor (~134-138) + Board.razor (~131-135) — dead code, без наблюдаемого эффекта; кандидат на будущую очистку (в 5a не включался).
- В реестре: PB-13, PB-15 → `закрыт (#622)`.
- План продолжения: батч 5b (PB-14 прогресс создания проекта), затем 5c (PB-16+17 тихие отказы), далее батчи 6–11 по реестру.

## 2026-12-19 — UI/UX-аудит: батч 5b (PB-14 — прогресс создания проекта)

- Реализован PB-14 (высоко, «~20 с опроса без прогресс-индикатора») — подтверждён реальным в текущем коде. В `Features/Projects/New.razor` при «Initialize on device» `Create()` привязывает runtime → EnqueueCommand(InitProject) → `WaitAsync` опрашивает `GetCommand` до 40×500ms ≈ ~20с бюджет (таймаут для медленного/offline девайса; исправный online-демон завершается за секунды — «~20с» из аудита это slow-кейс, а не фикс. стоимость). Во время ожидания единственной обратной связью была disabled-кнопка с подписью «Create» — без прогресс-бара, без статуса и без ре-рендера внутри цикла (Blazor не рендерит посреди async-handler'а). Соседний poll в Settings→Workstations уже показывал прогресс (InvokeAsync(StateHasChanged) на каждую итерацию + progress UI) — паттерн в репозитории существовал, на странице создания его не было.
- Фикс (только presentation — poll/handler/API логика не тронута): indeterminate `MudProgressLinear` + caption-фаза под кнопкой, пока `_saving` (паттерн TaskAttachmentsPanel/Workstations). Текст фазы отражает **реальный** статус команды из БД на каждой итерации: «Создание проекта…» → Pending: «Ожидание рабочей станции…» → Running: «Инициализация проекта на рабочей станции…», каждый раз с `await InvokeAsync(StateHasChanged)`. `_saving`/`_savingPhase` сбрасываются в `finally` — все exit-пути (валидация, ошибка create/attach/enqueue, ошибка чтения команды, cancelled, failed, 40-iter timeout, исключение, успех) чистят индикатор.
- Локализация: 3 новых ключа (`CreatingProject`, `WaitingForWorkstation`, `InitializingProjectOnWorkstation`) в нейтральный Web.resx + ru/de/ja/zh (UTF-8 no BOM, CRLF). LocalizationParityTests 22/22 зелёные.
- Тесты: NewProjectProgressRenderTests (2) — реальные handler'ы против shared SQLite, демон через domain Claim()/Succeed(): (1) прогресс-бар + фаза «Ожидание рабочей станции» видны во время ожидания, submit disabled; после Succeed → индикатор исчез, кнопка re-enabled, проект персистентен. (2) caption следует реальному переходу Pending → Claim() → «Инициализация…» — доказывает, что индикатор следит за реальным статусом, не decorative. Существующие New-project тесты прошли.
- Проверка: build 0 errors; формат-верификация exit 0; полный прогон 508/475/33 = базовая линия после 5a (506/473/33) + 2 новых теста, все прошли; 33 средовых сбоя (Docker/Postgres) не изменились.
- Cold review 5b (изолированный агент, нейтральный шаблон): 0 подтверждённых регрессий. Все exit-пути Create() идут через try/finally (New.razor:397-401), чистящий _saving+_savingPhase; caption выводится из статуса, прочитанного в той же poll-итерации, терминальные статусы возвращаются до трога caption'а. Ревьюер прогнал тесты (NewProjectProgressRenderTests + NewProjectRenderTests 5/5, LocalizationParity 22/22, FolderPicker 4/4) + сверил disposed-component render-вопрос с исходниками aspnetcore (Renderer.AddToRenderQueue — no-op для disposed). Три кандидата отклонены с обоснованием.
- Наблюдение (предсуществующее, вне scope 5b, shape 1 — silent success): `New.razor:332` — если «Initialize on device» отмечен, но (clearable) селектор девайса очищен или у workstation нет `projectsRoot`, блок attach/enqueue/wait полностью пропускается, а flow всё равно показывает success-toast + navigation — на workstation ничего не ставилось, ошибки нет. Идентично на parent-коммите → не регрессия 5b. Disposition: **отложен** — нужно продуктовое решение (warn vs block) + собственные тесты; не фолдилось в 5b (scope discipline). Кандидат на будущий батч/решение.
- Coverage-заметка (не дефект, от cold review): error/timeout выходы WaitAsync чистятся finally по code-inspection, без отдельного теста; finally-размещение делает это low-risk. При желании один тест на timeout/read-failure выход закрыл бы петлю (опционально, не блокер).
- В реестре: PB-14 → `закрыт (#623)`.
- План продолжения: батч 5c (PB-16+17 тихие отказы), далее батчи 6–11 по реестру.

## 2026-12-19 — UI/UX-аудит: батч 5c (PB-16+17 — тихие отказы)

- PB-17 (низко, «тихо проглоченные JsonException в косметических путях») — подтверждён реален в обе стороны. Workstations.razor `ApplyClientUpdateProgress`: пустой `catch (JsonException)` внутри poll-цикла клиентского апдейта 500ms (до ~660 итераций на команду) — повреждённый progress-payload проглатывался без следа. ProjectManage.razor `ProjectDescriptionSnapshotMarkdown`: `catch (JsonException) { return string.Empty; }` — повреждённый snapshot истории описания гасил превью этой ревизии без лога.
- Фикс PB-17 (только логирование — деградация не изменена): Workstations — `@inject ILogger<Workstations>` + `LogWarning` с DeviceId/CommandId, дедуп по команде через новое поле `_clientUpdateProgressLoggedCommandId` (зеркалит per-command cache `_commandErrorMessages` в том же файле — poll-цикл не флудит лог); ProjectManage — парсер стал нестатическим (принимает `ContentVersionDto`), `LogWarning` с VersionId/Revision-контекстом, по-прежнему возвращает `string.Empty` (пустое превью только для этой ревизии).
- PB-16 (средне, «клик при отказе по правам молча ничего не делает») — **не воспроизводится** во всех 4 локациях аудита (аудит был статическим, приложение не запускалось; проверял по текущему коду). TaskDetail OnToggleStep/OnDeleteStep: guard `if (!_canManageTaskSteps) return` недостижим — TaskStepsPanel рендерит toggle/delete только `@if (CanManage)`, иначе read-only статус-текст (уже покрыто TaskDetailRenderTests). TaskDetail OnDeleteTask: кнопка обёрнута в `@if (_canDeleteTask)` (TaskDetail.razor:457-461), guard :1899 недостижим из UI. Admin/Operators Remove/SaveRole: **не молчит** — GetOperatorAsync показывает warning-snackbar при отказе AdminGate («Operator role changes require a current TOTP unlock.» / «Only SystemAdministrator can manage operator roles.», :278-280); не-админы таблицу не видят вовсе. Agents DeleteCurrentTemplate: помеченный guard `if (_templateId is not { } id || _userId == Guid.Empty) return` — вообще не permission-check; реальный гейт `_canManageProxy` скрывает Reload/Unload (:200-207) + hint GovernanceOwnerAdminOnly (:210-213); серверное зеркало (ReloadProxyHandler) возвращает Forbidden. Форсировать error-сообщения в недостижимые guard'ы = нарушение scope discipline — вместо правки prod-кода добавлены регрессионные тесты, пинящие видимый фидбек.
- Тесты (новые): OperatorRoleDenialFeedbackTests (1) — SystemAdministrator без TOTP-элевации жмёт Remove → warning-snackbar появляется, confirm-диалог нет; потребовался OperatorsControlTestHost (bUnit не применяет `@layout` при прямом рендере — провайдеры MudDialogProvider/MudSnackbarProvider из ControlLayout должны быть в том же render tree; паттерн как у существующих *DialogTestHost). GovernanceAffordanceRenderTests +1 — Member видит read-only hint, кнопки Reload/Unload отсутствуют. ProjectManageCorruptSnapshotTests (1) — 2 версии истории описания, старый ContentJson портится raw SQL UPDATE, заглушка ILoggerProvider ловит warning.
- Проверка: build 0 errors; формат-верификация exit 0; новые тесты 1/5/1; регрессии SettingsRenderTests 12/12, DeletedContentRenderTests 5/5, TaskDetailRenderTests 21/21; resx не менялись.
- Cold review 5c (изолированный агент, нейтральный шаблон): **0 находок** (0 регрессий, 0 pre-existing, 0 unverified) — проверенный пустой результат, не пропущенное ревью. Ревьюер собрал тест-проект, прогнал 3 затронутых класса (7/7) + весь namespace `ProjectBeacon.Web.Tests.Bunit` как регрессионный sweep (260/260); репозиторий не тронут. По каждой форме отказа дало конкретное исключение: лог-сообщения существуют только в новых prod-строках → без диффа capture-список пуст + тесты падают; guard дедупа читается/пишется только внутри catch (каждая новая команда логируется); ветка Workstations достижима только через data fault (progress-эндпоинт валидирует JSON перед persist) — то есть именно сценарий аудита. Второстепенное наблюдение (не дефект): новые тесты используют `cut.WaitForAssertion` без явного таймаута (дефолт bUnit 1s) — тот же паттерн у существующих тестов, все прогоны зелёные.
- Наблюдение (для батча 6): у кнопки «Remove» в Operators.razor нет resx-ключа (`@L["Remove"]`) — рендерится литеральный «Remove» (существующий пробел локализации, PB-33 scope; в 5c не трогалось).
- В реестре: PB-17 → `закрыт (#624)`. PB-16 → `не воспроизводится (#624)` (регрессионные тесты добавлены, prod-код не менялся).
- План продолжения: батч 6 (PB-33/35/36 локализация: ~170 строк Admin/Billing, остаточный хардкод, clamp de/ja заголовков; сюда же недостающие resx-ключи PB-59 ×5 языков), далее батчи 7–11 по реестру.

## 2026-12-22 — Zero-warnings program resumed: wave 1 (BL0012 / BL0016 / CS4014 / AD0001)

- Resumed the zero-warnings program batch 1 (#613, 2026-12-18) left with "the remaining warning families (BL0013 auth-state subscriptions, xUnit1051, …) stay for later batches." Fresh baseline inventory from a clean worktree (16 projects, all net11.0); wave 1 clears 12 unique warnings across four mechanical families, leaving 583 unique. The program is organized into six waves: W1 mechanical families (this PR), W2 BL0013 + CS0618, W3/W4 nullable (prod, then tests), W5 xUnit1051, W6 CI enforcement (TreatWarningsAsErrors) + docs.
- BL0012 (3): Bootstrap.razor and Recover.razor keep their pre-await `StateHasChanged()` behind a justification pragma — the call paints the loading spinner while the HTTP request is in flight. The analyzer treats the call as redundant for a yielding async handler, but removing it would need a gated-mock test confirming the spinner still paints, so it is kept for this wave (removal = follow-up candidate). ChatPartView.razor's post-await call had no yield before handler end and was genuinely redundant — removed. BL0016 (5): ChatPane.razor (initial scroll, jump-to-latest, follow-latest probe, scroll-to-question) and BillingInvoicePrint.razor (`window.print`) guard JS interop with the repo's established three-catch convention (JSException / InvalidOperationException / JSDisconnectedException). CS4014 (3): two bUnit dialog test files now `await cut.InvokeAsync` around `ValueChanged.InvokeAsync` — deterministic field-set-before-click ordering instead of fire-and-forget. AD0001 (1): `NoWarn` scoped to API.csproj — the SDK-bundled RouteHandlerAnalyzer throws a NullReferenceException on this project's valid route handlers (upstream dotnet/aspnetcore#56831, #61319); neither trigger shape is present (all 222 Map* registrations are plain method groups — no generics, no `dynamic`), so there is no code-side fix. The csproj comment records the trade-off (it hides all analyzer crashes in this project) and the revisit condition (SDK updates).
- Two independent cold reviews (isolated agents, neutral template, failure-shape checklist). Pass 1 found two real defects in the wave's own BL0016 guards: jump-button visibility (`_showJump = false`) and the initial-scroll flag (`_initialScrollPending = false`) were set before JS interop calls the new guards swallow — a failed `BeaconChat` load would dead-end the chat scroll UI (button gone / conversation pinned to oldest, no retry); at the base commit the same events crashed the circuit, so the guards traded a crash for a silent stale state. Fixed by moving both state changes after the successful call (the initial-scroll flag stays armed on failure → the next render retries). Pass 2 on the updated diff: 0 findings, including a hand-traced JumpToLatest-vs-ScrollFollowAsync interleave under WebSocket message ordering.
- Verification: full `--no-incremental` rebuild 0 errors with exactly these four families gone and every other family byte-identical to baseline; `dotnet format --verify-no-changes` (minus xUnit1051) exit 0; DialogCancelDuringSaveTests + RenameChatSessionDialogInteractionTests 9/9; full Web.Tests 518/30 — identical to the environmental Postgres-failure baseline (same names as prior waves). CI green on the head (run 51036414245). Remaining after wave 1 (583 unique): xUnit1051 451, CS8602 54, BL0013 44, CS0618 14, CS8604 10, CS8600/CS8605 3 each, CS8601/CS8603/CS8621/CS8714 1 each. Next: wave 2 (BL0013 NoWarn with the 60s-revalidation justification + CS0618: 10× `ExecuteSqlInterpolatedAsync`→`ExecuteSqlAsync` rename, 4× `CustomMcpServer` legacy-shim pragmas).

## 2026-12-22 — Zero-warnings wave 2 (BL0013 / CS0618)

- Wave 2 clears 58 unique warnings across two families (583 → 525 remaining). BL0013 (44, all Web): suppressed project-wide via NoWarn in Web.csproj rather than 44 per-file pragmas — the app resolves auth state through CircuitRevalidatingAuthenticationStateProvider, which revalidates each circuit against live account/membership state on a 60s tick and force-signs-out on failure (CircuitTenantRebindHandler also revalidates on every reconnect), so the analyzer's subscribe-to-AuthenticationStateChanged guidance is mitigated centrally. The csproj comment records the justification and the remove-if-provider-dropped condition.
- CS0618 (14): 10× ExecuteSqlInterpolatedAsync→ExecuteSqlAsync rename (tenant-GUC rebind in ProjectRuntimeHandlers, pg_advisory_xact_lock upload serialization in DatabaseAttachmentService, test seeding in OrganizationDataExportTests / ConcurrencyPostgresTests). EF Core 11 obsoleted the interpolated variant in favour of ExecuteSqlAsync, implemented as ExecuteSqlRawAsync(sql.Format, sql.GetArguments(), ct) — byte-identical parameterization, so the rename is mechanical and the security-critical RLS/lock SQL is unchanged. The other 4 are CustomMcpServer references (the [Obsolete] legacy persisted-config shim: McpCatalog.Build / FromLegacy + its test), kept behind targeted pragmas; migrating persisted configs to the typed Local/RemoteMcpServer form is a data/schema decision tracked as a follow-up.
- Verification: full --no-incremental rebuild 0 errors, exactly BL0013 ×44 + CS0618 ×14 gone with every other family byte-identical to the post-wave-1 baseline (583 → 525); format style gate exit 0; McpCatalogTests 4/4. Postgres-dependent rename paths (RLS GUC, advisory lock) are covered by CI. Isolated cold review: 0 findings — the reviewer independently confirmed ExecuteSqlAsync's byte-identity against EF Core 11.0.1 source and XML doc, and traced the BL0013 revalidation chain (provider registration → live DB revalidation → ForceSignOut → reconnect rebind) end to end.
- Pre-existing observations surfaced by the review (not regressions, no action in this wave): the finally-block GUC restore awaits with the caller's token, so a cancelled request can leave the session GUC bound until Npgsql pool-reset clears it (unverified); CircuitTenantRevalidation.RevalidateAsync deliberately keeps the session on transient DB failure (fail-closed scope, retry next tick); the two pre-existing per-file BL0013 pragmas (CircuitTenantRebindHandler, TaskDetailState) are now redundant with the project-wide NoWarn (cosmetic). Remaining after wave 2 (525 unique): xUnit1051 451, CS8602 54, CS8604 10, CS8600/CS8605 3 each, CS8601/CS8603/CS8621/CS8714 1 each. Next: wave 3 (nullable prod, ~22 CS86xx).

## 2026-12-22 — Zero-warnings wave 3 (production nullable CS86xx)

- Wave 3 clears the production nullable-reference CS86xx family — 22 warnings via 21 minimal edits across 13 files (Application 4, Cli 4, Infrastructure 1, Web 4); 525 → 503 remaining. No intended behavior change: the hunks are null-forgiving `!` on paths a parent guard already proves non-null, `await (X?.M() ?? Task.CompletedTask)` replacing `await X?.M()` (which already awaited null synchronously), annotation-only `JsonNode?` / nullable-parameter changes, and two guards that can only turn a would-be crash into a handled path.
- The two defensive guards: ChatPartView `JsonNode.Parse(Part.Body ?? "")` — a null body previously threw ArgumentNullException that the `catch (JsonException)` does not trap (render crash); Parse("") throws the caught JsonException, so the question renders without its form, matching the file's existing `?? ""` pattern elsewhere in it. GitHubLandingMergeExecutor `actualMergeTreeSha is not null &&` before IsGitSha — a null sha now returns false (refuse) instead of dereferencing value.Length. ReadinessHandlers' `if (existing is null)` is logically identical to the `if (inserted)` it replaces (assigned from that same expression one line above; `inserted` still drives the DbUpdateException insert-race recovery unchanged).
- Verification: full `--no-incremental` rebuild 0 errors with the production CS86xx family gone — every remaining CS86xx is in test projects (52 unique across 18 `*Tests.cs` files: Application.Tests 11, Cli.Tests 3, API.Tests 2, Web.Tests 2); `dotnet format --verify-no-changes` (minus xUnit1051) exit 0; targeted tests green — Application 1649, Infrastructure 161, Cli 943, and an isolated bUnit run over the changed Web component/state classes 18/18. The only suite failures are environmental and pre-existing (Cli `GitPublish_*` needs GitHub CLI auth; Web `*HttpTests` need a Postgres app-role connection via `.env`), neither present in the review worktree, and no changed file appears in those stack traces.
- Isolated cold review (author intent withheld; template + two paths only): 0 findings — the reviewer traced every `!` to its non-null invariant (Result<T>.Ok returned only after a null guard; GitValue pairs a non-null Error with a null Value; Behind>0 implies UpstreamRef non-null; the Prelude renders only in the else of `State.Task is null`) and confirmed the `?? Task.CompletedTask` and guard hunks are runtime-identical or strictly safer. Remaining after wave 3 (503 unique): xUnit1051 451, CS8602 43, CS8604 3, CS8605 3, CS8600/CS8603/CS8621 1 each. Next: wave 4 (nullable tests, 52 CS86xx across the 18 test files above).
