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
- Customer Organization Management was not found as a dedicated Web route; operator services/Control Plane contain organization provisioning and lifecycle operations. Customer-level operations require API/permission verification before UI design.
- MainLayout's current Command Palette filters known navigation commands; it is not full-text search across project data.
- Customer access uses a layered authorization model: `[Authorize]` is the coarse page gate; `AuthorizationService` checks resource/action, tenant/project scope and active organization lifecycle. Organization Owner/Admin inherits project administration; Organization Member does not automatically gain project membership. Project Member receives a narrow action allowlist rather than generic CRUD.
- Existing customer organization API is partial, not absent: org list/get/update, org invite create/list/revoke and ZIP export exist. Customer-facing Org profile/management page and org-member list/change/remove API were not found. The `/projects/new` wizard can create a new Org for the authenticated caller; invite-only deployment restricts account registration, not this authenticated Org-creation handler.
- Customer Billing visibility is limited to active organization Owner/Admin and invoice service is read-only. Control Plane operator access is separate: the DB-backed AdminGate reloads role/disabled/TOTP/permissions; Support/Billing/Auditor permissions differ; privileged actions need elevation.
- Target-authorization deviation: direct `AddProjectMemberHandler` enforces `CanAddMemberAsync` (Project Admin cannot grant Owner; tests assert Forbidden), but project invite creation checks only Project Administer and acceptance applies the saved Owner role without rechecking inviter authority. The organization invite path similarly allows Org Admin to issue Owner invites under generic Org Administer, despite the target matrix reserving Owner grants to Owners. Recorded as P1 authorization-contract consistency issue; not changed in UI PR #275.
- Project member surface is incomplete: `ProjectMembersPanel` lists members and handles invites/revokes but has no remove-member action. API `DELETE /v1/projects/{projectId}/members/{userId}` and `RemoveProjectMemberHandler` exist. No member role update endpoint/handler was found; direct add rejects existing membership, so remove+re-add is not an explicit role-change workflow. Added as P1 functional gap.
- The project and org Owner invite paths both deviate from the target matrix; operator TOTP elevation is a separate control-plane concern and is not used as the customer invite policy comparator. The target rule requires Owner-only ownership grants; tests need to cover Project Admin/Owner and Org Admin/Owner at invite creation and redemption, including an inviter demoted after issuance.
- Direct-add is also under-permissive in one inherited-role case: `GetActorRoleAsync` returns an explicit project role before checking the organization role. An Org Owner with a direct Project Member/Admin role can therefore pass inherited Project Administer but fail the special Owner-grant check. The target matrix allows Org Owner ownership control across org projects; tests should cover Org Owner with no project membership and with explicit lower project role.
- Project roster access is a contract mismatch, not a confirmed cross-tenant vulnerability. The HTTP route and Blazor component call `GetProjectMembersHandler` without an actor check, so a regular member can see the roster (including emails) within their own project. The current-behavior matrix documents RLS-scoped roster reads as allowed; the target matrix says PA/OA only; `AuthorizationService` also classifies `ProjectMember/Read` as manager-only. Decide one rule and align the current/target matrices, handler, route, UI and tests. Invite/revoke controls should be hidden from regular members because handlers deny those actions.
- Project Settings exposes Save Project/Delete Project for all project viewers even though the corresponding update/delete Application handlers require Project Administer. ProjectMembersPanel similarly exposes Invite/Revoke for ordinary members although the handlers reject them. These are UX affordance mismatches; hide controls for unauthorized roles.
- ProjectLabelsPanel exposes Create/Edit/Delete to all project viewers. Application Label write handlers (`CreateLabelHandler`, `UpdateLabelHandler`, `DeleteLabelHandler`, `AddLabelPathHandler`) have no actor parameter or AuthorizationService checks. Current-behavior matrix notes the no-role-gate state, while target matrix reserves taxonomy management for PA/OA. Recorded as an implementation gap against the target policy; confirm before adding enforcement.
- Project folder binding is not in the same category: `AttachRuntimeHandler` uses device-owner-aware checks and target policy permits a member to attach their own workstation in allowed cases. Avoid applying one blanket Admin-only flag to all Project Settings controls.
- Decisions/Context have the same kind of governance affordance mismatch: Members may create Decision/Constraint proposals and continue normal Context editing, but Accept/Deprecate/Supersede, Activate/Reject and Decision/Constraint restore handlers require Project Administer. The pages previously rendered those lifecycle controls without a governance flag. Separate UI fix is PR #282; member proposal creation and ContextSection member workflows remain visible.
- Project hierarchy UX has an additional gap: `CurrentProjectLookup.ForUserAsync` supports inherited Org Owner/Admin access to a project without direct `ProjectMember`, but `ListMyProjectsHandler` builds the non-System-Admin list from direct `ProjectMembers` only. This can leave a legitimately managed project absent from the settings project list/switcher.
- `/projects/new` always calls `CreateOrgHandler` and then `CreateProjectHandler`; the UI has an Org name field but no existing-Org selector. `CreateProjectHandler` already supports creation inside an existing Org after `Org + Administer`. The user therefore cannot create a second project inside an existing Org via the current wizard; it silently creates a separate Org instead.
- Dashboard, Reports, workstation diagnostics and Control Plane Operations have different responsibilities and should not become one monitoring page.

### Applied UI work — PR #275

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

1. Finish exact-head CI for PR #274, #281, #282 and #283; do not merge on a partial or older run.
2. Perform desktop/tablet/mobile browser verification for Project Settings, Decisions, Context and Roadmap, including keyboard, dialog, scroll ownership and screen-keyboard behavior.
3. Project/Organization Owner invite and roster authorization was merged in PR #289. Label taxonomy write authorization is being completed in PR #294; do not mark as complete until exact-head CI and merge succeed.
4. Complete route-by-route control visibility audit, then continue Chat consolidation only after parity tests and shared session/controller design; retain Dock context and waiting-task attention.
5. Keep missing Organization UI/member API, existing-Org project creation, inherited-project discovery, full-text search, notifications and Delivery overview as explicit gaps; do not simulate missing backend capabilities in UI.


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
- PR remains open; it is not treated as merged product functionality.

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
- PR remains open; CI was still running at this journal update.

## 2026-12-04 — membership and Owner-invite authorization follow-up

### Confirmed policy and implementation
- The target contract is now applied consistently: only Project/Org Owners and Admins (including inherited Org Owner/Admin for projects) may read the project roster or manage membership/invitations. Ordinary Project Members do not receive other members' Login/Email data through the roster endpoint or Blazor UI.
- Project Admin may invite Member/Admin, but only a Project Owner, inherited Org Owner, or system administrator may grant Project Owner. Org Admin may invite ordinary Org roles, but only Org Owner or system administrator may grant Org Owner.
- Both accepting a pending Owner invite while already authenticated and registering a new account with an invite token revalidate the inviter's current enabled account and Owner/system-admin authority. An invite issued before the inviter was demoted is rejected.
- The strongest applicable role now wins when checking inherited project ownership: an Org Owner's Owner role is not masked by a lower direct ProjectMember role.
- Project Members UI includes a remove action for users the actor may remove; the server's CanRemoveMemberAsync policy remains the enforcement point. No member-role update workflow is introduced here.
- The tenant-filter allowlist preserves the current merged ProjectQueries.cs count of 15 and updates only the LoginHandlers, AuthorizationService, and InviteHandlers counts/justifications that changed in this work.

### Implementation branch
- Rebased branch: fix/project-member-authorization-rebased-2026-12-04.
- Based directly on current main after PR #281 and PR #286, avoiding conflicts with the Project Settings member-permission parameters.
- Adds actor-aware GetProjectMembersHandler authorization and API propagation, plus the same authorization in the Blazor panel.
- Adds Owner invite grant/revalidation rules for Project and Org invites, covering both logged-in acceptance and registration.
- Adds tests for roster access, role grants, inviter demotion and registration bypass prevention.
- Updates authorization and endpoint documentation to show the enforced contract.

### CI and merge status
- The branch has not yet been merged. Treat the policy as implemented in the PR branch, not yet as released functionality.
- Exact-head CI is required on all three platforms before merge. No local .NET build or browser screenshot is claimed.
- The separate label taxonomy authorization change is carried by PR #288 and also remains subject to exact-head CI.


## 2026-12-04 — label taxonomy write authorization (rebased)

- PR: https://github.com/vitalyKl/ProjectBeacon/pull/294
- Branch is based on current `main` after PR #289, to retain the merged member roster and Owner-invite authorization.
- Application write requests carry the authenticated ActorContext. CreateLabel uses `Label/Create`; UpdateLabel and AddLabelPath use `Label/Update`; DeleteLabel uses `Label/Delete`. All are enforced by the existing Project Administer policy.
- API AddPath forwards `HttpContext.GetActor()` and returns the handler's Forbidden response rather than forcing NotFound.
- Project Settings passes the authenticated actor and `_canManageProject` permission to ProjectLabelsPanel. Members retain read access; create/edit/delete controls are not rendered without Project Administer.
- Regression tests cover Project Member denial and Owner success for all mutation paths; bUnit verifies read visibility and mutation affordance visibility. Release-scope delete-conflict coverage remains actor-aware.
- Authorization matrix, endpoint classification, feature documentation and this audit plan now reflect the implemented policy.
- No migration, new permission semantics, Control Plane, runtime, task execution or SaaS changes. CI is pending on the rebased PR head.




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
- **Open tenant-scope contract mismatch:** an Org Member who also has a ProjectMember in the active Org can read the profile; an Org Member with no project membership cannot currently establish an Org-only tenant scope. `CurrentProjectLookup.ForUserAsync`, `TenantIsolationMiddleware.ResolveAuthenticatedAsync` and `CircuitTenantRevalidation` intentionally reserve no-project Org-only scope for Org Owner/Admin. The target authorization matrix nevertheless lists Org Members as readers of Organization metadata. PR #301 does not broaden this boundary; resolve it separately with explicit tests proving project data remains fail-closed if Org-only Member scope is introduced.
- Added EN/DE/JA/RU/ZH resources and BUnit coverage for Owner/Admin/Member page affordances, self-leave visibility, project-only member denial, and shell navigation.
- New Org provisioning is intentionally not exposed in customer UI. Invite-only SaaS provisioning remains operator-managed; the page does not introduce global account or Control Plane actions.
- CI has been re-triggered after the latest navigation, tenant-context and self-leave changes. No local .NET build or browser screenshot is claimed.

### Phase 5 status
- Customer Org member list/change/remove API: merged PR #299.
- Project discovery and create-in-existing-Org UX: merged PRs #285/#286.
- Label taxonomy authorization: merged PR #294.
- Project/runtime inherited organization access: merged PR #298.
- Project Settings tabs: merged PR #300.
- Customer Organization UI: PR #301, latest exact-head CI pending.
- Still required after CI: browser verification on desktop/mobile, including active-Org context with and without a current project, Owner/Admin/Member affordances, invitation workflow, self-leave/last-Owner rejection, export download and route/title/Command Palette navigation.
