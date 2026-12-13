# Customer and Control Plane route authorization inventory — 13 Dec 2026

## Scope and source-of-truth boundaries

This document inventories the 39 Blazor route components declaring `@page` in the current Web host. It records the route, shell, authentication metadata and the Application/host boundary that governs the page. It is not a second API authorization matrix:

- Exact `/v1` method/path/actor/capability classification remains generated from `EndpointAuthorizationInventory.Create(EndpointDataSource)` and maintained in [ProjectBeacon-endpoint-classification.md](ProjectBeacon-endpoint-classification.md).
- Current Application resource/action permissions, inherited organization roles, API-token capabilities and tenant scope remain in [ProjectBeacon-authorization-matrix.md](ProjectBeacon-authorization-matrix.md).
- Control Plane host, cookie, route allowlist and deployment-mode behavior remain in [control-plane-access.md](control-plane-access.md).
- A page-level `[Authorize]` is only the authenticated-session boundary. It does not grant every action displayed by that page. Writes and sensitive reads must continue through the corresponding Application handler/service and exact project/organization scope.

The route scan returned 39 page components: 30 use `[Authorize]`; the remaining nine are pre-authentication entry points using `[AllowAnonymous]`. No route is left without explicit page authentication metadata.

## 1. Public and pre-authentication entry points

These routes intentionally do not require an already-authenticated customer or operator session. They are not all public on every hostname.

| Route | Component | Host / flow | Additional boundary |
|---|---|---|---|
| `/` | `Landing.razor` | Customer landing page | Anonymous marketing page; authenticated users may continue into the customer app. |
| `/login` | `Auth/Login.razor` | Customer host | Issues the customer session only; does not issue the operator cookie. |
| `/register` | `Auth/Register.razor` | Customer host | Account admission remains governed by deployment registration/InviteOnly policy; this route does not mean unrestricted public registration is enabled. |
| `/invite` | `Auth/Invite.razor` | Customer host | Invitation token is validated by the invitation flow; redemption rechecks inviter authority and the persisted invite state. |
| `/forgot` | `Auth/Forgot.razor` | Customer host | Password-reset initiation uses the dedicated rate-limited auth flow; it does not disclose account existence. |
| `/reset` | `Auth/Reset.razor` | Customer host | Requires a valid password-reset token; the token is single-use/expiry-bound by the auth handler. |
| `/control/login` | `Auth/ControlLogin.razor` | Control hostname only | Issues the separate host-only `BeaconControlAuth` cookie; customer cookie/JWT is not an alternate operator credential. |
| `/control/bootstrap` | `Auth/Bootstrap.razor` | Control hostname only | Requires the independent `BOOTSTRAP_ADMIN_TOKEN`; one-time bootstrap and rate-limit/audit checks run server-side. |
| `/control/recover` | `Auth/Recover.razor` | Control hostname only | Requires the independent `ADMIN_RECOVERY_TOKEN`; does not accept the bootstrap token as a fallback. |

The three `/control/*` pre-authentication pages are marked `[AllowAnonymous]` because the operator session does not exist yet. Their exposure is constrained before routing by `ControlHostMiddleware`; the underlying handlers still validate the required control secret or authentication flow. The standalone API separately returns 404 for operator login/bootstrap/recovery endpoints.

## 2. Authenticated customer routes

All routes in this section use `[Authorize]` and the customer host/shell. Each resolves the authenticated human through `ActorContextFactory` and/or calls an Application handler that uses the server-bound tenant/project scope. The role shown is the minimum relevant data/action boundary, not a blanket role for every control on the page.

| Route | Component | Effective scope and action boundary |
|---|---|---|
| `/agents` | `Agents/AgentsRedirect.razor` | Authenticated compatibility route; redirects to the current Agents settings route. It does not expose a second runtime API. |
| `/dashboard` | `Dashboard/Dashboard.razor` | Current-project summary. Project data is read through scoped handlers; workstation/model data remains user/device-owned. |
| `/board` | `Board/Board.razor` | Exact active-project task read. Task mutation controls use the task operation policy, not the page's authentication attribute. |
| `/backlog` | `Backlog/Backlog.razor` | Exact active-project task read. Delete is gated by `Task/Delete`; edit/status operations retain their separate Application checks. |
| `/task/{taskId:guid}` | `Tasks/TaskDetail.razor` | Task lookup is scoped to the current project and requires `Task/Read`. Delete, TaskStep update/delete, pipeline control, review verdict, landing and restore each retain their own handler authorization. |
| `/chat` | `Chat/Chat.razor` | Human chat sessions/transcripts are private to the workstation owner. Project membership or runtime sharing does not confer access to another user's chat history. |
| `/context` | `Context/Context.razor` | Exact project Context read; writes, proposal submission, compile/export, restore and delete use distinct Context/Project permissions. |
| `/decisions` | `Decisions/Decisions.razor` | Exact project Decision read/proposal access; governance actions and restore remain Owner/Admin-gated. |
| `/inbox` | `Proposals/Inbox.razor` | Reads the active project's review queue. Acceptance/rejection rechecks the proposal's own domain authorization and base revision; legacy Context/Decision/Constraint items preserve their original lifecycle and permissions. |
| `/search` | `Search/Search.razor` | Deterministic search requires a human and exact project `Project/Read`; limits, result scope and authorization are enforced in the handler. No RAG/filesystem/cross-tenant search is implied. |
| `/reports` | `Reports/Reports.razor` | Project-scoped report reads and report creation use their Application policies; this is not an operator analytics route. |
| `/roadmap` | `Roadmap/Roadmap.razor` | Project-scoped milestone/release read. Release and milestone writes are separately gated by project administration and feature/entitlement rules. |
| `/delivery` | `Delivery/Delivery.razor` | Read-only overview requires `Task/Read` for the exact project. It exposes no merge/execute/retry/publish executor. |
| `/projects/new` | `Projects/New.razor` | Authenticated Human only. Existing-organization creation requires persisted Owner/Admin authority for the selected active organization; submitted OrgId is revalidated by the handler. |
| `/project/settings` | `Projects/ProjectManage.razor` | Keeps the existing project settings route. Read surfaces and mutations are operation-specific; project Git/version/proposal policy changes require `Project/Administer`. Organization Owner/Admin inherited project scope is honored. The `?tab=delivery` deep link selects the Git/Version settings tab. |
| `/organization` | `Organizations/Organization.razor` | Requires membership in the exact organization. An Org Member without project membership gets only the supported profile/self-leave path; roster, invitations and management remain Owner/Admin-only. |
| `/billing` | `Billing/Billing.razor` | Active-organization Owner/Admin only. `BillingInvoiceCustomerService` derives OrgId from the server tenant and rechecks persisted OrgMember role and lifecycle status. |
| `/billing/invoices/{InvoiceId:guid}` | `Billing/BillingInvoicePrint.razor` | Invoice detail/print reuses the same active-organization Owner/Admin boundary and checks that the invoice belongs to that organization. |
| `/settings` | `Settings/Settings.razor` | Account-owned profile, password/TOTP, preferences and default chat model. Settings are not implicitly project-wide. |
| `/settings/agents` | `Agents/Agents.razor` | User-owned model/runtime settings and separately scoped project role bindings. Management controls use `AuthorizationService`; proxy reload/unload has stricter Owner/Admin checks. |
| `/settings/workstations` | `Settings/Workstations.razor` | Workstations and credentials remain user/device-owned. Attaching a runtime is an explicit device-owner consent; project use remains behind project membership, pinned task/session scope and command allowlists. |
| `/settings/connections` | `Settings/AgentProviderConnections.razor` | Provider credentials belong to the authenticated user; a project role binding does not transfer ownership or reveal another user's secret. |

The customer role matrix is intentionally not reduced to “Member can read, Owner can write”. Project Owner/Admin inherits administration within projects in their organization; ordinary Org Member does not automatically gain access to all projects. Project Member has an explicit operation allowlist. API-token and Device actors are not customer page sessions and cannot use the page `[Authorize]` attribute as a substitute for their typed API route/handler policy.

## 3. Authenticated Control Plane routes

All eight routes below use `[Authorize]`, `ControlLayout`, the Control Plane cookie scheme and an explicit page-level `ControlPlaneHostGuard`/ `control_plane` claim check. Each page calls `IAdminGate`; operator permissions are reloaded from the persisted role, DisabledAt and TOTP state. The signed elevation claim is required again for privileged mutations.

| Route | Component | Page/read permission | Mutation boundary |
|---|---|---|---|
| `/admin/organizations` | `Admin/Organizations.razor` | `OrganizationsRead` | Organization/user management, entitlements, lifecycle and conversion each require their specific permission combination; privileged operations also require current TOTP elevation. |
| `/admin/operators` | `Admin/Operators.razor` | `OperatorRolesManage` | Role assignment/removal requires the same permission plus fresh TOTP elevation. Only SystemAdministrator receives this permission. |
| `/admin/operations` | `Admin/Operations.razor` | `OperationsRead` | Container log tails additionally require `ContainerLogsRead`; process metadata alone does not grant log access. |
| `/admin/billing/plans` | `Admin/BillingPlans.razor` | `BillingRead` | Create/update requires `BillingManage` plus fresh TOTP elevation. |
| `/admin/billing/invoices` | `Admin/BillingInvoices.razor` | `BillingRead` | Issue/mark paid/void/mark uncollectible and other writes require `BillingManage` plus fresh TOTP elevation. |
| `/admin/audit` | `Admin/Audit.razor` | `AuditRead` | CSV export additionally requires `AuditExport`; read visibility does not imply export permission. |
| `/control/security` | `Admin/Security.razor` | `OrganizationsRead` plus Control Plane identity | Authenticator/recovery operations recheck the current operator and require the appropriate elevation where the action is privileged. |
| `/admin/email` | `Admin/Email.razor` | `EmailSettingsRead` | SMTP changes and test-email actions require `EmailSettingsManage` plus fresh TOTP elevation. |

### Persisted operator role mapping

The single source is `OperatorRolePermissionSets`, not the visible navigation:

| Operator role | Organization / user | Operations / logs | Billing | Audit | Operator roles / email |
|---|---|---|---|---|---|
| Support | OrganizationsRead/Manage, UsersRead/Manage, EntitlementsRead | OperationsRead, ContainerLogsRead | — | AuditRead | — |
| Billing | OrganizationsRead, EntitlementsRead/Manage | — | BillingRead/Manage | AuditRead | — |
| Auditor | OrganizationsRead, UsersRead, EntitlementsRead | OperationsRead | BillingRead | AuditRead/Export | — |
| SystemAdministrator | All current operator permissions | All current operator permissions | All current operator permissions | All current operator permissions | OperatorRolesManage, EmailSettingsRead/Manage |

Every role receives `OrganizationsRead`, which is the common admission check for the shared Control Plane shell and its Security page. `DatabaseAdminGate` still refuses non-Human actors, unknown permission bits, disabled accounts, inconsistent persisted role/IsAdmin state and operations requiring a missing/expired TOTP elevation.

**Navigation finding:** the audited `ControlLayout` snapshot rendered links for all operator sections regardless of the persisted role, even though each destination page denied unauthorized roles. PR #525 changes only navigation visibility by reading the verified permission set from `IAdminGate`; it leaves page/action gates intact and adds BUnit coverage for all four roles. Do not treat the role-aware navigation item as closed until that PR passes exact-head CI and is merged.

## 4. Host and cookie boundary

`ControlHostMiddleware` is earlier than page routing and has three explicit deployment modes:

- `customer`: serves only the configured customer host and returns 404 for `/admin/*`, `/control/*`, `/v1/admin/*`, Control cookie login, bootstrap and recovery paths.
- `control`: serves only the configured control host and an explicit allowlist of eight Control UI pages, their required authentication/audit endpoints and shared shell assets; customer routes such as `/dashboard`, `/billing` and `/v1/tasks` are 404.
- `combined`: preserves development/legacy operation, but control-only paths are still hidden on the customer hostname and the Control host still applies the exact allowlist.

The standalone `ProjectBeacon.API` host has a separate operator-route middleware and always returns 404 for Control login, operator audit, bootstrap and recovery endpoints. The customer `BeaconAuth` cookie/customer JWT is not accepted as a `BeaconControlAuth` operator session. Page-level host checks protect an already-open Blazor circuit as well as a fresh navigation.

## 5. Existing regression evidence

- `ControlHostMiddlewareTests`: customer/control/combined deployment mode host restrictions; 404/no-store for control-only customer paths; exact Control host allowlist; unlisted customer/API routes hidden; standalone API operator routes hidden.
- `ControlPlaneHostGuardTests`: browser-side host/mode route guard for customer and Control layouts.
- `ControlPlaneAuthenticationHttpTests`: separate operator cookie, rejection of customer cookie/JWT for audit, Control host authentication, customer host 404 and origin/logout protections.
- `EndpointAuthorizationInventoryTests`: every mapped `/v1` endpoint must have explicit Anonymous or typed actor/capability metadata; representative route policies are asserted.
- `DatabaseAdminGateTests`: persisted role permission sets, non-human denial, role/session revocation, disabled-account denial, permission validation and TOTP step-up.
- `ShellChromeTests`: customer Organization/Billing navigation visibility across desktop drawer, mobile More and Command Palette for project-only members, Org Members and Org Admins.
- `ControlPlaneAuditAuthorizationTests`: the audit page rechecks persisted operator role after role removal while the circuit remains open.
- `ControlLayoutAuthorizationTests` (PR #525): role-conditional Control navigation matrix; pending exact-head CI at the time this inventory was written.

## 6. Remaining verification (not closed by this inventory)

- Browser/device screenshots for all customer and Control page families on desktop/tablet/mobile.
- Keyboard, focus, screen-reader, long-locale and overflow checks for dialogs, menus, forms and tables.
- Direct deep-link denial after role revocation for each Control page and the higher-risk customer routes; Application/HTTP handler tests remain authoritative in the meantime.
- Physical iOS/Android keyboard behavior; the new Chat VisualViewport test simulates the browser event, not an actual system keyboard.
- Live production Control/customer host and TLS smoke remains an operational deployment check, not inferred from unit tests.

No production data, VPS configuration, authorization contract, API endpoint or database schema is changed by this inventory.
