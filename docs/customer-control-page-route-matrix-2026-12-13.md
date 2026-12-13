
# Customer and Control Plane page-route inventory

> Current-source inventory checked against main on 13 December 2026. This is the Blazor page-route inventory, not a replacement for the generated /v1 API route inventory or the Application authorization matrix.

## Scope and counting

- The Router contains **39 Razor files with @page declarations and 40 route templates**. Admin/Organizations.razor declares both list and organization-detail routes.
- 9 route templates are anonymous entry points, 22 are authenticated customer pages, and 9 are authenticated Control Plane page routes.
- Every authenticated customer page has [Authorize]. This establishes an authenticated session only. It does not grant Project/Organization membership, resource read access, or mutation rights.
- Control Plane pages also have [Authorize], but the operator permission boundary is the page's IAdminGate.RequireAsync call and the exact permission passed to it. Individual actions can require additional permissions and recent TOTP elevation.
- HTTP route metadata in ProjectBeacon-authorization-matrix.md is a distinct inventory: the generated route-policy test covers every mapped /v1 method/path. This document maps Razor UI routes.

## Host and shell boundaries

1. ControlHostMiddleware is the primary HTTP host boundary. It separates the customer site from the operator host; in combined mode, /admin, /control, /v1/admin, and the bootstrap/recovery routes are hidden with 404 on the customer host.
2. On the Control Plane host, only the explicit allowlist in ControlHostMiddleware.IsAllowedOnControlHost is served. A root request redirects to /admin/audit. Unknown future /admin, /control, or /v1 routes are not implicitly allowed.
3. ControlPlaneHostGuard repeats the host/path restriction inside an existing Blazor circuit; it is a client-navigation guard, not a substitute for middleware.
4. Customer private pages use MainLayout; operator pages use ControlLayout; public authentication pages use AuthLayout; the public landing page uses LandingLayout.
5. Routes.razor applies AuthorizeRouteView. A signed-out caller is redirected to customer login on the customer host or Control login on the control host. An authenticated caller who fails a page-level [Authorize] is not thereby promoted to an operator or project manager.

## Anonymous entry points — 9 templates

| Route | Component | Layout | Boundary beyond AllowAnonymous |
|---|---|---|---|
| / | Landing.razor | LandingLayout | Customer landing page. On the Control Plane host the middleware redirects / to /admin/audit. |
| /login | Auth/Login.razor | AuthLayout | Customer cookie-login entry point. |
| /register | Auth/Register.razor | AuthLayout | Registration remains governed by invite-only/admission policy; anonymous page access is not permission to create an account. |
| /invite | Auth/Invite.razor | AuthLayout | Anonymous invite preview; acceptance/registration revalidates the invitation and its saved role. |
| /forgot | Auth/Forgot.razor | AuthLayout | Password-reset request flow; the auth endpoint applies its own rate limit and token rules. |
| /reset | Auth/Reset.razor | AuthLayout | Requires a valid reset token at the mutation endpoint. |
| /control/login | Auth/ControlLogin.razor | AuthLayout | Control-host allowlist only; issues the isolated Control Plane cookie, not a customer role. |
| /control/bootstrap | Auth/Bootstrap.razor | AuthLayout | Control-host allowlist only; requires BOOTSTRAP_ADMIN_TOKEN, one-time serialized bootstrap, fixed-time secret comparison and rate limiting. |
| /control/recover | Auth/Recover.razor | AuthLayout | Control-host allowlist only; requires the independent ADMIN_RECOVERY_TOKEN; it never falls back to the bootstrap secret and is rate limited. |

Anonymous page metadata does not make the three Control authentication routes public on the customer host. Middleware hides them there.

## Authenticated customer pages — 22 templates

All rows below use [Authorize] and MainLayout. Each page's data and actions remain subject to the feature-specific Application handlers; the route attribute is not a blanket Project Member permission.

| Route | Component | Primary scope and current authorization boundary |
|---|---|---|
| /agents | AgentsRedirect.razor | Authenticated compatibility redirect to /settings/agents; it does not own model configuration or authorization. |
| /billing | Billing.razor | Read-only customer invoices. InvoiceBillingCustomerService.CanViewAsync permits an active Organization Owner/Admin; a normal Organization Member or Project Member does not gain billing access through [Authorize]. |
| /billing/invoices/{InvoiceId:guid} | BillingInvoicePrint.razor | Same customer invoice visibility boundary; invoice id is resolved under the authorized organization context. |
| /reports | Reports.razor | Project reporting surface. Report queries apply their own project scope and resource authorization; page authentication alone is not report access. |
| /search | Search.razor | Project-scoped deterministic search. ProjectSearchHandler uses bounded EF queries and AuthorizationService; result links navigate to the original resource route, whose handler rechecks access. |
| /board | Board.razor | Active-project task list. ListProjectTasksHandler requires Task/Read; task mutation commands have their own Task/Update, Task/Delete, checklist and pipeline policies. |
| /backlog | Backlog.razor | Same project/task read boundary as Board; edit, delete, checklist and workflow controls are separately gated by their Application permission. |
| /task/{taskId:guid} | TaskDetail.razor | Exact project-scoped task. Read uses Task/Read; updates, deletion, steps, proposals, review, attachments and pipeline operations each retain their own handler checks. |
| /dashboard | Dashboard.razor | Authenticated workspace overview; task and workstation summary data remain scoped to the user's active project/runtime visibility. |
| /projects/new | Projects/New.razor | Project creation is Human-only and the Application handler requires Organization Owner/Admin or System Administrator plus the applicable entitlement/capacity checks. |
| /project/settings | Projects/ProjectManage.razor | Project settings. Git/version/proposal policies and project administration actions require Project Administer; folder/runtime binding and self-owned workstation attachment are distinct owner-aware flows. ?tab=delivery is a deep link into the grouped Delivery settings tab. |
| /organization | Organizations/Organization.razor | Current organization scope. Org read/manage and member/invitation/entitlement actions are checked separately; Org membership alone does not grant access to every project. |
| /settings | Settings/Settings.razor | Account-owned profile, security, preferences and AI defaults. It is not an organization or project administration surface. |
| /settings/agents | Agents/Agents.razor | Model/backend registry and project role bindings. User-owned backend/template configuration and Project Administer role-binding/reload operations are separate permission boundaries; unresolved ownership policy remains an explicit product decision. |
| /settings/workstations | Settings/Workstations.razor | User-owned workstation/device settings plus project-runtime attachments. Membership is not consent to use another member's device; runtime and device-owner checks remain authoritative. |
| /settings/connections | Settings/AgentProviderConnections.razor | User-owned provider connections/credentials. Project runtime sharing does not grant access to another user's provider secrets. |
| /chat | Chat/Chat.razor | Human Chat sessions are scoped to the owner of the workstation backing the session. Project membership or runtime sharing does not grant transcript access. |
| /context | Context/Context.razor | Project Knowledge Context and Constraints. Reads, ordinary Context editing/drafts and governance mutations retain their separate resource/action checks. |
| /decisions | Decisions/Decisions.razor | Project Decision lifecycle/history. Decision/Constraint governance actions remain Owner/Admin-only; member proposal creation is not approval authority. |
| /inbox | Proposals/Inbox.razor | Project review aggregation. The page summary requires project membership; each Proposal/Context draft review checks expected revision and the resource-specific governance policy. |
| /delivery | Delivery/Delivery.razor | Read-only delivery overview; GetDeliveryOverviewHandler requires Task/Read, scopes evidence to the exact ProjectId and exposes no second executor. |
| /roadmap | Roadmap/Roadmap.razor | Project roadmap and release planning. Read views, milestone/task links, Candidate management and release actions are distinct; release/Git policy writes require Project Administer. |

### Customer navigation visibility

- The desktop drawer, mobile More menu and Command Palette share the same top-level customer areas. The bottom bar pins Overview, Tasks, Inbox and Chat.
- Organization navigation is shown only when the current actor passes the organization read check; Billing is shown only when InvoiceBillingCustomerService.CanViewAsync passes; Pipeline is conditional on a live pipeline.
- The other project links are common entry points, not evidence that every user can read or mutate every resource. Underlying handlers apply exact project membership, role, owner, task/session and action checks.
- Existing direct links remain supported; the client route guard and server handlers still enforce host and resource boundaries.

## Authenticated Control Plane pages — 9 templates in 8 files

All operator pages use [Authorize] and ControlLayout. [Authorize] admits an authenticated cookie but does not confer operator permissions. Each page calls IAdminGate.RequireAsync; DatabaseAdminGate resolves the persisted operator role, disabled status and TOTP state from the database on every call. API tokens, device actors and workers are rejected.

| Route | Component | Page/read permission | Additional action permissions and elevation |
|---|---|---|---|
| /admin/organizations | Admin/Organizations.razor | OrganizationsRead | User list: UsersRead; organization/member/invitation changes: OrganizationsManage plus UsersManage and elevation; close: SystemMaintenance; entitlements read/manage: EntitlementsRead / EntitlementsManage; Alpha-to-Production conversion also requires BillingRead. |
| /admin/organizations/{OrganizationId:guid} | Admin/Organizations.razor | Same exact organization read gate, additionally scoped to the route organization id. | Same operation-specific checks as the list/detail page; writes re-read the gate and require elevation where sensitive. |
| /admin/operators | Admin/Operators.razor | OperatorRolesManage | Role assignment/removal requires a fresh TOTP elevation; self-role change and last active System Administrator demotion are rejected. |
| /admin/operations | Admin/Operations.razor | OperationsRead | Container log view independently requires ContainerLogsRead. |
| /admin/billing/plans | Admin/BillingPlans.razor | BillingRead | Plan changes require BillingManage and fresh TOTP elevation. |
| /admin/billing/invoices | Admin/BillingInvoices.razor | BillingRead | Invoice issue/settle/void and other state mutations require BillingManage plus elevation. |
| /admin/audit | Admin/Audit.razor | AuditRead | CSV export independently requires AuditExport; every read/export rechecks the persisted role, not a cached page actor. |
| /control/security | Admin/Security.razor | OrganizationsRead (shared baseline held by all current operator roles) | TOTP enrollment and recovery-code operations are self-account security workflows; sensitive recovery-code rotation is rechecked with elevation. |
| /admin/email | Admin/Email.razor | EmailSettingsRead | SMTP settings changes, connection tests and test email actions require EmailSettingsManage and current TOTP elevation. |

### Persisted operator role permission sets

| Role | Current relevant permissions |
|---|---|
| Support | OrganizationsRead/Manage, UsersRead/Manage, EntitlementsRead, OperationsRead, ContainerLogsRead, AuditRead |
| Billing | OrganizationsRead, EntitlementsRead/Manage, BillingRead/Manage, AuditRead |
| Auditor | OrganizationsRead, UsersRead, EntitlementsRead, BillingRead, OperationsRead, AuditRead/Export |
| SystemAdministrator | Current full System Administrator permission set, including OperatorRolesManage, SystemMaintenance and EmailSettingsRead/Manage |

The current source maps roles centrally in OperatorRolePermissionSets; the Control Plane page checks and the role permission set are separate from customer AuthorizationService, Project roles and ApiTokenCapability.

## Findings and remaining work

1. **No page-level permission is inferred from [Authorize].** Customer pages authenticate the user; resource and action access stays in Application handlers and the authorization matrix. Control pages require the additional persisted IAdminGate permission described above.
2. **Control shell navigation:** PR #530 is merged with green cross-platform CI. ControlLayout now displays only destinations allowed by the same persisted AdminActor permission snapshot used by page-level `IAdminGate` checks; PR #536 records this as complete. Direct URL authorization and per-role page behavior remain separate checks and are covered only where a route-specific BUnit test exists; the full browser route matrix remains open.
3. **API parity is separate.** The /v1 route table is generated from EndpointDataSource; the matrix's §6.4 makes clear that route metadata is only one enforcement layer and does not replace handler scope checks.
4. **Still open for the broader audit:** direct calls to Application handlers outside the known UI/API entry points; full role-by-role browser checks for customer pages; keyboard/focus/overflow and every locale; screenshots baseline for desktop/tablet/mobile. This document closes only the first-pass Razor route inventory.
