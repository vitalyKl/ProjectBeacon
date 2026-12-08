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
- `DELETE /v1/projects/{projectId}` is Human-only at the API boundary, but `DeleteProjectHandler` currently authorizes `ResourceType.Project + AuthAction.Administer`. `AuthorizationService.CanManageProjectAsync` allows either Org Owner/Admin or Project Owner/Admin, so the current implementation is broader than the accepted lifecycle contract (Org Owner or System Admin only).
- The Project entity has no lifecycle/deletion fields. The handler blocks deletion if any Release row exists. Without Releases, it explicitly deletes TaskDependencies, Decisions, ContextSections and Constraints before deleting the Project; FK cascades remove Tasks (and their Comments/Steps/dependencies), Labels, ProjectMembers, ProjectInvites, ApiTokens, ProjectRuntimes and other configured dependents. A hard delete therefore destroys recoverable content and credentials, not just the project shell.
- ProjectRuntime is only a server-side (ProjectId, DeviceId, LocalRoot) binding; the delete handler does not send local filesystem cleanup commands. However, `WorkstationCommand.ProjectId` is not a Project FK and `WorkstationCommand` is not covered by the project-scoped query filter/RLS table set. The current deletion handler neither cancels Pending commands nor requests acknowledged stop of Running commands. An already queued/running workstation command can therefore outlive the parent Project row; the release mutation coordinator serializes project mutation but does not itself stop that command.
- Normal EF project-scoped filters only compare `ProjectId` and organization lifecycle; they do not check a Project deletion state. PostgreSQL RLS policies for project-scoped tables compare the `app.tenant_project_id` GUC, and child-table policies check only parent-row existence. They do not test whether the owning Project is deleted. A future `DeletedAtUtc` field alone would not hide retained task/context data from all API/MCP paths; both EF filters and RLS policies must enforce active-project visibility.

### Accepted product contract
- "Delete project" removes it from the active Beacon workspace; it does not delete any local directory, Git repository, worktree or user file on a PC.
- The server soft-deletes the project and retains all Beacon project data for **30 calendar days**. During this period the project is hidden from normal lists and all project mutations/execution are blocked; the authorized owner can restore the project and its retained state.
- Only the **Organization Owner or System Admin** can initiate project deletion/restoration. Project Owner/Admin and Org Admin do not receive lifecycle override merely from `Project/Administer` or `Org/Administer`.
- Soft-delete is allowed even when Release history exists; release candidates, releases and audit-relevant project state remain available for the recovery window.
- While deleted, no new project API/device commands or pipeline runs are accepted. No filesystem cleanup command is sent to any workstation. User-owned local folders, worktrees and repositories remain untouched.
- At or after `DeletedAtUtc + 30 days`, a server-side purge permanently deletes Beacon-held project data and dependent records. Audit/security retention follows its own separate policy and must not preserve project content.
- Restore reactivates the Beacon project and its retained domain data. Credential and invitation state must be reviewed as part of implementation; deleted projects must not silently accept new work while in Trash.

### Implementation and verification still required
- Add lifecycle metadata with an immutable deletion timestamp/actor and an exact purge deadline; use a concurrency guard for delete/restore/purge races. Keep the Project row and all dependent domain rows during the 30-day recovery window.
- Change authorization from generic `Project/Administer` to an explicit Organization Owner or System Admin lifecycle check. Add Human-only Trash/list/restore endpoints and owner-facing UI; Project Owner/Admin and Org Admin must be denied.
- Extend the Project query filter and every `IProjectScoped` EF filter to exclude deleted projects, and update PostgreSQL RLS policies so direct project-scoped tables require an active parent Project. Check child-table policies (TaskComments, TaskDependencies, DecisionTasks) through their parent visibility. Do not rely on EF query filters alone.
- Preserve Releases and candidate snapshots during soft-delete; Release history must not block it. Restore must recover the same project, members, tasks, content history and release evidence.
- Define reversible credential semantics before implementation: existing Project API tokens must not authenticate while the project is in Trash; pending invites must not be accepted or newly issued. Decide whether tokens are suspended and reactivated on restore or permanently revoked and require reissue. Do not silently restore access to expired/rotated credentials.
- At soft-delete, prevent new enqueue/claim/execution for the project, immediately cancel Pending workstation commands with completion effects, and request stop/ack for Running commands. The stop/ack protocol is separately unimplemented; do not claim a running process stopped or purge active work based only on token invalidation. Do not delete ProjectRuntime local folders/worktrees or send device cleanup commands.
- Add a scheduled, idempotent server purge after the exact retention deadline. Purge all Beacon-held project data and dependent records transactionally/batched, including data that lacks direct Project FKs; keep operational/security audit retention under its separate policy without retaining project content.
- Tests: delete with/without Release history; exact role matrix; restore before deadline and reject restore after; purge exactly once under concurrent workers; project-wide EF/RLS invisibility; API token and invite rejection while deleted; no new enqueue/claim; pending command cancellation and running stop/ack; dependent history restored; local root untouched.

### 2026-12-06 — implementation-boundary verification
- **Authorization mismatch:** the current delete handler uses generic `Project/Administer`, which allows Project Owner/Admin and inherited Org Admin. The accepted lifecycle permission is narrower: only the owning Organization Owner or System Admin may delete/restore. This requires a dedicated lifecycle check, not reuse of generic project administration.
- **RLS and EF visibility:** 32 entities implement `IProjectScoped`; a Project.DeletedAt flag alone does not hide their rows. The custom Project filter currently scopes by OrgId, child EF filters use tenant ProjectId, and PostgreSQL permissive RLS policies combine with OR. A second permissive deleted-check policy will not restrict an older tenant policy. Use a combined tenant+active-project predicate or an explicit RESTRICTIVE policy with both USING and WITH CHECK, and provide only a narrow exact-project restore/purge path. Audit `IgnoreQueryFilters` consumers as a separate bypass inventory.
- **Workstation command boundary:** `WorkstationCommand` is device-scoped, not `IProjectScoped`, and is not included in the project RLS table list. `ClaimNextCommandHandler` selects by DeviceId; `ProjectRuntimeResolver` uses `IgnoreQueryFilters` without checking project lifecycle. Enqueue, claim and completion must serialize against the project lifecycle transition and recheck active project state; otherwise a queued command may start after the project is hidden.
- **Stop acknowledgement:** current cancellation helpers cancel Pending commands and revoke command-bound Harness tokens, but do not prove that a Running local process stopped. Token revocation prevents future authenticated API calls, not local file writes. Define an exact-generation StopRequested → daemon process/runtime abort → wait-for-exit → explicit acknowledgement handshake before the product claims that execution stopped or purges retained work.
- **Restore/purge invariants:** preserve the ProjectRuntime binding and user-owned device/root during Trash, but block API-token use, invite acceptance, command enqueue/claim, Pipeline/Chat/MCP and mutations. Pending commands must become terminal and never resume on restore. Running outcomes must be reconciled or remain explicitly unresolved. Purge must be idempotent and remove Beacon-held content after 30 calendar days while following the independent operational AuditEvent retention policy.
- **Required interleaving tests:** Delete vs ClaimNextCommand; Delete vs Enqueue/RunPipeline/GitSync/ReleasePrepare; late completion after delete; restore before/after deadline; concurrent purge idempotency; exact Org Owner/System Admin vs Project Owner/Admin/Org Admin role matrix; prove no workstation command touches local folders/worktrees or revokes the user-owned DaemonDevice itself.
- The full file-by-file implementation order, entity inventory, RLS caveats and test matrix are recorded in `docs/project-soft-delete-implementation-map-2026-12-06.md`. This remains a documentation/implementation map only; no lifecycle column, RLS migration, worker or stop/ack command was added.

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

- Verified project deletion directly in `DeleteProjectHandler` and `ProjectLifecycleTests.Delete_RemovesProject`: current behavior is physical deletion if there is no Release row, otherwise Conflict. Authorization is Project/Administer; no lifecycle state, restore route or purge worker exists.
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
- **Still open:** there is no generic daemon stop/ack protocol for arbitrary already-running commands. Never describe a database cancellation or token revocation as proof that the local process stopped.

### Next audit actions
- PR #323 (Context server contract), #321 (explicit workstation selection), #318 (runtime inventory UI/audit), #312 (runtime inventory UI) and #330 (effective-access runtime revocation) are merged.
- Complete PR #331 (shared CompileBrief/AGENTS export selector) after exact-head Linux/Windows/macOS CI.
- Add customer Context UI for Repo/Path/Task and NeedsReview/Reviewed actions.
- Define TaskId FK/backfill and Repo deletion/tombstone policies.
- Design a generic daemon stop/ack protocol for already-running commands; current credential revocation prevents future API calls but cannot terminate local processes.


## 2026-12-06 — Project-wide search audit

### Confirmed current state
- No project-wide search handler, API route or user-facing result surface exists in main.
- The existing Ctrl+K CommandPalette in ProjectBeacon.Web/Shared/CommandPalette.razor filters an in-memory list of localized ShellCommand navigation entries by Label/Group. MainLayout.Commands supplies page links; it does not query domain data.
- CodeIndex.Search / CodeSearch is a different facility: literal substring search through text files in the local working tree, scoped by optional repository-relative paths and bounded by a match cap. It is exposed through the MCP search_code tool in McpCodeTools; it does not search database records and is not a SaaS project content search.
- Current domain lists are independent and project-scoped: Tasks (Task/Read), Context (Context/Read), Decisions (Decision/Read), Releases (Task/Read plus Release Management enabled), and Reports (Report/Read). The Reports API route is Human-only. Context list/get exposes NeedsReview only to Human reviewers; non-human ContextRead actors see Reviewed sections only. Release list/get returns no data when Release Management is disabled.
- Searchable persisted text exists without introducing a second index: Task Title/Description/ReviewNotes; ContextSection Title/BodyMarkdown; Decision Title/Context/DecisionBody/Consequences; Release Name/Description/TargetVersion (and optionally TargetBranch); Report Title/BodyMarkdown. Do not search SnapshotJson, release command/result JSON, secrets, or local filesystem paths.

### Recommended v1 contract
- Extend the existing Ctrl+K interaction with a project-data results mode rather than creating another navigation surface. Keep existing static navigation commands as a separate group.
- Add one Human-only, exact-project-scoped search query/endpoint. Apply the relevant authorization for each source (Task/Read, Context/Read, Decision/Read, Report/Read; Releases also require the existing feature-enabled check). Never rely on the current project selection alone and never use IgnoreQueryFilters for the search itself.
- Search only the selected project. Use a normalized, bounded literal substring query (suggested 2–100 characters), a bounded page/result cap, and deterministic ranking: title prefix, title contains, then body contains; within each tier order by recent update/create time. Return only type, id, title, safe short snippet, status/review state where appropriate, and a route target; do not return full document bodies.
- Include Human-visible NeedsReview Context drafts with an explicit review-state marker; do not surface them to an Actor/API-token search. Respect the current Reports Human/ReportRead boundary and the ReleaseManagementEnabled gate.
- Initial sources: Task, ContextSection, Decision, Release, Report. Exclude comments, attachments, task Workspace sections, proposals, generated Agent Results, and source-code files from this first search contract. Those have different retention/provenance or their own local CodeIndex workflow and can be evaluated separately.
- Implement deterministic DB queries only; no RAG, embedding model, background indexing, or duplicate search store is required for v1. Add exact-project, per-source authorization, review-state, feature-flag, query-bound and result-cap tests.

### Open design details
- Decide whether search should use a single combined result cap or per-type caps and how empty-query suggestions should behave.
- Verify the production query plan on realistic tenant/project sizes before adding trigram/full-text indexes. A naive unbounded substring scan across every source is not an acceptable production implementation.


## 2026-12-06 — Unified Notifications / Attention audit

### Confirmed current state
- No persisted user-notification entity, notification query/command, read/unread state or customer notification feed exists in main. The repository tree contains no Notification/Attention entity or feature; the only notification service is the Web UI service below.
- UiNotificationService / IUiNotificationService is a MudBlazor Snackbar facade. It localizes operation success/failure, logs unexpected failures and emits transient UI messages; it is not a durable notification store and has no recipient, unread, dismissal or delivery semantics.
- The existing Proposal Inbox is a real workflow surface, not a notification feed. GetProposalInboxSummary counts Pending/Conflicted proposals, Proposed Decisions, Proposed Constraints and NeedsReview Context sections. Inbox renders those items and performs the relevant review actions. Keep this as the place where review is completed.
- MainLayout's single navigation badge is only the sum of those Inbox counts. It also shows the current live Pipeline task as a link and a fleet online/total status card. Those are independent status affordances, not persisted notifications or actionable event records.
- MainLayout refreshes the Inbox count on initial BindShell and navigation LocationChanged. There is no durable per-user unread state or event-driven update channel for the attention count in this shell path; counts can remain stale while the user stays on the same page.
- AuditEvents are operational/security audit records, not user notifications. Exposing them as a feed would mix internal event detail and access policies with customer-facing actions; do not repurpose AuditEvents directly.

### Recommended direction
- Add a persisted per-user notification/attention record that references an authoritative source (event type + target kind/id + project + safe route), rather than copying the full source payload. Make producer operations idempotent and define recipient resolution per event category.
- Separate notification state from workflow state: notifications have recipient/read/dismissed state; the source entity remains authoritative. Clicking a review notification navigates to Inbox, where the action is performed. A notification never duplicates Approve/Reject/Execute controls.
- Define recipient rules and read permissions before enabling categories: Pipeline WaitingForUser should target the session/task's authorized human; proposal/decision/constraint/context review should target project governance/review recipients; runtime/offline and command failures should target the device owner and only the project participants authorized to see the affected task/runtime; delivery status should target the task/release participants permitted to view it.
- Suggested first categories: action required (Pipeline waiting; proposal/review item), execution attention (command failure, interrupted run), workstation attention (owned device offline/revoked), and delivery attention (PR checks/review or release state). Each must link back to its source screen and recheck source authorization on open.
- Keep ephemeral Snackbar feedback for the result of the operation currently being performed. Keep the existing Inbox as a specialized review workspace. The new Attention surface should aggregate pointers and statuses, not replace either.
- Define retention/expiry, deduplication/collapse, per-user read state, mark-read vs dismiss semantics, notification preferences and real-time/poll refresh before choosing schema or transport. Do not treat every AuditEvent or every status change as a notification.

### Open design decisions
- Is the intended unit one notification per user and source event, or one active attention item per source with updated state?
- Which project roles receive governance/review attention, and who receives pipeline/runtime/delivery attention when a task has multiple collaborators?
- Which events are actionable and persistent versus informational/transient only? Define dedupe and expiry to avoid an alert storm.
- Choose event delivery/update mechanism after the read model is settled; the current snackbar and navigation badge are not substitutes.


## 2026-12-06 — First-run readiness audit

### Confirmed current state
- No customer-facing readiness checklist/health aggregator or first-run wizard exists in the Web UI. The first-run walkthrough in ProjectBeacon.Cli is a workstation enrollment/TUI path, not an end-to-end project readiness flow.
- Workstations page already shows enrolled devices, online/offline and last heartbeat; its Probe tab reports host capabilities (Git/Node/Docker/llama-swap) and runtime health, and the settings tab lets the user choose workstation-level default Models/Projects roots and command/MCP consent. This workstation Projects root is only a default browse root, not proof that the current project is attached to a valid local directory.
- Project Settings → Project Folder lists ProjectRuntime bindings and device online/capability summaries. AttachRuntime is the actual binding between one project, an enrolled device and a LocalRoot. ListRuntimes intentionally omits LocalRoot; only authorized Owner/Admin diagnostics can return it. A member-facing readiness surface must use a safe presence/status signal and never show the local path.
- Agents page already exposes user-level Agent Templates and Solo/Pipeline mode, Solo model or Planner/Actor/Review backend bindings, model registry, built-in execution profiles, role instructions and task kinds. It separately shows runtime diagnostics and loaded model status. Settings → Provider Connections stores provider/model/base URL and only a HasApiKey flag for UI; the secret is not returned. A saved connection/key is not proof that the provider/model can complete a request.
- Project MCP server definitions are project-scoped and have Enabled/secret-presence metadata; workstation settings separately require AllowProjectMcpServers consent, and execution profiles constrain the Actor's allowed tools. The current controls are split across Project MCP settings, workstation settings and Agent execution profile. There is no single evaluator that confirms all layers agree.
- The first test prompt is an action the user can launch in Chat, not a persisted readiness result. No end-to-end readiness state records whether the test succeeded with the selected project/runtime/provider/profile/MCP grants.

### Recommended non-blocking readiness view
- Reuse the existing sources and deep links; do not duplicate provider, model, workstation, profile or MCP configuration controls.
- Show a compact optional checklist scoped to the current project and selected execution mode: (1) workstation enrolled and online; (2) ProjectRuntime attached to this project and online, without exposing LocalRoot; (3) a usable provider/model is selected and verified by a real test request, not merely by HasApiKey; (4) an Agent Template/mode exists and required Solo or Planner/Actor/Review backends are assigned; (5) the selected execution profile and project MCP definitions are enabled consistently with workstation consent and effective tool grants; (6) an explicit test prompt completed successfully.
- Distinguish Missing / Needs configuration / Not verified / Ready / Temporarily unavailable. Avoid green status when the source data only proves configuration presence, not runtime health.
- Every item links to the existing owner-authorized page/action. For permissions the current actor cannot manage, show a safe status and who can resolve it; do not reveal provider secrets, private LocalRoot or another user's workstation details.
- Do not gate app access, Chat, Tasks or ordinary project navigation on checklist completion. Alpha/onboarding policy remains separate from readiness.

### Open design details
- Define whether readiness is per-user (provider credentials, profile overrides, device owner consent) or shared per-project (ProjectRuntime, project MCP definitions); show the combined status without implying one owner controls every layer.
- Define test-prompt retention and how to invalidate a previous Ready result when workstation heartbeat, loaded model, provider connection, role binding, task profile or MCP consent changes.


## 2026-12-06 — Delivery overview audit

### Confirmed current state
- There is no single project-level Delivery overview read model/page. The audit plan already lists Task branch/commits/PR as Task Detail visibility work and Delivery overview as a gap; the current UI remains split between Task Detail and Roadmap.
- **Task branch / PR / checks:** task branches are deterministic `beacon/task/{taskId:N}` and the task/workstation pin is persisted. `ReviewRun` pins the exact checked source SHA, tree SHA, command hash, base branch and workstation/device id; it proves which revision passed Beacon's review command but does not contain GitHub PR number/state/review decision or external CI check names/results. The workstation-side `git_pr status` operation reads the live PR snapshot (state/draft, base, head SHA, mergeability, review decision, URL, merged timestamp/merge SHA) and required checks. `forge_read` returns bounded PR/review/comment/workflow/check data, then re-reads the PR and refuses to combine the snapshot if head/review state changed during retrieval. These are authorized daemon/MCP reads consumed by agent sessions, not a persisted Beacon project-wide PR/check feed; Task Detail does not display the full live snapshot.
- **Local GitLand:** Task Detail's TaskPipelinePanel shows the latest `LandingAttempt`: source/target branch and SHA, preview target head/candidate tree, policy snapshot/revision, merge/revert SHAs and post-merge check exit/output hash, failure/escalation reason and Preview/Execute/Revert controls (subject to existing authorization). This models Beacon's own landing lifecycle, not the GitHub PR itself; it is a task-level action surface, not a project-level read-only rollup.
- **External GitHub merge:** the device reconciliation handler creates immutable `RemoteLandingProof` with repository/PR number/URL, exact task source and target branch, source SHA, merge commit SHA, fetched remote base SHA, merge/verification timestamps, bound to Project/Task/Device/ReviewRun. `main` does not expose this proof in `GetPipelineHandler`. PR #358 first added the typed `RemoteLandingProofDto` and exact-evidence projection. PR #388 is its superset: it carries that external proof/link and additionally exposes the latest task-scoped `ReviewRunProofDto` with only status/reviewer/timestamps/source/tree/base and computed proof flags; it deliberately omits artifact/transcript, actor/device IDs and command hash. #388 also carries exact-project/task filtering, the AutoSync/no-LandingAttempt fallback and mismatch rejection tests. Exact-head #358 `97ad547a` and superset #388 `71a98b51` passed Linux/Windows/macOS; both remain open and their diffs overlap. Prefer merging #388 alone, then close #358 as superseded; do not merge both overlapping patches. For a Beacon `LandingAttempt`, projection requires exact ProjectId + TaskId + ReviewRunId + SourceSha match against the latest attempt. AutoSync/external merges with no LandingAttempt are exposed only when the task is Done/Closed, latest ReviewRun is a landing proof, latest verdict is Approve, that ReviewRun started no earlier than the verdict, and the proof exactly matches ReviewRunId + SourceSha + DeviceId + TargetBranch. A mismatched proof from another ReviewRun is not attached.
- **ReviewNotes mutation found:** external reconciliation previously passed generated PR/SHA trace into `TaskItem.ClosePipeline`, replacing non-empty human/agent ReviewNotes. This path also omitted `ContentWriter.AddVersion`, unlike ordinary Close/ForceClose. PR #387 now preserves non-empty ReviewNotes and uses the generated trace only when none exists; the generated fallback receives a Device-attributed ContentVersion, while an existing human summary is not spuriously revisioned. Regression tests cover both paths. Exact head `634f6ab3`: Linux, Windows and macOS all passed; PR #387 remains open/unmerged. After #388 (superset of #358) and #387 merge, Task Detail can show typed proof without using ReviewNotes as its authoritative source. Neither PR implements project-level aggregation, live PR/check snapshots or freshness/staleness semantics.
- **Release / deployment:** Roadmap shows Release status, target version/branch, milestone count, ReleasePrepare status/error, preparation PR URL, verification action, PublicationStatus/tag-pushed state, published tag and deployment workflow URL/version/SHA/time. `ReleaseCandidateSnapshot` pins base/prepared/candidate commit and tree SHAs plus manifest hash and release policy/version revisions. Verified `BuildSnapshotAsync` emits `schemaVersion: 1` with captured time, project/release/policy, milestone/task IDs, current task content/state/version-impact and revisions, dependencies and checklist steps. It does not record per-task `ReviewRunId`, `LandingAttemptId`, `RemoteLandingProofId`, PR number or merge SHA. Therefore candidate branch SHA alone cannot prove which task evidence contributed to that release. A future versioned evidence manifest must bind the exact captured task/revisions to route (`GitLand` or external PR), ReviewRun/source SHA, LandingAttempt and/or RemoteLandingProof/PR/merge SHA, plus evidence time, and validate commit ancestry/target-branch continuity against CandidateSha before marking a task Delivered-in-Release. Capture atomically under the existing release/project mutation lock. Task-to-release association exists through one optional Task MilestoneId → Milestone ReleaseId; Hotfix separately records HotfixSourceReleaseId. A task without that link remains explicitly Unassigned; do not infer Release from branch name/version. End-to-end task proof → candidate → deployed SHA is not directly presented as one chain.
- **Snapshot consistency:** `forge_read` re-reads PR state after checks and rejects a mixed-head/review snapshot. A future cached PR result must preserve PR number, observed head SHA, base SHA and `ObservedAtUtc`; check results must be tied to that exact head, otherwise stale green checks can be misrepresented.
- No additional merge/execute route is required for this feature. Existing Task Detail remains the place for GitLand actions; Roadmap remains the place for release lifecycle actions.

### Recommended read-only Delivery overview contract
- Add a project-scoped read-only summary that joins existing Task/Review/LandingAttempt/RemoteLandingProof/Release/CandidateSnapshot evidence. Preserve the exact evidence chain: current PR snapshot is internally consistent for one PR head; ReviewRun matches source SHA/base; LandingAttempt matches the approved ReviewRun/source SHA; RemoteLandingProof matches exact PR/source/merge SHA; ReleaseCandidateSnapshot identifies candidate SHA/tag; publication/deployment matches published tag/version/deployed SHA. A mismatch is a visible warning, not a green status. Reuse ReviewNotes only as a human-readable trail; typed `RemoteLandingProof` is authoritative for PR identity/merge verification. Do not introduce a second executor or merge/execute/publish controls.
- Each row should preserve provenance and timestamps: task and deterministic branch; pinned workstation (safe name/status only); exact reviewed source SHA/base; live PR snapshot with observed-at timestamp and age (state/draft/review decision/required checks + direct GitHub link); GitLand attempt state and verified local check; external merge proof when present; linked Release/Milestone and candidate/publication/deployment evidence when present.
- Distinguish **Not created**, **Not observed**, **Unknown/Unavailable**, **Stale**, **Blocked**, **In progress**, **Passed**, **Failed**, and **Verified**. Missing PR proof must not be interpreted as no PR; cached GitHub data must not be rendered as current without an observed-at age. A green check result must identify the exact head SHA it belongs to.
- Enforce existing per-source permissions and feature gates: Task/Read for task/landing; ReleaseManagementEnabled plus existing release read authorization for release data; never expose LocalRoot or credentials. RemoteLandingProof should only be visible to callers authorized for that exact Task/Project.
- Define how a live PR snapshot is refreshed without server-side GitHub credentials. Prefer bounded workstation-mediated reads with an explicit last-observed timestamp and cached read model; the UI itself remains read-only. Decide whether user refresh queues a read-only status command or only displays the latest daemon snapshot.
- Keep Task Detail as the authoritative per-task action surface and Roadmap as the release action surface. The overview links into them and to GitHub; it does not duplicate their buttons.

### Open design details
- Choose live on-demand status vs daemon-reported cached snapshots, including refresh throttling, retention and behavior when the pinned workstation is offline.
- Define how multiple PRs or a changed PR base are represented without guessing which one is authoritative; bind all check/review proof to exact PR number + head SHA + base SHA.
- Current relationship is explicit and bounded: `TaskItem` has one nullable `MilestoneId`; `Milestone` has one nullable `ReleaseId`; a Hotfix separately records `HotfixSourceReleaseId`. The remaining case is a task with no milestone linked to a Release and no Hotfix source. Do not infer its release from branch name or target version; a task cannot currently belong to multiple milestones.


## 2026-12-06 — Multi-organization project creation audit

### Implementation in open PR #360
- `/projects/new` now lists active organizations where the authenticated Human is Owner/Admin and allows selection of any of them, defaulting to the current managed Org when possible. Member-only, suspended and unrelated Orgs are excluded.
- Added `ListManagedOrganizationsForProjectHandler`, which returns only safe `Id/Name/Role` fields for the exact `ActorContext.UserId`. It uses a dedicated user-bound tenant context and a narrow `OrgMembers` self-read policy; the handler does not use tenant_unscoped, expose rosters/invites, or create a general Org-only scope.
- PostgreSQL `app.tenant_user_id` and `org_members_self_read` allow SELECT only for the authenticated user's own OrgMember rows. The pre-existing Org-scoped policy remains the sole membership write policy. `CreateProjectHandler` still rechecks the exact selected `Org/Administer` before creating the Project/ProjectMember.
- A System Admin without OrgMember membership sees only the exact active `ActorContext.OrgId` legacy option, not an all-organization directory.
- Application + PostgreSQL runtime-role RLS + BUnit tests cover multiple organizations, Owner/Admin versus Member, suspended organizations, non-Human actors, self-only SELECT and zero UPDATE/DELETE under user-only scope. Exact-head PR #360 CI passed Linux, Windows and macOS.

### Preserved InviteOnly policy
- The selector separates creating a project in an existing managed organization from creating a new organization. New-Org creation remains unavailable when `LocalAuthOptions.InviteOnly` is true; this is enforced inside `CreateOrgHandler`, not only hidden in the UI. The test `CreateOrg_InviteOnlyPolicy_IsEnforcedOutsideTheApiEndpoint` proves direct Application invocation is denied and creates neither Org nor Owner membership.
- InviteOnly is therefore not merely an account-signup restriction in this product: deployed Alpha also reserves organization provisioning to the platform operator. Do not weaken this rule by conflating it with project creation in an existing managed Org.


## 2026-12-06 — Task Attachments security and lifecycle audit

### Verified existing protections
- New uploads are stored in PostgreSQL `bytea`; the optional legacy filesystem path is read-only compatibility. The service streams and bounds reads, checks declared vs actual length, and limits each file to 10 MiB.
- Default quotas are 1 GiB per project, 50 attachments per task and 10,000 per project; uploads are serialized by a project-scoped PostgreSQL advisory lock and a process-wide two-slot concurrency limit. Quotas are computed from current rows/bytes, not a denormalized counter.
- Client Content-Type is ignored. The service derives media type from signatures, requires valid UTF-8/NUL-free text where relevant, and rejects SVG/HTML, archive formats and common executable signatures/extensions. SVG/HTML are not accepted; only PNG/JPEG/GIF/WebP with matching magic bytes can be previewed inline.
- Download responses use attachment disposition by default, `nosniff`, restrictive sandbox CSP, `private, no-store` and no referrer; PDF is not rendered inline. Legacy bytes are re-inspected before return. List loads metadata only; payload bytes are read only after an explicit open. Agent reads can request a smaller byte cap.
- Regression tests cover database storage, length mismatch, signature-derived image type, executable/archive rejection, quotas and read limits.
- **Authorization boundary:** HTTP upload is protected by `TaskWrite` and list/download by `TaskRead`. However, Web `TaskAttachmentsPanel` injects `IAttachmentService` and calls it directly; `DatabaseAttachmentService` does not independently invoke `AuthorizationService` (it uses `ActorContext` for attribution). Today Human ProjectMembers are allowed both Task/Read and Task/Update by the central policy, and the panel is rendered inside the authenticated Task Detail, so this is not a confirmed current privilege escalation. It is still a split enforcement boundary: preserve an explicit Task/Update check in the Web/Application path if read/write permissions diverge, and avoid treating the low-level storage service as an authorization boundary.

### Confirmed remaining gaps
- No antivirus/malware scanning, quarantine state or clean/rejected verdict exists before an uploaded file becomes visible/downloadable or available to an agent. Signature and extension checks are file-type controls, not malware detection.
- No attachment expiry/retention policy, age-based purge worker or user-visible lifecycle exists. Rows have CreatedAt only; normal task/project deletion cascades are not a retention policy.
- No content hash or content-level deduplication exists. StorageKey is random and uniquely indexed; identical bytes uploaded twice remain two stored payloads and count twice toward quotas.
- Individual attachment deletion is not implemented. `IAttachmentService` exposes only Upload/List/Read and the API group exposes GET list, POST upload and GET download; `TaskAttachmentsPanel` has no per-file remove action. A user can remove an attachment only indirectly by deleting the containing task (and its cascade), which is not an acceptable substitute for correcting an accidental upload. The Task FK cascades metadata deletion and the one-to-one content FK cascades bytea deletion; this is destructive cleanup, not a recoverable attachment lifecycle. `CreatedById` is stored as attribution but `TaskAttachmentDto` and the UI expose only `CreatedByType`, so participants cannot distinguish which Human uploaded a file. Disabling an uploader or removing their ProjectMember does not remove shared task attachments; they remain with the Task/Project until cascade deletion.

### Follow-up contract
- Define a scan lifecycle (PendingScan/Clean/Rejected or equivalent) and ensure downloads, previews and Agent reads cannot consume unscanned/quarantined content. Decide whether scanning is local, hosted or a configurable provider; do not mark a file Clean solely from MIME/signature detection.
- Define retention/expiry by project/workspace policy and task lifecycle, including legal holds, immutable history/export implications and server-side purge behavior.
- If deduplication is added, scope hashes at least to the authorized project/workspace boundary to avoid cross-tenant content-existence disclosure. Preserve per-attachment ownership/audit metadata when payload bytes are shared.
- Add an explicit per-attachment delete contract and endpoint/UI only after choosing the authority rule (uploader-only vs task/project managers), whether deletion is soft or physical, and how deletion interacts with task history, agent reads and audit retention. Do not silently use task deletion as the only cleanup action.


## 2026-12-06 — Inbox bulk proposal review verification

- The current bulk action is proposal-only: the UI selects rows whose status is Pending and calls the same `AcceptProposalHandler` once per proposal in sequence. There is no separate batch-accept Application/API handler or shared transaction across the selected set.
- Each item rechecks Human actor, project membership, Project/Administer when the target/operation requires governance, exact ProjectId + ProposalId, Pending status and expiry; target-specific payload/base-revision/application validation remains in the normal handler/workflow. Repeated approval of an already accepted proposal is idempotent; an Applying RepoPatch reuses its existing Pending/Running workstation command rather than queuing a duplicate.
- The UI records per-item accepted/queued/conflict/error results and a partial-success summary. One failure does not roll back earlier items. This is the intended semantics for independent proposals, but it must not be described as atomic batch approval.
- Context NeedsReview drafts, legacy Decisions and Constraints use their own single-item actions and are not included in this bulk selection. No bulk reject operation exists in the shown flow.
- Finding: **KEEP** current per-item batch semantics. Preserve handler-level checks; if batch API is added later, it must repeat all checks per item and report partial results explicitly rather than weakening checks or implying a single atomic transaction.


## 2026-12-06 — Personal/Team workspace, billing and seat accounting audit

### Confirmed current implementation
- **Workspace identity:** the persisted `Org` is the only workspace/tenant container. It has name, description, lifecycle state, OrgMembers, OrgInvites and Projects; there is no Personal/Team discriminator, no Personal workspace ownership relation to a User, and no separate payer/billing-contact relation. Personal and Team are approved product concepts, not current persisted workspace types.
- **Entitlement/subscription ownership:** `OrganizationEntitlements`, `OrganizationSubscriptions`, `BillingInvoices` and `BillingLedgerEntries` are all OrgId-scoped. `OrganizationSubscription` has no payer UserId. The subscription table requires OrgId and enforces one non-terminal subscription per Org. The plan catalog is global/product-owned; price and currency are nullable and may remain unset.
- **Customer billing UI:** `/billing` is a read-only list/detail/print view for manual invoices in the active Org, available only to Org Owner/Admin. It explicitly tells customers that payment is outside ProjectBeacon. A Paid status is an operator-entered receipt reference, not verified funds or a provider payment.
- **Operator Alpha billing:** the Control Plane has a provider-neutral BillingPlan catalog and manual invoice lifecycle, with TOTP elevation and append-only ledger/audit records. `PostgresEntitlementService.ConvertAlphaToProductionAsync` atomically replaces an Alpha entitlement with a ManualInvoice subscription and a ledger activation event. This is an operator-controlled Alpha conversion, not customer self-service checkout or automated collection.
- **Provider integration:** Application contracts exist (`IBillingProvider`, `IBillingProviderResolver`, checkout/portal/webhook contracts and payment-method setup contracts), but no provider adapter or resolver implementation is registered/selected; no provider SDK or provider-specific endpoint is present. `IPaymentMethodReferenceStore` is only a persistence port (keyed by OrgId); no implementation/persistence is present. No customer checkout/portal/webhook API or verified settlement/reconciliation flow was found. The product provider, pricing, cadence, currency and licensing units remain intentionally undecided.
- **Seat calculation:** `OrgMemberCapacity.CheckAsync` counts OrgMember rows plus unexpired Pending OrgInvites. It does not count ProjectMembers, deduplicate active access across projects, or reserve ProjectInvites at creation.
- **Project invitation path:** `CreateProjectInviteHandler` creates a Pending ProjectInvite without acquiring the Org capacity lock or checking/reserving a seat. At acceptance, if the recipient is not yet an OrgMember, `AcceptInviteHandler` checks OrgMemberCapacity and creates `OrgMember(Member)` as well as ProjectMember. Thus the current redemption path does recheck Org capacity; it is not accurate to say ProjectInvite redemption simply bypasses that check. However, the desired project-only membership contract is not implemented.
- **Cross-invite side effect:** during ProjectInvite acceptance the handler also finds a matching pending OrgInvite for the same Org/email, excludes that invitation from the capacity calculation, expires it and creates OrgMember(Member). That can consume a separate Org Admin/Owner invitation without the recipient explicitly accepting it.
- **Direct membership path:** `AddProjectMemberHandler` authorizes and creates ProjectMember directly but does not call OrgMemberCapacity or acquire the common seat reservation. Direct member addition can therefore bypass the current `members` entitlement limit.

### Target contract and required design
- Personal and Team workspaces should share the current tenant/project/task authorization model, initially backed by the same Org container, but require an explicit workspace type/ownership model and a distinct User payer/billing-contact relationship. Do not equate the workspace owner with the payer or with a billable seat.
- A Personal workspace starts with one owner seat for an admitted solo user. Adding the first collaborator requires explicit in-place Personal→Team conversion confirmation showing the resulting commercial impact; preserve Org/workspace ID, project/task/release IDs, data and runtime bindings.
- Team usage counts distinct active human identities with effective access through OrgMember or at least one ProjectMember, plus distinct pending Org/Project invitations by normalized email. Deduplicate a person across projects, roles and invitations. No free guest seats are assumed in the first commercial release unless explicitly priced.
- OrgInvite and ProjectInvite creation, direct ProjectMember addition and all acceptance paths must use one atomic workspace-capacity reservation. Acceptance converts the exact reservation into access and must not consume or rewrite another invitation. Project-only access remains a ProjectMember grant; it must not create OrgMember as a side effect.
- The subscription/entitlement belongs to the workspace; payer/payment-method ownership belongs to a User. Payment details must remain provider-hosted; Beacon stores only opaque provider references and masked display metadata, with the appropriate owner/billing authorization.
- Keep current invite-only/operator-managed Alpha unchanged until a dedicated self-service onboarding and provider integration is explicitly enabled. InviteOnly is account admission policy, not a B2B/company prerequisite for Personal workspace use.


## 2026-12-07 — Project activity history audit (event coverage and privacy verification)

### Confirmed current state
- No customer-facing project-wide Activity/Timeline read model, query or route exists. The repository has local object histories and task/session diagnostics, but no cross-resource chronological project stream.
- `/v1/admin/audit` and its CSV export are Control Plane/operator-only. Both require `AdminActor` from `IAdminGate` with `AuditRead` or `AuditExport`; `EfAuditReader` explicitly enters an unscoped database context only after this check. Project Members/Owners do not have a customer audit route.
- `AuditEvent` is an append-only security/operator entity with actor principal, action/target ids, org/project scope, outcome, IP, User-Agent, TraceId and an allowlist of small scalar metadata. It explicitly rejects free-form content and limits DetailsJson to 4 KiB. Several metadata fields (IP/User-Agent/TraceId, internal policy/reason codes, token/device ids) are not suitable for a general customer feed. No product-defined AuditEvent retention/purge policy was found in the current configuration/jobs.
- Audit instrumentation is selective, not comprehensive. Verified producers cover selected identity/bootstrap/recovery denials, Context draft review, proposal policy/expiry, project policies, ProjectRuntime changes, release prepare/publish queueing and selected hotfix/work-finished/version-impact actions. It does not consistently cover ordinary Task create/update/status/sub-stage/dependency/step mutations, TaskComment additions or most TaskWorkspace writes.
- `TaskComment` has UserId and CreatedAt/UpdatedAt, but `AddCommentHandler` writes the row without an AuditEvent. Its body is user content and should not be copied into an activity event.
- `TaskWorkspaceSection` stores creator identity and current CreatedAt/UpdatedAt/Revision. Cross-author append increments the section revision/time but does not store each appending actor or immutable append history. A Workspace activity card cannot safely attribute later appended blocks to the section creator.
- `ReviewVerdict` stores kind/note/time but has no actor id. `ContentVersion` stores target kind/id, revision, changed-by kind/id and time; its JSON snapshot contains content and must not be copied into an activity card. `TaskAttachment` has creator/time metadata that may support a curated attachment-added event.
- `PipelineActivityPanel` renders one task session's latest mutable `ActivityJson` snapshot, including agent text/tool parts/forms. It is a diagnostic/source view, not a normalized event stream, and may contain content that must not be projected into a general activity feed.
- Content History is per-target and revision-oriented (Task description/review notes, Project description, Context, Decision, Constraint, Milestone). It supports restore and detailed inspection, not cross-resource chronology.
- Dashboard `Recent Activity` is a task list, not an event feed. `ListMyProjectsHandler` and `GetProjectOverviewHandler` calculate `ActivityAt = CompletedAt ?? CreatedAt`; TaskItem has no general UpdatedAt, and `TaskItem.Update` does not stamp an edit time. Thus description/priority/type edits, in-progress state changes and most Pipeline work do not change the timestamp/order. Reopening or cancelling a completed task can clear CompletedAt and make the displayed date fall back to CreatedAt. PR #363 proposes the safe correction: rename the card to Recent Tasks and label each date Created or Completed. That does not create an activity stream or recover lost transitions.

### Safe sources and gaps
- Curated pointers can be derived from ContentVersion (target/revision/actor/time), TaskComment (author/time), TaskAttachment (creator/time) and selected already-safe governance/release metadata. Keep source records authoritative and link to their native detail/history pages.
- Do not directly expose AuditEvents, `DetailsJson`, IP/User-Agent/TraceId, token/device identifiers, raw failure strings, tool calls/results, agent reasoning, prompt/context bodies, diff contents, MCP server responses, provider credentials or local paths.
- Do not treat PipelineActivityJson or Workspace current section revision as a complete event history. Add per-write provenance/history before surfacing Workspace contribution events. Add an actor to ReviewVerdict before claiming reviewer identity in cards.

### Recommended customer Activity v1
- Add a dedicated Project/Read-scoped customer-safe activity query/projection. Every row should have project, stable event type/category, occurred-at, target kind/id, safe actor reference/kind, compact localized summary key, allowlisted summary fields and a canonical internal route. A row is a pointer to its source, never a copy of the source's content.
- Enforce exact project membership plus the underlying target's read visibility when listing and again on navigation. A Project/Read check alone must not reveal details of resources the actor cannot read; org-wide/system audit permissions must not widen the project timeline.
- Use bounded cursor pagination ordered by `(OccurredAtUtc, EventId)` with category/type, actor and date filters. Avoid a full unbounded scan of AuditEvents/ContentVersions and do not materialize prompt/content search indexes as a side effect.
- Define actor display rules (for example You/Participant/System) independently from login/email disclosure. For deleted targets, retain only the safe event envelope and show an unavailable/tombstone destination; do not rehydrate deleted content into the feed.
- Define explicit producers and atomicity for task lifecycle, status/sub-stage, dependencies/steps, discussion, attachments, governance, milestone/release and delivery transitions. Producer gaps must be visible as incomplete coverage rather than imply a complete timeline.
- Agree retention, export/deletion behavior, membership revocation visibility, deduplication and event versioning before choosing a table or projection. Keep raw AuditEvents operator-only; a curated projection may consume selected event metadata but must re-authorize and redact it.
- Keep Content History and Task Pipeline Activity as detailed source experiences. Activity links to them; it does not replace restore, discussion, review or execution controls.

### Scope
- This audit changes documentation only. No ProjectActivity table/query/endpoint, event producer, retention job or dashboard behavior was implemented.

## 2026-12-07 — Pipeline terminal outcomes, retry lineage and model analytics (execution-path verification)

### Pipeline outcome semantics
- `PipelineSession` is one Planner/Actor/Review turn. It stores role, task/subtask, `ModelBackendId`, status, launch/session identifiers, timestamps, `FailureReason` and one latest bounded `ActivityJson` snapshot. The activity document is replaced as new progress arrives; it is not an immutable event history. There is no normalized terminal outcome or close reason.
- `SessionStatus` has only Ready, Active, WaitingForUser, Closed and Failed. `Closed` is not equivalent to successful work: it is written when an Actor turn closes after `subtask_report_result`, when a workstation command returns a usable external session id, when a Review turn is replaced, and during cancellation, ForceClose and recovery/normal shutdown paths.
- The command-completion path has a particularly important distinction: when a RunPipelineSession command completes cleanly but the Actor did not report a subtask result, the session is still set to Closed, then the active subtask is set to Failed with `Actor session ended without reporting a subtask result.` A failed/malformed command instead sets the session to Failed and also fails the Actor subtask. Thus `Closed` alone cannot be counted as a successful Actor turn or completed task.
- Task/subtask result state and execution-command state are separate evidence. A valid successful Actor result sets the subtask Done and can close its session; a successful process/command exit without that result does not mean the requested work was delivered. Cancellation and privileged ForceClose also close open sessions without a success verdict.
- `PipelineSession.ActivityJson` is only the latest snapshot. It may aid current Task Detail diagnosis but must not be used to reconstruct complete tool-call history, retries or durable progress events.

### Retry lineage
- `RetryPipelineSessionHandler` allows retry of a prior Failed or Closed session after rechecking the task's current pipeline stage and role-specific open-session guards. It creates a new row from the prior task/project/role/subtask/prompt context and current spawned backend/launch spec. The old row remains, but the new row has no parent session id, attempt group or ordinal; the parent-child relation is inferred from TaskId/SubtaskId/Role and timestamps.
- For Actor retries, the handler refuses a Done subtask; a Failed subtask is reset by `Subtask.PrepareRetry()` (Pending, clears Summary and DiffRef, then starts). `PrepareRetry()` does not increment `ReopenCount`.
- `Subtask.Reopen(note)` is a separate review workflow: it returns Done/Failed to Pending, appends the review fix note and increments `ReopenCount`. `ReopenCount` therefore means explicit review reopens, not technical retry attempts.
- A durable retry model should add an explicit `RetryOfSessionId` or stable attempt-group id plus `AttemptNumber`, retry reason/source and created-at. Preserve every prior session row and do not repurpose `Subtask.ReopenCount`.

### Model and usage provenance
- **Pipeline:** `PipelineSession` has `ModelBackendId`, but no prompt/completion tokens, cost, context-limit/peak-utilization or generation duration. It does not snapshot provider/model identity. The referenced `LocalModelBackend` is a mutable user-owned configuration (`Name`, `BackendType`, `ProviderModelId`, context size and launch settings); Pipeline history cannot assume the current backend row describes what actually ran at that historical time.
- **Chat:** `ChatSession` has nullable cumulative prompt/completion tokens, assistant-message count, total cost, context limit and generation seconds. `ReportChatUsageHandler` accepts device-reported totals and `SetUsage` overwrites the session-level values; the session does not persist provider/model identity and there is no immutable per-turn usage event. These values should be labelled as reported session totals, not assumed to be normalized provider billing records.
- **Eval:** `EvalRun` stores model label, prompt/completion tokens, turn count, pass/fail and pinned evaluation settings. It has no provider identity, cost, currency, context ceiling/peak or generation duration. Its token columns are required integers; `EvalRunCompletion` reads them through `DevicePayloadReader.ReadInt`, which maps a missing or malformed field to 0. Existing rows therefore cannot reliably distinguish measured zero from unreported usage.
- **Context Cost Report** compares paired Eval runs for one selected task. It is not a project-wide model-cost report and its Eval values should not be added to Chat or Pipeline totals without compatible source semantics.
- No common immutable usage ledger exists. A future record should capture source type (Chat/Eval/Pipeline/Review), exact project/task/session/attempt, device, model backend id and immutable provider/model identifiers where available, prompt/completion tokens, context limit and peak utilization, generation duration, reported cost/currency or unknown, pricing revision/source if estimated, and observed-at. Preserve null for unreported values; never infer cost from tokens without a pricing contract.
- Do not store prompts, transcripts, tool payloads, provider secrets, MCP headers or local paths in analytics. Keep Chat, Eval, Pipeline and Review filterable by their source until definitions and provenance are comparable.

### Recommended implementation order
1. Define terminal outcome semantics and persist an explicit outcome/close reason before calculating success/failure rates. Preserve the distinction between command completion, Actor result reporting, task completion, cancellation, ForceClose and interruption.
2. Add immutable retry lineage/attempt numbering while leaving `Subtask.ReopenCount` as review-reopen count.
3. Introduce source-attributed usage events at the generation/turn boundary and snapshot provider/model identity at that time. Keep unavailable metrics null and distinguish provider-reported cost from estimated cost.
4. Build read-only project aggregates only after data semantics are stable. Show denominators and unknown/unreported coverage; do not make a retry look like a second completed task.

### Scope
- This audit changes documentation only. No `PipelineSession`, `Subtask`, `ChatSession`, `EvalRun` schema, command payload, telemetry or UI behavior was changed.

## 2026-12-07 — Task status and Milestone trend analytics audit (history-source verification)

### What is already recoverable
- **Milestone history is revisioned.** `ContentWriter` stores a `ContentVersion` for Milestone with Name, Description, Order, CreatedAt, ClosedAt and the exact linked TaskIds supplied by the mutation handler. Close/Reopen handlers save a new version when `ClosedAt` changes; content updates also save a version and deletion writes a tombstone plus a `content.deleted` audit event. `ContentVersion` carries revision, actor attribution and its own timestamp. Milestone closure/reopen intervals and task membership can therefore be reconstructed from retained versions, subject to the first retained revision and deletion/retention policy.
- **Task content history is narrower.** `ContentWriter` snapshots TaskItem Description and ReviewNotes only. It does not snapshot Status, SubStage, CompletedAt or a status-transition reason. Restoring TaskDescription content is not a task-workflow state restore.
- **Saved Reports are point-in-time board counts.** `GenerateReportHandler` snapshots GeneratedAt, current Todo/InProgress/Done counts, open/closed milestone counts and Ready/InFlight task IDs. It does not store transition events, completed-task cohorts, cycle time, reopen count or historical status durations. Comparing manually generated reports is not an authoritative transition history.

### Task status transitions that currently lose history
- `ChangeTaskStatusHandler` calls `TaskItem.TransitionTo` and writes only the current Status and CompletedAt columns with an optimistic same-row predicate. It does not append a TaskStateTransition, ContentVersion or AuditEvent.
- `ChangeSubStageHandler` updates the current SubStage (and may set Status=Done and CompletedAt when the sub-stage is Complete); it does not append an immutable transition record.
- `FinishWorkHandler` may set Done or reset to Todo for failed/error results. It appends a comment for a human actor and, when an AuditWriter is provided, stages a coarse `work.finished` event with the result code; that event does not reliably encode the exact from/to status, cycle ordinal or start/end timestamps. A Task ContentVersion may be written because Description/ReviewNotes changed, but its snapshot omits Status and CompletedAt.
- Pipeline operations also mutate task state: ClosePipeline can mark Done; CancelPipeline and ResetPipeline return the task to Todo and clear CompletedAt. These are separate mutation paths that a future transition recorder must cover atomically with the state write.
- `TaskItem` stores CreatedAt and only the current CompletedAt. Done→Todo/InProgress, failed work, pipeline cancellation and pipeline reset can clear the previous CompletedAt. There is no StartedAt or append-only status/sub-stage history. `StateRevision` is a current concurrency token, not a transition ledger.

### Metric consequences
- **Throughput:** current Done count is a stock measure, not the number of tasks completed in a time window. Reopened and re-completed tasks cannot be counted consistently from the current row.
- **Cycle time:** task start time (first transition to InProgress) is not recorded. Completion time is only current and can be cleared; historical cycle/lead times are not reliably derivable.
- **Reopen/rework:** `Subtask.ReopenCount` is only an Actor subtask review-reopen counter; it is not task reopen history or task retry count. Pipeline retry lineage is a separate gap tracked in the Pipeline analytics audit.
- **Milestone duration:** Milestone ContentVersions preserve ClosedAt snapshots, so closure/reopen intervals are more recoverable than task cycle time. Use those versions rather than duplicating milestone events, and preserve the linked TaskIds captured at each version.
- **Pre-instrumentation data:** do not backfill invented StartedAt or prior CompletedAt values from current Status, Description notes or manually saved Reports. Mark historical cohorts Partial/Unknown until enough actual transition evidence exists.

### Recommended event contract
- Add an append-only `TaskStateTransition` (or equivalent) with ProjectId, TaskId, from/to Status, optional from/to SubStage, occurred-at, actor kind/id, source/reason, task StateRevision and a correlation/operation id. Capture every successful transition path: direct status change, sub-stage completion, FinishWork, Pipeline close/cancel/reset and any administrative recovery path.
- Write the transition in the same transaction/CAS as the state change. Avoid emitting an event for an idempotent no-op or a failed compare-and-swap. Store milestone association as it was at transition time if metrics need historical cohort membership; do not infer it from today's MilestoneId.
- Define metrics before charts: throughput counts actual transition-to-Done events (with an explicit re-completion policy); cycle time uses first InProgress→Done or each work cycle; lead time uses CreatedAt→Done; reopened cycles are explicit transitions back from Done; milestone lead/active duration uses its close/reopen ContentVersion intervals.
- Make a read-only time-window report with source drill-down and visible coverage. Keep current board counts in Saved Reports; do not reinterpret them as historical throughput.

### Scope
- Documentation only. No TaskStateTransition table, migration, event producer, metric query, dashboard or change to status handlers was implemented in this audit.

## 2026-12-07 — External Provider/MCP diagnostics audit (credential and runtime boundary verification)

### Provider connection facts
- `/settings/connections` is List/Save/Delete only. It displays ProviderId/ModelId/BaseUrl and `HasApiKey`; it has no Test/Verify action, no connection status and no persisted last-tested result.
- `AgentProviderConnection` is explicitly **user-owned**, not project- or device-owned. API keys are encrypted at rest with `ISecretProtector`; the Web UI only receives the safe DTO and never receives the decrypted key.
- `GET /v1/devices/me/provider-connections` is device-authenticated. `DeviceProviderConnectionsHandler` resolves the authenticated, non-revoked DaemonDevice, then selects every ProviderConnection with `UserId == device.UserId` and decrypts those keys. Therefore any non-revoked enrolled device belonging to the same user can retrieve that user's provider connections; the credentials are not pinned to one workstation or one ProjectRuntime. The handler does not require the device to be currently online at the time of the read.
- `NativeAgentProviderService` fetches those connections only when a native provider session is opened, picks the row by ProviderId, and requires a configured BaseUrl. The selected ModelId is then used by the provider adapter. There is no separate connectivity check before a real Chat/Pipeline request.
- `OpenAiCompatProvider` and `AnthropicProvider` test the connection only implicitly while sending a real streaming generation request. Remote provider error bodies are deliberately not surfaced because they may echo credentials/request data; the adapters expose sanitized HTTP/status/context-length diagnostics. The CLI tests verify that external error bodies are not echoed. A saved key, provider id, model string and base URL do not prove authentication, entitlement, model availability, TLS/DNS reachability or successful generation.
- A future provider result must be scoped to both the user-owned connection/model and the **specific selected device** used for the test. Do not label it as project-wide or as a property of all the user's devices: egress, certificates, proxy and local routing can differ by workstation.

### Pipeline backend / runtime owner compatibility gap
- `LocalModelBackend` is user-owned (`UserId`) and `RoleBinding` is project-scoped. `SetRoleBindingHandler` permits a Project Owner/Admin to bind a backend when its owner is a direct ProjectMember; it does not bind that backend to a ProjectRuntime/device owner.
- On launch, `LaunchSessionHandler` resolves the task's pinned ProjectRuntime device and loads the backend by `PipelineSession.ModelBackendId`. It validates backend existence and context size, derives the provider/model string from that backend, and creates the `RunPipelineSession` command for `selectedDevice.UserId`; it does not compare `backend.UserId` with `selectedDevice.UserId`.
- On the device, `NativeAgentProviderService` requests `/v1/devices/me/provider-connections`; the API returns connections for the authenticated device user. The provider resolver chooses the connection by ProviderId and uses that row's BaseUrl/API key together with the model id from the Pipeline command; it does not verify that the connection's ModelId matches the backend's configured model id or that the connection belongs to the backend owner.
- If a Project role binding points to Member A's backend but the task is pinned to Member B's workstation, the run does not use A's saved provider connection. It uses B's connection for the same ProviderId if one exists (potentially with a different provider account/base URL), or fails if B has no such connection. The requested model id still comes from A's backend. This is not disclosure of A's key; it is an execution-identity mismatch that can cause unexpected provider-account usage, billing, model-access failures or local-model availability failures.
- The same ownership issue applies to user-owned LlamaCpp launch configuration: the backend name/launch spec is selected from the bound user's backend but the command runs on the selected device owner's local runtime. The device may not contain the corresponding model or compatible path.
- **Required fail-closed contract:** unless an explicit audited credential/model-sharing mechanism is introduced, the backend owner must match the selected/pinned ProjectRuntime device owner for every launched Planner/Actor/Review session. Check compatibility before the first task pin (especially Planner), then recheck on every later session launch so role rebinding cannot silently change ownership after pin. Do not copy one user's provider key to another user's workstation. Show a safe readiness/preflight reason and test that mismatch queues no command; same-owner execution remains unchanged.

### Project MCP facts
- Project MCP definitions are encrypted in `Project.McpServersCipher`; the Project Settings UI/DTO returns redacted command arguments, a safe endpoint, environment/header names, `HasSecrets` and `Enabled`, never secret values. List/Save requires Project/Administer.
- Project MCP credentials are not served by a general project settings endpoint. They are placed in the short-lived `HarnessTokenDto` only for an active, device-bound workstation command with a valid command lease, matching command generation/process instance, and a ProjectRuntime row for the exact project/device.
- The issuance gates differ by command kind. Chat receives enabled project server descriptors, but secrets are withheld until the workstation heartbeat reports the matching local approval fingerprint and the workstation-wide `AllowProjectMcpServers` switch is enabled. Actor Pipeline receives only enabled servers matching the exact subtask `AllowedMcpTools` grants; the task must remain pinned to that device, the workstation master switch must be on, and each server must be reported locally approved. A missing/mismatched grant or revoked approval rejects the harness token rather than weakening the grant.
- Local approval is device-local (`ProjectMcpApprovalStore`), not a control-plane grant. Before stdio process creation, the client recomputes executable/script/package/lock-file identity and rechecks the local approval fingerprint immediately before `Process.Start`; the process runs under the existing restricted environment/path policy. Streamable HTTP validates safe endpoints and uses the existing HTTP transport protections.
- Existing live startup already performs non-mutating protocol discovery: stdio calls `initialize`, sends `notifications/initialized`, then `tools/list`; Streamable HTTP requests `tools/list` and falls back to a legacy `initialize` handshake when required. It does **not** call `tools/call` as part of startup. This check is currently performed only when Chat/Actor actually starts the MCP client, not from a settings page or a separate diagnostics command.
- `ProjectMcpToolClient` treats server failures differently by use: optional Chat server failures are logged and the other tools remain available; an Actor server required by the subtask grant fails startup and the subtask cannot continue without its granted tools. The status exists only in live session diagnostics/logging; no persisted per-project-server/per-device health state or last-tested timestamp is exposed in Project Settings.
- Effective availability remains separate from transport health: a reachable server may still be unusable because it is disabled, the workstation master switch is off, the exact local approval is absent/stale, or an Actor profile/subtask has no grant. A diagnostic must display these as separate gates rather than report one ambiguous green `Connected` badge.

### Confirmed gap
- No user-triggered Provider Test/Verify, no MCP Test/Health action, and no durable `LastTestedAt`/normalized status/failure category exist. Current provider checks occur during a real generation; current MCP checks occur during session startup. A connection/configuration record can therefore be present while runtime connectivity remains Unverified.
- Workstation Probe is local-host diagnostics only (Git/Node/Docker/llama-swap/native runtime). It does not validate provider credentials/model access or external MCP endpoint reachability.

### Recommended safe diagnostics contract
- **Provider:** explicit user action; select a specific non-revoked enrolled device owned by the credential-owning user; use the existing device-only credential fetch path and provider adapter there. Show a clear warning that a minimal completion test may consume billable tokens. Use a fixed bounded no-content prompt and a small output cap; no project context, user conversation or tools. Persist only provider/model identity, device id, tested-at, normalized status/failure category and adapter version. Do not persist the test prompt, generated text, raw response, headers or key.
- **MCP:** explicit user action against a selected ProjectRuntime/device. Reuse the same configuration fingerprint, workstation master consent and local approval gates as live sessions. Run only stdio `initialize`/`notifications/initialized`/`tools/list` or Streamable HTTP `tools/list` with the same legacy handshake fallback. Never call arbitrary tools as a health check. Persist project/server/device, config descriptor + runtime approval fingerprints, tested-at and a sanitized protocol/status category; never store command stdout/stderr, HTTP headers, raw response bodies, environment values or arguments containing secrets.
- Keep transport health separate from effective permission: show Project Enabled, workstation consent, exact local approval and Actor tool grant as separate required gates. A healthy transport does not grant tool use; a missing grant does not imply the endpoint is down.
- Model status explicitly: Not tested, Healthy, Degraded/Failed, Stale, Not eligible (consent/grant/approval missing), and Device unavailable. Invalidate or mark stale on provider model/base URL/key changes, MCP config/secret/Enabled/fingerprint changes, workstation consent/local approval changes, or device/transport changes. Actor profile grants affect eligibility, not the underlying endpoint's last transport check.
- Keep diagnostics optional and non-blocking; never auto-start a task, retry a failed pipeline, execute an MCP tool or silently spend provider tokens. Recheck device ownership, project access, current runtime binding and local consent at execution time.

### Scope
- Documentation only. No Provider/MCP test command, status table, API route, secret flow, workstation command or readiness behavior was implemented.

## 2026-12-06 — Project Knowledge and legacy review consolidation audit

### Confirmed current state
- **Navigation consolidation is implemented in open PR #356 (not yet in main):** desktop drawer, mobile More and Ctrl+K use Workspace / Project Knowledge / Delivery / AI & Runtime / Administration. Context, Decisions and Inbox are in Project Knowledge; Constraints remain a tab inside Context. On mobile, Inbox remains pinned in the bottom bar as a high-frequency destination and is intentionally not duplicated in More. Existing routes/deep links and permission conditions remain unchanged. Exact-head Linux/Windows/macOS CI passed; browser/mobile screenshot verification remains open. This is navigation grouping only; it does not merge the review workflows.
- **The source screens remain distinct and purposeful:** Context contains authoritative sections, compiled brief/export and Constraints; Decisions has decision lifecycle, supersede relationships and revision history; Inbox contains revision-bound proposals plus a collapsed legacy review panel. Keep these domain types and histories separate.
- **Inbox review is still partially unified.** Main list/filter/bulk action covers revision-bound proposals only. NeedsReview Context drafts, Proposed Decisions and Proposed Constraints remain in a separate secondary section with per-type actions and no shared sorting/filter/status model. The current follow-up branch `fix/inbox-review-visibility-2026-12-07` improves discoverability without changing semantics: neutral “Other review items” label, per-type count badges in the summary, and automatic expansion when any such item exists. The existing per-item actions remain unchanged. Bulk Accept intentionally applies only to selected Pending revision-bound proposals and calls the normal handler sequentially; other item types are not included.
- **Governance affordances are duplicated:** Proposed Decision can be accepted/deprecated from Decisions and from Inbox; Proposed Constraint can be activated/rejected from Context → Constraints and from Inbox. Both source screens and Inbox gate Decision/Constraint governance buttons on Project/Administer, while handlers independently recheck that permission. This duplication is consistent today, but there is no single primary review entry point and the labels/presentation differ.
- **Review permissions differ by resource and must remain visible:** `ReviewContextDraftHandler` uses `ProposalProjectAuthorization.CanWriteAsync`, which allows a Human project member (or inherited Org Owner/Admin/system admin) to approve/reject a NeedsReview Context draft. It requires the exact project, draft id, current NeedsReview state and expected revision; it writes ContentVersion and AuditEvent. By contrast, Decision and Constraint acceptance/activation/rejection always require `Project/Administer` (Owner/Admin/system admin). Application tests cover outsider denial, stale revision, Context approval/rejection with history/audit, ProjectMember denial for Constraint governance and ProjectMember denial for Decision governance.
- **Shared chronological queue remains unimplemented.** The backward-compatible CreatedAt DTO support and Inbox discoverability are now combined in open PR #367; exact head `d16c3a0fb8ceff0f777507dfa5474dbae80d802a` passed Linux/Windows/macOS CI run `47779521063`. PR #368 is closed unmerged as superseded by #367. Context uses `UpdatedAt`; Proposal, Decision and Constraint use their own immutable `CreatedAt`. The Inbox still retrieves each source through separate List handlers, so it has no stable cross-type queue, unified type/status filters or paging. Next: one Human-only, exact-project `ListReviewQueueHandler` with per-source authorization, normalized item kind/status, `CreatedAt`, `LastChangedAt`, revision and safe actor label; for Decision/Constraint use the latest matching `ContentVersion` by exact ProjectId + TargetKind + TargetId when activity time is needed. Order by activity timestamp descending with deterministic kind/id tie-breakers. Keep `ExpectedRevision` and existing resource-specific actions per item. Proposal bulk Accept remains the only batch operation and must continue to report partial success.
- **Revision-bound proposals have their own permission model:** ordinary Task/Context/Project-description proposals are member-reviewable; Decision/Constraint/Milestone governance proposals require the elevated admin path. RepoPatch remains docs-writer and server/workstation validated. Do not flatten these rules into generic "Reviewer" membership.

- **Inbox discoverability + source timestamps (PR #367):** the legacy group is now labeled `Other review items`, shows counts for Context drafts/Proposed Decisions/Proposed Constraints, expands when actionable items exist, and renders local source-correct timestamps. Member Context review and Owner/Admin-only Decision/Constraint governance affordances are preserved. Exact-head Linux/Windows/macOS CI run `47779521063` passed; PR #367 remains open/unmerged. PR #368 was closed unmerged as superseded by #367.

### Recommended consolidation
- Make one Project Knowledge navigation group/entry for Context, Decisions, Constraints and Review/Inbox, while retaining direct routes/deep links for compatibility.
- Make Inbox the primary unified overview for every reviewable item, with one chronological/filterable list and resource-specific cards/actions. Keep separate adapters/handlers and explicit per-item permission affordances; Context drafts can be member-reviewable while Decision/Constraint governance remains Owner/Admin-only.
- Keep source screens as authoring/detail/history surfaces. Decide whether governance actions remain available there as secondary shortcuts or are removed only after verifying all route/API/MCP consumers and the Inbox's discoverability/accessibility.
- Do not include Conflicted proposals in ordinary "Pending approval" counts without a distinct resolution status; keep conflicts visible as a separate attention state. Keep bulk acceptance limited to compatible Pending proposals unless a safe per-type batch contract is separately defined.
- Tests should assert both visibility and handler-level denial for Member/Owner/Admin across Inbox and source screens; preserve stale revision, audit and content-history semantics.


## 2026-12-06 — Shell navigation and Settings IA audit

### Confirmed current state
- **Desktop shell groups:** MainLayout currently uses Operate (Overview, Tasks, Backlog, optional live Pipeline), Intelligence (Agents, Workstations, Context, Chat, Provider Connections), Planning (Decisions, Roadmap, Reports), and Govern (Inbox, Project Settings, conditional Organization/Billing, Settings). Command Palette repeats the same four groups and only filters static navigation commands.
- **Mobile shell differs by presentation:** Dashboard, Board, Inbox and Chat occupy the fixed bottom bar; the More menu lists Pipeline, Backlog, Agents, Workstations, Connections, Context, Roadmap, Decisions, Reports, Projects, Organization, Create Project, Billing and Settings separated by dividers but without the same named semantic groups. This is not a missing route, but desktop/mobile emphasis and grouping are not a single shared information architecture.
- **Proposed target grouping is not implemented:** Workspace; Project Knowledge; Delivery; AI & Runtime; Administration. Current categories split Project Knowledge (Context/Decisions/Inbox), split Delivery (Roadmap in Planning, project Git policy in Project Settings, task landing in Task Detail), and place Provider Connections alongside Agents/Workstations under Intelligence.
- **Settings page is already decomposed:** /settings has Preferences (theme/timezone), Account & Security (password/TOTP), AI/Chat defaults, and a role-conditional Organization Data Export tab. Do not split these into more routes solely for decomposition.
- **AI & Runtime scope boundaries are already visible inside Agents:** nested User-level vs Project/Contextual scopes; User-level templates/profiles/model registry and role bindings are not the same owner as project MCP definitions or runtime diagnostics. Provider Connections are user-owned and remain a separate route; Workstations are device-owner controls; ProjectRuntime bindings and project Git settings live in Project Settings.
- **Workstations and Project Settings already have effective internal decomposition:** Workstations has Workstation / Probe / Daemon Updates / Commands tabs. Project Settings grouped tabs were delivered by PR #300 while preserving /project/settings and its deep links. No additional navigation layer is needed inside these screens unless behavior grows.
- **Visibility conditions exist and must be preserved:** live Pipeline link is conditional on open activity; Organization/Billing links are permission-gated; export tab is separately role-gated. A shell regrouping must keep those checks and existing URLs, not imply that a group grants permission.

### Recommended next UI IA step
- Reorganize labels/group membership in the existing MainLayout and Command Palette only after the target map is approved: Workspace → dashboard/board/backlog/pipeline; Project Knowledge → context/decisions/inbox; Delivery → roadmap/reports and explicit task/release delivery links; AI & Runtime → agents/workstations/chat/provider connections; Administration → project settings/organization/billing/account settings.
- Reuse the current routes and conditional visibility; no backend/API or persistence change is required for a pure shell regrouping.
- Give the mobile More menu the same conceptual group order (compact labels/separators are sufficient) while retaining the four pinned bottom actions and their current destinations. Do not simply copy the desktop list in a different order.
- Keep provider credentials, project MCP config, workstation consent and runtime binding visibly scoped to their true owners. The AI & Runtime group is a navigation grouping only, not a unified shared-settings surface.
- Keep /settings nested tabs and nested Agents/Workstations/Project Settings structure; browser verification for desktop/mobile focus, keyboard navigation, scroll ownership and permission-conditional links remains in Phase 7.


## 2026-12-06 — Generic workstation command stop/ack audit

### Verified current behavior
- `WorkstationCommand` has Pending/Running/Succeeded/Failed/Cancelled, a claim generation (`Attempts + 1`), `ClaimInstanceId` and a lease. There is no StopRequested state, stop-request id/time, termination acknowledgement or process-exit evidence. `WorkstationCommand.Cancel()` can transition a Running row directly to Cancelled without a workstation acknowledgement.
- The normal device API exposes claim, complete and progress. `ClaimNextCommandHandler` can also claim a `ControlOnly` queue, but that lane is explicitly filtered to `ChatAbort`, `ChatSwitchAgent` and `ChatReplyForm`. There is no generic StopCommand route or control message for an arbitrary running WorkstationCommand.
- `DaemonCommandLoop` executes the claimed command with the daemon-loop cancellation token and posts one normal completion. Its side control poller exists only while a ChatPrompt/RunPipelineSession is running and only handles `ChatAbort`, `ChatSwitchAgent` and `ChatReplyForm`. Separately, Pipeline has a cooperative progress-feedback path: while a `RunPipelineSession` turn is active, `DaemonCommandExecutor` publishes progress every `DaemonTiming.ChatPollInterval` (250 ms). A server Conflict/NotFound/Unauthorized/Forbidden response from that progress call cancels the local `turnCts`; this is not a generic control-lane Stop command and is not an acknowledgement protocol.
- `DaemonCommandExecutor` passes the loop token into the underlying executor. `ProcessRunner.RunAsync` and `ProcessControl.KillAsync` can kill a local child process tree and wait when that token is cancelled; the current server has no per-command mechanism to cancel that token. ProcessJob's Windows kill-on-job-close is daemon-lifetime cleanup, not a command-specific stop protocol.
- Server-side cancellation patterns have materially different semantics:
  - **Pipeline (`RunPipelineSession`):** cancellation closes the Pipeline session/subtask and transitions the matching Pending/Running command to terminal `Cancelled`, clearing its lease. The daemon's next 250 ms progress POST is rejected by `ReportCommandProgressHandler` because the command is no longer Running/current-generation (or the session/subtask is no longer active). `PublishActivityAsync` treats Conflict/NotFound/Unauthorized/Forbidden as cancellation and cancels `turnCts`; that token flows into `runtime.SendPromptAsync` and token-aware tools. `NativeCommandRunner` kills the child process tree and waits for exit when its execution token is cancelled. This is a real *cooperative* stop path for a connected daemon while it is publishing progress, not a durable Stop request. A network interruption is deliberately treated as telemetry failure and the turn continues; if the daemon is offline or does not reach another progress publish, server cancellation cannot be delivered. The server marks the command Cancelled before local exit and rejects its later normal completion, so it still has no process-exit acknowledgement and cannot prove when/if the process stopped.
  - **ReviewCheck and ordinary synchronous commands:** the progress handler does not accept `RunReviewCheck`, and the ordinary command loop has no generic stop poller. Server cancellation changes the row/token state but does not signal the active local `CancellationToken`; the operation may continue until its local timeout/natural exit or daemon shutdown. PR #374 makes review/eval checks kill and wait for their child process when that local token is cancelled, but does not connect server cancellation to it.
  - **Interactive Chat:** uses its separate `ChatAbort` control command while the prompt's control lane is running. This is not a generic cancellation facility for other command kinds.
- **Harness-token nuance:** Before PR #370, Pipeline cancellation did not explicitly revoke the token row, but `ApiTokenAuthMiddleware.IsHarnessTokenActiveAsync` re-read the exact command and accepted a Harness token only while that command was still Running with an active lease and matching daemon instance. Therefore the next authenticated harness request was denied after the server set Cancelled, even though the token row remained unrevoked. **Open PR #370** adds the missing durable `RevokedAt` transition for Harness tokens bound to the exact Pipeline command ids before the terminal command update; its regression test covers two claimed commands/tokens. This makes persisted credential invalidation consistent with runtime detach. It remains authorization containment, not process termination: already-authenticated in-flight requests may finish and local execution can continue without further project API calls.
  - Runtime detach/effective-access revocation enumerates Pending and Running runtime commands to revoke their command-bound Harness tokens, but only changes Pending commands to Cancelled. The helper explicitly documents that a running local process may outlive access revocation. Token revocation blocks future authenticated project API calls; it does not terminate the local process.
- `StaleCommandRecoveryService` is a separate failure/requeue mechanism for expired leases when device state establishes a revoked/offline/restarted process or a long-stale attempt. It cannot deliver a stop to a daemon that is still online and executing. The Pipeline progress-feedback path can cooperatively cancel an active turn only while the daemon can reach the progress endpoint; it does not cover `RunReviewCheck` or every synchronous command kind.
- Therefore `Cancelled` currently describes the server-side queue/session transition, not necessarily confirmed local process termination. The UI/result must not claim that a process has stopped solely because a row is Cancelled or its command token is revoked.
- **UI wording containment:** PR #369 replaces Task Detail's “Work cancelled” snackbar with a localized statement that cancellation was recorded on the server and an already-running workstation process may continue until it exits. Exact-head Linux/Windows/macOS CI passed; the PR remains open/unmerged. It is wording/localization only and adds no stop acknowledgement or process-exit proof.
- **Credential containment:** PR #370 adds durable `RevokedAt` for Harness tokens bound to the exact Pipeline command IDs before their terminal cancellation transition. Exact-head Linux/Windows/macOS CI passed; the PR remains open/unmerged. This prevents subsequent authenticated harness API calls but does not stop local execution; already-authenticated in-flight requests may finish.
- **Local cancellation propagation:** PR #374 passes the daemon command cancellation token into `EvalCheck.Execute` for review/eval checks. `ProcessRunner` kills the child process tree, waits for exit and drains output once that local token is cancelled; exact-head Linux/Windows/macOS CI passed and the PR remains open/unmerged. This closes a local token-propagation bug only. A server cancellation of `RunReviewCheck` still does not trigger the daemon-loop token. This differs from Pipeline turns, which have the cooperative 250 ms progress-feedback cancellation path described above; neither path returns a durable process-stop acknowledgement to the server.

### Required generic stop/ack contract
- Introduce a durable, idempotent stop request bound to exact DeviceId + CommandId + claim Generation/ClaimInstanceId. A stop request must be separate from ordinary queue cancellation so pending commands can still be cancelled immediately without involving a process.
- Keep the running command in a non-terminal StopRequested/Stopping state until the owning daemon receives the request. The daemon must map the exact active command generation to a linked cancellation source and, where available, the process/process-tree handles or runtime-specific Abort/Stop operation. Do not cancel a later retry that reuses the same CommandId with a higher generation.
- The daemon must cancel the underlying work, invoke runtime-specific abort/stop where needed, kill the child process tree when the operation is process-backed, wait for the process/runtime to reach a documented terminal condition, and then send an explicit stop acknowledgement containing the exact request id, command id, generation, outcome and safe termination metadata. A queued stop that arrives after natural completion must reconcile as AlreadyCompleted, not kill an unrelated process.
- Only after the matching acknowledgement may the server transition StopRequested to confirmed Cancelled. If the device is offline, revoked, has restarted, or never acknowledges, preserve an Unconfirmed/Unknown outcome and let lease/process-instance recovery resolve it only when the daemon instance is proven gone; never infer termination from credential revocation alone.
- Normal Succeeded/Failed completion, stop acknowledgement and lease recovery must use guarded compare-and-swap updates on status + generation so only one terminal transition wins. Retry delivery of stop requests and acknowledgements idempotently; keep audit records for requested, acknowledged, timed out/unconfirmed and recovered outcomes.
- Define command-kind handling explicitly: local process commands use process-tree termination; provider/model runtimes use their Abort/Stop contract; Git/repository operations must finish or roll back to a safe point before acknowledging; daemon self-update/restart has its own lifecycle. Do not expose an unrestricted shell kill endpoint.
- Add cross-platform tests proving a running child is actually gone before confirmed Cancelled, server status alone cannot produce a positive acknowledgement, stale generations cannot stop a later attempt, duplicate stop/ack is idempotent, natural completion races are safe, and offline/revoked-daemon recovery remains Unknown until process absence is established.

### Scope and priority
- This is a control-plane/application/CLI protocol change, not just a UI change. It is separate from task-session cancellation and must be designed before claiming effective-access revocation guarantees the stop of already-running local work.
- Keep the current distinction: revoking a command-bound token is an authorization containment measure; process termination is a separate, acknowledged operation.


## 2026-12-06 — Native command execution and Project MCP trust-boundary audit

### Native `run_command` — verified behavior
- Workstation-local `commandPolicy` defaults to Ask. Off disables command/service execution tools. Ask requires a per-command user decision unless an exact approved prefix applies to the current manifest/workflow fingerprint. Auto skips the consent prompt but still applies the argv validator and isolated worktree. This is explicitly stated in the Workstations help and SECURITY.md; Auto is not a sandbox.
- Agent Profile is a second gate: `CommandsEnabled` must be true. Applying a user override uses `basis.CommandsEnabled && custom.CommandsEnabled`, so a user cannot enable commands on a built-in profile that forbids them. Explorer, docs-writer and knowledge-curator have commands disabled; read-only verifier can run verification commands. Pipeline execution is narrower: only Actor with TaskId + SubtaskId can execute commands; Planner/Review cannot. Plan mode removes/blocks command and service tools.
- The command is a bounded argv vector (`UseShellExecute=false`), not a shell string. Validation blocks shell/interpreter/network executables in the deny set, global installs, direct `git push`/repository-changing Git subcommands and Git external-helper/config overrides; Git inspection is an explicit read-only subcommand allowlist. It rejects explicit argv path values that resolve outside the worktree and rejects paths to external executables. This validator checks the command and its arguments, not filesystem/network behavior inside a program or script.
- Ask approvals are local to the project and keyed to the manifest/workflow fingerprint; manifest/CI files are discovery sources, not consent. The command form shows the full argv and the prefix that will be remembered. `always` approves a prefix for the project; trailing argv arguments may vary, while the validator still runs on every invocation. Changes to reviewed manifests/workflows invalidate remembered approvals. Auto does not require either a prefix approval or the prompt.
- Native command children receive a rebuilt environment allowlist; Beacon API tokens/provider keys and arbitrary daemon environment variables are not forwarded. HOME/profile, temp and package-manager caches are redirected to session/project-local locations. Output/logs are bounded and paged, timeouts and process-tree termination exist, and the session uses a detached Git worktree. These are useful containment and correctness measures.
- **Not an OS security boundary:** SECURITY.md explicitly states child processes run with the workstation user's OS permissions. Repository scripts, test/build code, package lifecycle hooks and compiler plugins can still read arbitrary user-accessible absolute paths, access the network and write outside the worktree. The worktree isolates Git/file changes from the original checkout; it does not restrict OS capabilities. A restricted container or dedicated low-privilege OS account with controlled mounts/network is required for a stronger boundary. Do not describe `run_command` as unable to access other user files.

### Project MCP — a separate trust path, not `run_command`
- Project MCP servers are available only when the project definition is Enabled, the workstation-wide `AllowProjectMcpServers` switch is on, and a matching local approval exists for the exact project/server descriptor and runtime fingerprint. The local grant is rechecked immediately before a stdio process starts. A changed executable/script/dependency/config fingerprint requires fresh local approval.
- Stdio MCP validation resolves the executable, requires local script/loader entrypoints and dependency files to remain inside the authorized project root/worktree (including physical symlink resolution), fingerprints executable/script/dependency identity, and rejects unpinned package launchers and remote Deno entrypoints. Command-line credentials are rejected. External stdio child environments are allowlisted plus explicit project-configured values; they do not receive the Beacon API token used by the separate built-in `beacon mcp` client process.
- Streamable HTTP MCP endpoints require HTTPS, except loopback HTTP; endpoint user-info, query and fragment are rejected. Credentials are kept in configured headers/environment and withheld from settings DTOs/fingerprints as designed.
- Interactive native chat can expose enabled locally approved project MCP servers after workstation consent. Pipeline Actor receives only servers/tools matched by its effective `AllowedMcpTools` grant (exact tool alias or exact server wildcard); Planner/Review do not receive these external MCP clients. `McpServerGrantPolicy` resolves overlapping server prefixes by longest exact owner.
- External MCP calls do not pass through `CommandExecutionPolicy`: the local executable denylist, argv path checks and run_command consent do not constrain what an approved MCP server's own tools can do. For stdio, the server code runs with the workstation user's OS permissions; for streamable HTTP, the remote service performs its own actions. This is a separate explicit integration trust boundary, not a bypass of the run_command path. `AllowedMcpTools` is enforced by the trusted native client, not by a general server-side OS sandbox; tool descriptions/results are untrusted content.

### Audit conclusion / follow-up
- Current design is internally consistent if product language is precise: worktree + argv checks + local consent are defense-in-depth and protect the original checkout from ordinary agent edits; they do not confine a malicious repository or trusted third-party MCP server to the worktree.
- Keep Ask as the default. Make Auto's consequence explicit at the setting point: it suppresses command consent and must be treated as a deliberate trust choice. Keep Project MCP consent separate from commandPolicy; approving one does not authorize the other.
- If ProjectBeacon needs a security guarantee that builds/scripts/MCP processes cannot read user files outside the project or use unrestricted network, define an OS isolation architecture (restricted account/container/AppContainer, explicit read/write mounts, network egress policy, secret isolation and lifecycle cleanup). Do not try to achieve that guarantee with more argv deny-list entries.
- Review the one path-validation error message that currently says the agent session cannot access the real project directory: it should describe only the explicit argv path rejection, because a program can still access that directory under the user's OS permissions. This is a wording correction, not evidence that the underlying command validator is bypassed.


## 2026-12-07 — Project Runtime model-proxy consent and target selection

### Confirmed security boundary and implementation
- The previous `DeviceLlamaSwapProxy.FindOnlineDeviceAsync` first attempted a ProjectRuntime, but if no attached runtime was online it fell back to the newest online device owned by any ProjectMember. That exposed private loaded-model and host CPU/RAM/GPU telemetry and could route Owner/Admin Reload/Unload to a workstation whose owner had never attached it to the project.
- PR #365 (`fix/proxy-requires-project-runtime-consent-2026-12-07`) removes that fallback. Status and control now resolve only an online device referenced by ProjectRuntime for the exact ambient project; no project scope/no online attached runtime fails closed without exposing device/host details.
- `ReloadProxy` and `UnloadProxy` are now ProjectRuntime-scoped workstation commands. Enqueue carries the exact ProjectId, is serialized by the shared project mutation lock, rechecks effective device-owner access (direct ProjectMember or inherited Org Owner/Admin), resolves the exact ProjectRuntime binding and persists a project-scoped command. Detach/revocation therefore serializes with enqueue and cancels pending proxy commands.
- Tests cover private online member device without binding, offline attached runtime while another member's private device is online, inherited Org Admin runtime owner without direct ProjectMember, and command catalog scope. Exact-head PR #365 CI passed Linux, Windows and macOS.

### Runtime Diagnostics target-selection implementation — PR #375, CI pending
- PR #365 removed the privacy-breaking member-device fallback and is independently green on Linux/Windows/macOS. A separate predictability issue remained: when multiple ProjectRuntimes were online, the proxy selected the newest heartbeat and the UI could not choose the target.
- PR #375 adds a diagnostics-specific workstation selector, independent of the existing Apply-on-device selector. A sole online attached runtime is selected automatically; multiple online attached runtimes require explicit user selection; offline options are disabled.
- Status, reload and unload now carry the exact `DeviceId`. `DeviceLlamaSwapProxy` verifies that the requested device is online and is bound by ProjectRuntime to the exact ambient project. Without a target it proceeds only when exactly one attached runtime is online; multiple candidates and unattached/offline IDs fail closed without enqueuing a command.
- Application tests cover ambiguity, exact per-device status, unattached IDs, no-target command suppression and target forwarding. EN/RU/DE/JA/ZH resources are included. Keep this item open until PR #375's exact-head Linux/Windows/macOS CI passes and the PR is merged. Preserve ProjectRuntime consent, project mutation locking and detach/revocation synchronization.


## 2026-12-07 — Explicit post-pin task worktree migration audit

### Confirmed current implementation
- The server-side task pin is `TaskItem.PipelineDeviceId`. `PinPipelineDevice` is immutable once set; `TryPinTaskWorkstationAsync` is a compare-and-set that only writes when the current value is null. No Application/API command or handler currently performs an authorized old-device → new-device pin migration.
- The persistent task Git workspace is not a server-side artifact. On the daemon that owns the pin, `AgentTaskWorktree.CreateAsync` creates/attaches the local branch `beacon/task/{taskId:N}` at `{WorktreeRoot}/{projectId}/beacon/task/{taskId}`, outside the user's source checkout. A sidecar `.beacon.json` records Version, ProjectId, TaskId, RepositoryRoot, WorktreePath, BranchName, BaseBranch, BaseSha, CreatedAt and optional verified landing evidence. The metadata and actual repository/worktree paths are checked before reuse.
- `CommitChangesAsync` commits only changes beneath the authorized configured project directory. When Actor sessions finish/dispose, remaining changes are saved as local WIP commits. Those commits are in the workstation's local Git object database; this code path does not push every WIP commit to origin. GitHub PR publication is a separate explicit operation.
- `TaskWorktreeLifecycle` is a local inventory/cleanup mechanism. It verifies local metadata, branch/worktree identity, dirty status, landing evidence and retention before cleanup; it is not a migration or transfer protocol.
- `ProjectGitSyncPreflight.ResolveTaskWorkstationAsync` resolves the saved task pin first and never substitutes another workstation when the owner is offline or detached. Its history inference is read-only for legacy rows; ambiguous command history blocks rather than choosing a device.
- A source worktree may contain local commits absent from origin and may be dirty if a process or recovery path has not completed. Changing only `PipelineDeviceId` would strand those objects on the old machine and could create two divergent task workspaces.

### Required migration contract before implementation
- Migration is explicit and human-authorized. The source and destination must each be valid, online, non-revoked, native ProjectRuntime bindings for the exact project; destination selection cannot fall back to another member's private/unattached workstation.
- Acquire a task migration lease/row lock and freeze new Pipeline/session/GitSync/Landing command admission for that task. Refuse migration while any source command is Pending/Running, any session can still write, a Landing/GitSync operation is active, or the source worktree lease is held. Do not report Cancelled as process termination without stop/ack evidence.
- The source daemon must finish the current session, preserve/commit the WIP state, verify the task branch name and full HEAD SHA, ensure the worktree is clean and the branch/repository metadata match the server task/project. A dirty or unavailable source must leave the pin unchanged and return a recoverable conflict; never discard uncommitted files.
- Transfer a bounded, authenticated task-worktree snapshot containing the Git objects/ref for `beacon/task/{taskId}`, exact base ref/SHA and sidecar metadata. Do not require pushing a private task branch to a customer remote just to migrate it; if a remote PR already exists, verify its head SHA separately and do not treat remote as authoritative for unpushed work. Transfer only the authorized project directory; keep repository siblings and unrelated user files out of the bundle.
- Destination imports into its own configured project repository and safe WorktreeRoot, validates repository/project identity, branch name, base, full object graph and exact HEAD SHA, verifies a clean worktree and sidecar metadata, and runs an execution-readiness preflight. Provider keys, model assets, local MCP approvals and device credentials are device-owner state and must not be copied as part of the task worktree; the destination must independently satisfy the required provider/model/profile/MCP readiness checks.
- Only after destination verification and source stop acknowledgement, atomically compare-and-set `PipelineDeviceId` from the exact source id to destination id and advance a server-side worktree generation/fencing token. Every future command/session must carry the new generation and exact DeviceId; stale commands from the previous owner must fail closed. Keep old source data quarantined until destination acceptance is committed and a safe rollback window expires.
- Any failed transfer/validation/CAS rolls back admission and leaves the original pin and source worktree intact. The UI must show source, destination, pinned HEAD SHA, transfer phase and recovery status without exposing local filesystem paths. A task's prior session/device history remains immutable; only future sessions use the new device.

### Scope
- No migration endpoint, schema, worker protocol or UI is implemented by this audit entry. The current immutable pin behavior is deliberate data-loss protection, not an ordinary preference that can be changed in place.


## 2026-12-07 — Pipeline analytics source-data clarification

- Rechecked the Pipeline session model, completion path, command envelope and retry handler. `PipelineSession` has no typed usage metrics or normalized outcome/attempt lineage. `PipelineActivityV1` is a versioned latest activity snapshot (state/activity/parts/forms); it does not define normalized token/cost/context/time fields.
- Successful `RunPipelineSession` execution does return `promptTokens`, `completionTokens` and `assistantMessages` in the workstation command `ResultJson`. `WorkstationCommand.Succeed` persists that result JSON, but `PipelineSessionCompletion` currently only consumes the external session id and commit SHA; it does not map usage into a Pipeline usage record/DTO. This is raw command evidence, not yet a stable normalized analytics contract. Failed/interrupted turns may not have a complete usage payload. No cost, context limit or generation seconds are included in this result object.
- Distinguish three counters: `WorkstationCommand.Attempts` is the lease recovery re-queue count for one command; `RetryPipelineSessionHandler` creates a new PipelineSession row without parent/attempt lineage; `Subtask.ReopenCount` increments for review reopens. None is a substitute for the others. There is one partial Actor-report sequence: `TaskWorkspaceReports.Create` assigns a `report/<subtaskId>/attempt-N` key by counting prior `Kind == Report` sections for that Subtask and stores the originating `AuthorSessionId` when available. Success (`ReportSubtaskResultHandler`), explicit failure (`FailSubtaskHandler`) and some failed command completions publish these immutable report sections. This number is a report ordinal, not a PipelineSession attempt number: sessions closed/cancelled before producing a report, Planner/Review retries, and session-level retries without a report are not represented. Do not use the report key as the denominator for retry rate.
- `SessionStatus.Closed` is reached by normal completion and by approval/cancellation/force-close/recovery paths; `Failed` covers confirmed command/session failures. A normalized terminal outcome/close reason is needed before computing success/failure rates.
- Updated the P2 roadmap wording to preserve the available raw telemetry while keeping absent values unknown. No runtime or schema change in this audit pass.


## 2026-12-07 — Task state and Milestone analytics verification

- **Milestone history is already durable and visible.** Create/Update/Close/Reopen use ContentWriter; the immutable ContentVersion snapshot for a Milestone includes Name, Description, Order, CreatedAt, ClosedAt and the linked TaskIds, with Revision, ChangedByType/Id and timestamp. Roadmap loads these ContentVersions and renders/restores the snapshot. No duplicate Milestone transition table is needed for close/reopen history.
- **Task content history is not task state history.** ContentWriter snapshots only Task Description and ReviewNotes for ContentTargetKind.TaskDescription; it does not snapshot Status, CompletedAt, PipelineStage or SubStage. Existing Task Content History therefore cannot reconstruct task status transitions.
- **Status writers are separate and do not produce a normalized transition record.** ChangeTaskStatusHandler changes the current Status/CompletedAt row. FinishWorkHandler performs guarded done/failed transitions and may add a generic work.finished AuditEvent and a human TaskComment; that audit detail records only the result code, not exact old/new statuses, and comments are not a complete event stream. Pipeline review verdict/close and Cancel/Restart paths also update Task Status/PipelineStage directly without a TaskStateTransition row. A work.finished event must not be treated as proof of every status transition.
- **Completion timestamps lose historical cycles.** Done sets CompletedAt; transitioning Done→InProgress uses ResetToTodo and clears it. CancelPipeline and ResetPipeline also clear it. A later Done overwrites the single timestamp. Consequently, multiple completion/reopen cycles, prior completion times and task cycle-time trends cannot be reconstructed for historical tasks.
- **Reports remain snapshots.** GenerateReportHandler records board counts and task id lists at the generation time. It does not record future status transitions.
- Follow-up: add an immutable TaskStateTransition record for each successful status change, including FromStatus/ToStatus, actor, UTC timestamp, reason/source workflow and safe idempotency/concurrency reference. Define how pipeline Close, Review Reopen, Cancel, Restart, Work finish and manual status changes are represented. Build project analytics only from transition records, marking pre-migration history Unknown/Partial; reuse Milestone ContentVersions as the existing milestone history source.


## 2026-12-07 — Chat / ChatDock consolidation follow-up

### Reconfirmed host responsibilities
- `/chat` and global `ChatDock` share `ChatPane`, but `ChatPane` is presentation only. Each host independently loads the model registry/preferred model, owns session/parts/model/draft state, sends prompts, aborts work and runs its own polling loop.
- `/chat` is the full workspace: session list, create/select, rename/archive, model selection, Plan/Act, reasoning effort, interactive forms/tool output, retry, abort and usage/context display.
- Dock has two distinct capabilities worth keeping: current-page/task context injection and Waiting Pipeline task links. It can select/create a conversation, show a model selector/composer, send and abort. It intentionally lacks full history management and retry, but still exposes a large part of the full workflow and separately owns most of the same state/poll logic.
- The task context is derived from the current route via an actor-authorized `GetTaskHandler` call. Dock's prompt includes a bounded page/route label and passes the exact `TaskId` to `SendChatPromptRequest`; the Application handler verifies that Task belongs to the ChatSession's Project.

### New continuity and polling gaps confirmed
- `ChatDock.OpenFullChat` navigates to `/chat?sessionId=...` only. `Chat.razor` accepts `sessionId` but has no task-context parameter, and its Send handler does not pass `TaskId`. Therefore opening the full workspace from a Task page preserves the ChatSession identity and existing message history, but loses the current Task context for subsequent prompts. Preserve the context as an explicit task id (not a client-supplied title/body), then re-resolve it through the authorized task handler in `/chat` before using it.
- `MainLayout` always hosts `ChatDock`. Dock sets `_visible = false` on `/chat`, but `OnInitializedAsync` still starts `PollAsync`, whose loop calls `ReloadWaitingTasks` before testing `_open` or `_visible`. Thus the hidden Dock continues a Waiting Pipeline task query on the full Chat route. Pause Dock-only polling while the host is hidden and refresh on return; retain the waiting-task badge while Dock is actually available.
- Existing tests cover ChatPage/Dock rendering, Dock hide-on-`/chat`, shared ChatPane behavior and transient poll recovery. There is no test covering Task context preservation across Dock → full Chat, no test asserting the same TaskId reaches prompts from both hosts, and no test proving hidden Dock stops its waiting-task poll.

### Phase 2 acceptance updates
- Extract a shared Chat controller/state boundary before removing host features; `ChatPane` alone does not remove duplicated lifecycle/polling logic.
- Keep `/chat` as the sole full workflow. Reduce Dock to an active-session quick prompt, abort, safe task/page context, compact state and Waiting Pipeline links; move session history, rename/archive, retry and full diagnostics to `/chat`.
- Preserve the exact ChatSessionId during handoff and preserve/re-authorize Task context. Add regression tests for handoff, same-session continuation, TaskId propagation, abort, pending forms/tool output and hidden Dock polling.
- Ensure only one active poll/controller owns a session at a time; the hidden Dock must not poll while `/chat` is active. Do not merge ChatSession with PipelineSession or alter task Pipeline semantics.


## 2026-12-07 — Generic daemon stop/ack: command-by-command audit

### Confirmed control paths
- **Chat is the only explicit stop-command path.** `AbortChatHandler` marks the ChatSession aborted and queues `ChatAbort` on the Control lane. While `ChatPrompt` is running, `DaemonCommandLoop` runs the separate control poller; `DaemonChatSession.AbortAsync` cancels the exact active-turn token, calls `NativeAgentRuntime.AbortAsync`, waits for the active turn and stops session services. The daemon then posts completion for the separate ChatAbort command. This is the closest existing stop acknowledgement, although ChatSession itself is marked aborted before that completion arrives.
- **Pipeline has cooperative progress-rejection cancellation, not a server-observed stop acknowledgement.** CancelPipeline/CancelSubtask closes the relevant session/subtask and `PipelineSupport.CancelPipelineCommandsAsync` moves matching Pending/Running `RunPipelineSession` commands to terminal Cancelled. The next exact-generation progress POST is rejected by `ReportPipelineProgressHandler`; the daemon cancels the linked turn token, calls `NativeAgentRuntime.AbortAsync`, waits for the active turn, then stops services. `NativeCommandRunner` kills and waits for the child process tree when that token reaches it. However the server has already persisted Cancelled; the subsequent normal completion is rejected by the expected-status compare-and-swap. No StopAcknowledged/process-exit receipt is stored. If the daemon is offline or progress HTTP calls continue failing as telemetry errors, the remote status change does not promptly reach the process; the local turn relies on its own idle/absolute timeout or a later successful progress poll.
- **Progress is not a generic control protocol.** `ReportCommandProgressHandler` accepts only `UpdateClient`, `RunPipelineSession`, `ChatPrompt` and `ApplyProposalPatch`, and their semantics differ: Pipeline uses state-aware transaction/rejection to abort; ChatPrompt progress renews its lease (especially while waiting for a form) and is stopped by ChatAbort; ApplyProposalPatch progress only persists activity and renews the lease while waiting for an Actor worktree; UpdateClient progress stores telemetry and logs reporting errors but does not request process termination. No progress endpoint semantics provide a universal StopRequested signal.
- **ReviewCheck can be marked Cancelled without stopping its local process.** CancelPipeline also locates Pending/Running `RunReviewCheck` commands by their ReviewRunId and changes their server rows to Cancelled. ReviewCheck is not accepted by the progress handler and is not serviced by the Control lane. PR #374 adds a local CancellationToken to `EvalCheck.Execute`, kills/waits the process tree and drains output when that token is cancelled; current exact head `881ccfe1` passed Linux/Windows/macOS. But there is no server-to-daemon route that cancels this token when the ReviewCheck row is marked Cancelled. PR #374 remains open/unmerged.
- **Other long-running commands have no remote stop path.** `RunEvalTurn` performs AbortAsync + waits for runtime Ended on its own local timeout/cancellation and preserves its isolated workspace when abort is not acknowledged, but the server does not remotely cancel its local token. GitSync, GitLand, ReleasePrepare and PublishRelease use the main command lane and do not poll a generic control queue; their local CancellationToken is currently driven by daemon shutdown/operation timeout, not a server Stop request. Most other Main-lane commands are likewise processed synchronously; the separate side poller is started only while ChatPrompt or RunPipelineSession is running and only claims ChatAbort/ChatSwitchAgent/ChatReplyForm.
- **Runtime access revocation is credential invalidation, not process termination.** `CancelPendingRuntimeCommandsAsync` revokes command-bound Harness tokens for Pending/Running commands but changes only Pending command rows to Cancelled. A Running local process can continue executing local operations even after its API token is unusable. PR #370 explicitly persists `RevokedAt` for exact Pipeline command tokens; exact head `99faf55c` passed Linux/Windows/macOS, but the PR remains open/unmerged and does not stop the local process.
- **Lease recovery is a stale-command policy, not a process-exit receipt.** `CommandRecovery` decides a Running row is stale only after its lease expires and either the claiming daemon instance is gone/offline/replaced or a 30-minute long-stale grace expires even if the same process is still heartbeating. At-most-once commands fail; idempotent commands can be re-queued once and then fail. This resolves lost claims/acknowledgements under bounded-client-time assumptions, but it does not persist proof that the original child process exited. A late completion after a terminal state is rejected by `CompleteCommandHandler`'s expected-status compare-and-swap.

### Contract required to close the gap
- Introduce an exact `CommandId + Generation` stop lifecycle: `StopRequested` → daemon receives a Control-lane stop request for that exact running generation → cancels the owning runtime/operation token → aborts runtime services and kills/waits owned child-process trees → posts `StopAcknowledged` with process/runtime outcome and completion time.
- Keep `StopUnconfirmed/Unknown` when the daemon is offline, loses its control channel or cannot establish exit. Do not equate server-side Cancelled, token revocation, lease expiry or a rejected late completion with confirmed process termination.
- Make retries/recovery operation-aware: do not requeue an uncertain side-effecting operation merely because its lease expired; require process absence or an idempotent/reconciliation contract. Preserve task worktrees and local files while stop outcome is unknown.
- Do not add a separate stop implementation for each page. The daemon command catalog should describe stop capability/strategy per command kind, and the one control protocol should route to that strategy. ChatAbort remains a specialized user-facing action but can share the underlying stop/ack machinery.

No runtime code or SaaS/control-plane behavior was changed in this audit pass. PR #370 and PR #374 are supporting local/credential safeguards, not completion of the generic protocol.


## 2026-12-07 — Review, Dashboard and execution-integrity follow-through

- **Inbox discoverability (open PR #367):** the collapsed legacy review group is now labeled `Other review items`, shows counts for NeedsReview Context drafts / Proposed Decisions / Proposed Constraints, expands automatically when those items exist, and renders local source-correct timestamps. Decision/Constraint timestamps are added to their DTOs from their authoritative CreatedAt; Context uses UpdatedAt. Exact-head Linux/Windows/macOS CI passed. This is an interim visibility improvement, not a unified chronological queue: item types still use separate handlers, filters and permissions; Bulk Accept remains proposal-only.
- **Dashboard Pulse Context source (open PR #372):** the prior handler used `IgnoreQueryFilters` and could promote a NeedsReview Project draft or Repo/Path/Task-scoped guidance into the project-wide dashboard brief. The branch now reads only exact Project-scope + Reviewed goals/definition-of-done sections and tests that draft/scoped rows do not become fallback content. Exact-head Linux/Windows/macOS CI passed. This does not change Context review or compilation/export semantics.
- **Project model proxy consent (open PR #365):** proxy status/reload/unload previously fell back to the newest online device owned by any ProjectMember when no online ProjectRuntime existed, which crossed the device owner's explicit consent boundary and could expose loaded-model/host telemetry or send commands to an unattached private workstation. The PR removes that fallback and requires an online ProjectRuntime for the exact project; reload/unload are ProjectRuntime-scoped commands serialized with detach/revocation. Exact-head Linux/Windows/macOS CI passed. User-owned Provider Connections remain distinct from project runtime binding.
- **Immutable delivery restart guard (open PR #373):** Task Detail already hid RestartPipeline for Done/Closed tasks, but the Application handler accepted a direct authorized call and could reset a completed task while its immutable RemoteLandingProof remained attached. The handler now returns Conflict for Done or Closed and regression coverage checks state/CompletedAt/proof preservation. Exact-head Linux/Windows/macOS CI passed. This is a task-level immutability guard, not a project Delivery overview.
- **Cancellation semantics (open PR #369/#374):** Task Detail now says cancellation was recorded and an already-running local process may continue; this is intentionally precise, not a termination confirmation. PR #374 also passes the local daemon cancellation token into EvalCheck/ReviewCheck process execution and kills/waits the process tree when that token is cancelled; exact-head Linux/Windows/macOS CI passed. The server still has no generic exact-generation StopRequested → daemon abort/wait → StopAcknowledged protocol, and review-check server cancellation is not yet wired to that token. PR #370 revokes exact Pipeline Harness credentials on cancellation, but credential revocation is not process termination.
- **Attachment access race (open PR #381):** in addition to per-operation Task/Read/Update checks, the branch now takes the same Project row lock as membership removal/role-change before its final in-transaction upload authorization check. A new PostgreSQL concurrency test starts an upload while membership revocation holds that row lock; the upload must wait for the revocation commit, fail the recheck and persist no metadata/payload. This closes a race present in the earlier #381 head; exact-head CI is pending as of this journal update.


## 2026-12-07 — Task-to-release Delivery visibility audit (detail verification)

### Evidence inventory

| Source | What is persisted or observed | Visibility / limitation |
|---|---|---|
| Task branch | Deterministic task branch and pinned workstation/worktree context | Task Detail shows pipeline/preflight; local branch itself is not a PR snapshot. |
| Beacon ReviewRun | Exact checked source SHA, tree SHA, approved check-command hash, base branch and device | Durable server-side landing gate. PR #388 adds `ReviewRunProofDto` to `PipelineStateDto` and Task Detail (latest run only): reviewer type, status, Started/Completed timestamps, check/landing-proof booleans, checked source/tree SHA and base branch. Query is exact `ProjectId + TaskId` and uses ordinary tenant filters. It deliberately omits Findings, artifact/transcript refs, reviewer actor, device id and command hash. It does not store GitHub PR state/review decision or external CI check names/results. Exact-head Linux/Windows/macOS CI passed. |
| GitHub PR/reviews/checks | `forge_read` reads the pinned task branch through the authorized workstation `gh` CLI; it re-reads the PR to ensure one consistent head/base/review snapshot and returns `collectedAtUtc`, local/PR head SHA, pinned/remote base SHA, mergeability, review decision, required checks and bounded workflow/review data | When emitted during an agent session, the raw tool result is stored in the durable but bounded (256 KiB) `PipelineSession.ActivityJson` part and is visible in Task Detail's Activity panel. This is per-session raw evidence, not a dedicated typed PR snapshot/history or project read model; it can be absent if `forge_read` was not run and is not independently refreshed/retained under a Delivery freshness policy. |
| GitLand | `LandingAttempt` stores Preview/Execute/Revert status, reviewed source/base, target head, candidate tree, policy snapshot/revision, merge/revert SHAs and post-merge-check outcome/hash | Durable internal landing route, shown in Task Pipeline. Not the GitHub PR lifecycle. |
| External GitHub merge | `RemoteLandingProof` stores repository, PR number/URL, source branch/SHA, target branch, merge SHA, fetched remote base SHA, merge time and workstation verification time | Immutable per-task proof with unique project/task constraint. PR #358 introduced the typed DTO/link; PR #388 carries that change plus typed ReviewRun proof and is the superset to integrate. Remote proof is returned only when it matches the exact LandingAttempt ReviewRun/source SHA, or the narrowly validated AutoSync closed-task/latest-approved-review path. It is not the pre-merge checks/reviews snapshot and does not provide project aggregation. |
| Release Candidate | `ReleaseCandidateSnapshot` stores immutable milestone/task content, task IDs/status/revisions, checklist state, version-impact declarations/warnings, policy/release revisions, base/prepared/candidate SHAs, candidate tree SHA, tag/version and manifest hash | Does not capture `ReviewRun`/`LandingAttempt`/`RemoteLandingProof` IDs, PR numbers or per-task merge SHAs. The snapshot is read internally by publication/hotfix handlers, but there is no customer read query/DTO; `ReleaseDto` exposes CandidateId/status/preparation result but not CandidateSha/TreeSha/manifest/snapshot warnings, and Roadmap does not render these fields. A Candidate is not proof that every task's reviewed change is included. |
| Publication/deployment | Release row stores publication state, pushed tag, deployment workflow run/url, deployed version/SHA and time | Shown in Roadmap; no joined task-level delivery provenance. |

### Association and flow semantics
- Task-to-Release is represented indirectly as `TaskItem.MilestoneId → Milestone.ReleaseId`. A milestone can contain multiple tasks; a task has at most one optional milestone. A hotfix task uses a separate `HotfixSourceReleaseId`. Tasks with neither link remain Unassigned and must not be silently grouped into the nearest release.
- `ReviewRun` is the shared review proof, then the write-side delivery route branches: **local GitLand** uses `LandingAttempt`; **external GitHub PR** uses a live `forge_read` snapshot before merge and creates `RemoteLandingProof` only after the pinned workstation verifies the merged commit in the fetched target branch. These are distinct landing paths, not mandatory sequential stages. PR #388 adds `LatestReviewRun` (`ReviewRunProofDto`) to `PipelineStateDto`, selected by exact `ProjectId + TaskId` and latest `StartedAt/Id`. The DTO exposes reviewer type/status/timestamps, check/landing booleans and checked source/tree/base, but intentionally omits findings, artifact/transcript refs, actor id, device id and command hash. The query returns the latest run even when Started/Failed; consumers must inspect Status and proof booleans rather than treating presence as success. Task Detail still exposes only the latest local LandingAttempt, not the full history. PR #388 also carries PR #358's external `RemoteLandingProofDto`, linked to the exact attempt/review/source SHA (or the constrained AutoSync proof path). `forge_read` pre-merge PR/check evidence is not wholly ephemeral: its `collectedAtUtc` snapshot can be preserved inside `PipelineSession.ActivityJson` as a tool result and shown in Activity, but this is bounded session activity rather than a normalized, queryable PR snapshot or independent history.
- ReleasePrepare snapshots every task currently attached to the Release's milestones and the milestone/task content at preparation time. Its JSON has `schemaVersion: 1`, `capturedAtUtc`, task IDs, status, state/content revisions, checklists and version-impact declarations. Missing or non-Confirmed Version Impact becomes a warning in the snapshot; `PrepareReleaseHandler` does not turn those warnings or non-Done task status into a hard block. The current policy therefore permits a Candidate with incomplete task statuses or unconfirmed version-impact declarations, relying on the recorded snapshot/warnings rather than an enforced readiness gate. Whether these should block preparation or require explicit Owner/Admin acknowledgement is unresolved. The snapshot does not bind the exact `ReviewRun`, `LandingAttempt` or `RemoteLandingProof` used for any task. Candidate SHA and prepared SHA prove the release branch state, but they do not themselves identify which task PR or GitLand attempt contributed a given change; evidence linkage also needs branch/SHA continuity validation, not ID references alone.

### Confirmed conclusion
- There is no single human-facing, read-only view joining Task → ReviewRun → (GitLand attempt **or** external PR/merge proof) → milestone/Release Candidate → publication tag/deployed SHA.
- The biggest missing bridge is not a write-side executor. It is (a) a typed, independently queryable PR/review/check read model with freshness and stable history (raw `forge_read` results may exist in bounded `PipelineSession.ActivityJson`, but are session activity rather than a Delivery data contract); (b) a customer-visible Candidate detail/warning read model; and (c) an immutable mapping from the task evidence set at ReleasePrepare time to the Candidate snapshot.
- PR #388 is the current superset for per-task typed proof: it includes PR #358's external post-merge proof and adds the typed latest ReviewRun proof. Both exact-head CI matrices passed; merge #388 as the single implementation and close #358 as superseded rather than applying the overlapping changes twice. Even after #388 merges, it does not persist live pre-merge PR/review/check snapshots, expose every historical LandingAttempt/ReviewRun, bind delivery evidence into ReleaseCandidateSnapshot, or create a project-level Delivery rollup.

### Recommended read-only Delivery v1
- Provide one project-scoped aggregate row per task, with explicit Milestone/Release association or Unassigned. Link directly to Task Detail, canonical GitHub PR and Roadmap Release. Keep Task Detail as the per-task work/GitLand surface and Roadmap as the Release/Publish surface.
- For each task, show ReviewRun source SHA/base/time; the latest local LandingAttempt (and historical attempts on drill-down); external RemoteLandingProof when present; and a bounded PR/review/required-check snapshot only when observed on the pinned workstation. Label source and route clearly so GitLand success is not mistaken for GitHub PR merge, and a PR review approval is not mistaken for merged code.
- Promote the existing `forge_read` evidence into a typed, bounded session/project read model that carries exact repository/PR/head SHA/base/review/checks and `ObservedAtUtc` (`collectedAtUtc`). The raw result can already be present in `PipelineSession.ActivityJson`, but do not treat that bounded Activity snapshot as durable Delivery history. Obtain/refresh it only through the task's pinned workstation and daemon-authorized `forge_read`; never accept repository/PR URLs from browser/model input or use a server-held GitHub user token. If unavailable, show Unknown/Unavailable; if stale or its head no longer matches review/landing evidence, show Stale/Blocked rather than green.
- Before changing ReleaseCandidateSnapshot, decide and version an explicit per-task delivery evidence manifest: task id/status/revisions, delivery route, ReviewRun id/status/source/tree SHA/base, LandingAttempt id/status/merge or revert SHA and/or RemoteLandingProof id/PR/merge SHA, exact target branch, evidence captured-at and whether the commit is verified as included in CandidateSha. Capture it atomically with the task/milestone snapshot under the existing project/release mutation lock. Preserve Unassigned tasks and tasks intentionally included without a landing proof; represent absence honestly rather than fabricating a landed state. Add a safe Candidate detail DTO/query for CandidateSha, CandidateTreeSha, tag/version, manifest hash, snapshot task counts and warnings; never expose LocalRoot or workstation secrets.
- Enforce exact Project Read/Pipeline Read per task and the existing Release Management gate for release data. Do not use `IgnoreQueryFilters` as a shortcut. Overview is read-only: no PR edit/comment/dispatch, merge, Preview/Execute/Revert, publication or tag controls.
- No separate index, analytics stream or RAG is required initially. A freshness-aware remote status cache is needed only if a read-only daemon refresh is agreed.

### Open design details
- Choose a dedicated Delivery route versus a read-only section under existing project navigation; do not duplicate Task Detail or Roadmap.
- Define refresh trigger/cadence, freshness threshold, failure display and behavior when the pinned workstation is offline or PR checks cannot be read.
- Decide whether the Candidate evidence manifest is added to `SnapshotJson` with schema versioning or as a normalized child table. In either case it must be immutable and match the exact task set/revisions captured by ReleasePrepare.
- Decide whether missing/unconfirmed Version Impact and non-Done task statuses remain warnings, require explicit release-owner acknowledgement, or block Prepare. Make the resulting warning/ack state visible in Roadmap before Publish.


## 2026-12-06 — Personal workspace, B2C and billing implementation audit (SaaS code unchanged)

### Confirmed current state
- `Org` is the only persisted workspace/tenant container. It has no Personal/Team discriminator and no explicit User-owned payer/payment-method relation. The accepted Personal/Team model is product direction, not implemented schema.
- In deployed InviteOnly Alpha, `CreateOrgHandler` blocks customer self-service organization creation and provisioning remains operator-managed. An admitted solo user cannot currently create a Personal workspace through self-service.
- Customer `/billing` is a read-only manual-invoice view. Payment is handled outside ProjectBeacon; a Paid state is an operator-entered receipt reference, not collected or verified funds.
- BillingPlan is provider-neutral; price/currency may remain unset. `IEntitlementService`, Postgres entitlements and Alpha→Production ManualInvoice conversion exist, but no concrete `IBillingProvider` adapter/resolver registration or payment-method store implementation was found. Checkout, hosted portal, payment-method setup/list/default/detach, verified provider webhooks, charge collection, refunds and automated reconciliation are not shipped.
- Current member capacity counts OrgMembers plus pending OrgInvites, not distinct users across OrgMember/ProjectMember and Org/Project invitations. Project invite creation does not reserve a seat; acceptance rechecks capacity but creates OrgMember.Member and may consume a matching OrgInvite; direct AddProjectMember creates ProjectMember without the existing OrgMemberCapacity check.

### Product boundary
- Keep Personal/Team workspaces, B2C self-service, payment provider integration, checkout and subscription collection as a separate SaaS/commercial workstream. Do not mix them into the current non-SaaS Git/harness and functional audit implementation.
- Before implementation, define Personal vs Team workspace creation/ownership, account admission vs InviteOnly, workspace subscription vs User payer/payment method, unique seat reservation/conversion across both membership types and cross-invite behavior. Choose provider, prices, currencies and licensing units in a separate product decision.
- Project soft-delete/30-day restore/purge is covered by the adjacent lifecycle contract and `docs/project-soft-delete-implementation-map-2026-12-06.md`; it is not part of this commercial audit.


## 2026-12-06 — Collaboration and ChatDock documentation status reconciliation

- Rechecked workstation ownership/revocation against merged PRs #321 and #330: first-run selection auto-selects only when exactly one eligible online native workstation exists; multiple eligible devices require explicit DeviceId and existing task pins are not silently rerouted. Historical ambiguous multi-workstation tasks remain blocked. Explicit post-pin worktree migration remains open.
- `RemoveProjectMemberHandler` now revokes the user's ProjectRuntime binding and cancels pending commands when no direct ProjectMember, inherited Org Owner/Admin or System Admin access remains. The exact device owner can detach their own binding without general Project/Runtime Read; no local files/worktrees are touched.
- ChatDock and `/chat` use the same persisted ChatSession and ChatPane, but maintain separate host state/controllers. OpenFullChat passes the exact sessionId, not a copied conversation. It does not forward TaskId/context, so Task context is lost for prompts sent after continuation in `/chat`. Dock's closed loop stops fetching session/parts but continues waiting-task polling; because MainLayout still hosts it on `/chat` in hidden mode, the waiting-task query continues unnecessarily. Preserve the Dock context disclosure and waiting attention, add parity tests, and pause hidden background polling before reducing the Dock.
- This is documentation/status reconciliation only; PR #321/#330 behavior is already merged. Project-only invitation acceptance and post-pin worktree migration remain separate gaps.


## 2026-12-08 — Pipeline and Chat execution ownership

### Pipeline model/runtime owner guard (PR #389)
- `LocalModelBackend` is user-owned; project `RoleBinding` can select a backend owned by any direct ProjectMember. A ProjectRuntime is attached to one device owner. The daemon fetches provider connections for the device owner and uses the model id selected from the bound backend; without a matching owner check, a run could execute against a different member's provider account or missing local model assets.
- PR #389 adds the fail-closed invariant `LocalModelBackend.UserId == ProjectRuntime device.UserId` before the first Planner pin and again for every later Planner/Actor/Review session launch. Mismatch does not enqueue `RunPipelineSession`; Actor mismatch marks the subtask/session failed, writes a safe report and cancels pending subtask commands. No provider key is copied or exposed.
- The first exact-head CI found a duplicate-spawn path on repeated Start because SpawnAsync ran before the domain transition check. It also exposed positive fixtures that used another member's device for a backend that now correctly requires the same owner. The branch moved the transition precheck before SpawnAsync and corrected the fixtures to use multiple devices of the same owner where the test is about device identity rather than ownership. Exact-head Linux/Windows/macOS CI is still running at this journal update; PR remains open/unmerged.
- Follow-up: expose a safe preflight/readiness reason for owner mismatch before the Start button is pressed. Keep the invariant even if the UI adds that reason.

### Interactive Chat runtime owner selection (PR #393)
- `AgentProviderConnection` is user-owned. `DeviceProviderConnectionsHandler` returns the authenticated device owner's connections; `EnqueueCommandHandler` refuses a device command if `device.UserId != request.UserId`; `SendChatPromptHandler` repeats the same owner check before queuing a prompt.
- `CreateChatSessionHandler` previously chose the oldest ProjectRuntime across all project members. If another member's runtime was older, a user with their own online runtime attached later received a misleading `Device not found` result at enqueue time. It did not grant access to the other member's provider key, but prevented the caller from opening Chat on their own runtime.
- PR #393 now enumerates only non-revoked runtimes owned by the requesting user and selects the oldest online one. It never falls back to another member's device. When only other members' runtimes are attached, the UI explains that Chat uses the workstation owner's private provider connection and links to Project Settings → Project Folder. Tests cover caller-owned runtime selection despite an older foreign runtime and the no-owned-runtime refusal. Exact-head CI is running; PR remains open/unmerged.
- Pipeline shared-runtime execution and interactive Chat ownership are intentionally different: Pipeline may run on another member's attached device only when every bound user-owned model backend belongs to that device owner; Chat uses the caller's own device/provider connection.


## 2026-12-08 — Chat session visibility and mutation scope

### Confirmed current behavior
- `ChatSession` contains ProjectId and DeviceId but no CreatorUserId/OwnerUserId. The DeviceId points to a user-owned workstation, so the device owner can be derived while that device row is retained.
- `ListChatSessionsHandler`, `GetChatSessionHandler`, `ListChatPartsHandler`, `RenameChatSessionHandler` and `ArchiveChatSessionHandler` all query under the current project tenant filter but do not check the request UserId against a session owner. Their request records carry UserId, but it is unused for these operations.
- `SendChatPromptHandler` explicitly loads the session device and requires `device.UserId == request.UserId` before sending. Abort also relies on the command enqueue owner check when it must contact a device.
- Consequently, any member with access to the project can list/read every non-archived project chat transcript and rename/archive it, while only the owner of the attached device can send prompts. This is project-wide read/mutation combined with device-owner-only execution, not a consistent private-chat or shared-chat contract.

### Product decision required
- Decide whether Chat sessions are **private to the device owner** or **shared project conversations**.
- If private: persist creator/owner identity (historical rows can be backfilled from the retained Device.UserId), then apply that owner check consistently to list/get/parts/rename/archive/send. Cross-member requests should return the same not-found contract. Device revocation should not silently transfer session ownership.
- If shared: define whether members may see transcripts, who can rename/archive, and how a member may send without using another user's private provider credentials. Keep command execution device-owner-bound unless an explicit audited sharing/consent model is designed.
- Do not infer the product choice from the current ProjectId query filter. Add regression tests for two members accessing one another's Chat sessions after the policy is approved. No runtime change is included in this audit PR.
