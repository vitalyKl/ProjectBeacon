# ProjectBeacon — Authorization Matrix

> **H1.1 (Hardening Roadmap).** Canonical map of who may read / create / update / delete / execute / administer every resource in the `/v1` control plane.
>
> **Scope of this document: CURRENT BEHAVIOR ONLY.** It describes what the code actually enforces today. It does **not** prescribe what should change. Every broad or surprising permission is recorded with `Status: REVIEW REQUIRED` so that H1.2+ can decide each one individually.

---

> **Target policy:** H1.1 decisions are recorded separately in [ProjectBeacon-authorization-target-matrix.md](ProjectBeacon-authorization-target-matrix.md). This file remains the current-behavior/evidence baseline; its `REVIEW REQUIRED` notes are not approved target permissions.

## 1. Purpose and status taxonomy

This matrix is the single reference for authorization across the `ProjectBeacon.API` control plane. It exists to:

1. Make the current enforcement model explicit and reviewable.
2. Surface every permission that is broader than the surrounding pattern (so nothing is silently "legitimized").
3. Provide a mechanical cross-check target for later hardening work.

Every authorization statement in this document carries one of these statuses:

| Status | Meaning |
|---|---|
| **CURRENT BEHAVIOR** | What the code enforces today, stated as fact. Neutral. |
| **REVIEW REQUIRED** | Current behavior is broader, weaker, or inconsistent with the surrounding pattern and needs an explicit decision. The 4 fields below must be filled. |
| **TARGET STATE** | Not filled in H1.1. Reserved for the hardening decision. Left as an empty stub throughout. |

For every **REVIEW REQUIRED** item the document records:

- **Current behavior** — what is actually allowed.
- **Current enforcement mechanism** — the route gate + handler check that (or fails to) restrict it.
- **Security / authorization note** — why it is broad or surprising.
- **Status** — `REVIEW REQUIRED`.
- **Target state** — *(empty — decided in H1.2+).*

---

## 2. Actor model

### 2.1 Actor types

`ActorType` (`ProjectBeacon.Application/Authorization/ActorContext.cs`): `Human`, `ApiToken`, `Device`, `Worker`.

The actor is resolved **once** at the HTTP boundary by `ActorContextFactory.FromPrincipal` (JWT → Human, `bcn_` bearer → ApiToken, `bcd_` bearer → Device). Handlers never read `ClaimsPrincipal` directly and never trust client-supplied identity.

| Actor | `UserId` | `DeviceId` | `IsAdmin` | How it authenticates |
|---|---|---|---|---|
| **Human** | always set | null | from user record | JWT (cookie / bearer) |
| **ApiToken** | `CreatedByUserId` (**may be null**) | null | false | `bcn_…` bearer (`ApiTokenAuthMiddleware`) |
| **Device** | null | always set | false | `bcd_…` bearer (`ApiTokenAuthMiddleware`) |
| **Worker** | n/a (no HTTP identity) | n/a | n/a | Postgres DB role + unscoped RLS; **not** an HTTP bearer |

Key identity facts:

- `device_owner_id` is **metadata only** — it is never used to authorize. `NameIdentifier` is **not trusted** for devices (`ActorContextFactory`).
- A `Worker` is the database role plus unscoped RLS across all projects. It is **not** an HTTP actor, so it does not appear in the per-route HTTP matrix below; its access is defined by row-level-security policy, not endpoint gates.

### 2.2 Human roles

`MemberRole` (`ProjectBeacon.Domain/Enums/MemberRole.cs`): `Owner = 0`, `Admin = 1`, `Member = 2`.

Role checks are performed in `ProjectAuthorization` (`ProjectBeacon.Application/Authorization/ProjectAuthorization.cs`):

| Method | Enforced rule (in order) |
|---|---|
| `CanManageProjectAsync` | system-admin bypass → **ApiToken → `false`** → org-owner/admin bypass → project-member `Owner`/`Admin` |
| `CanManageOrgAsync` | system-admin bypass → org-member `Owner`/`Admin` |
| `AddMember` / `RemoveMember` | **ApiToken → `Forbidden`**, then `CanManageProjectAsync` |
| `CreateToken` / `RevokeToken` / `ManageTokens` | **ApiToken → `Forbidden`**, then `CanManageProjectAsync` |

> A **system admin** (`User.IsAdmin`) short-circuits all `CanManage*` checks. There is no system-admin bypass in the HTTP handlers themselves — the bypass lives in `ProjectAuthorization`.

**Per-role access (project scope, current behavior).** `Owner` and `Admin` are equal for the base `CanManageProject` / `CanManageOrg` check (both pass at line 25/35); the differences are the elevated actions below:

| Action | Member | Admin | Owner | System admin |
|---|---|---|---|---|
| Base read (RLS) + task/context/etc. | ✅ | ✅ | ✅ | ✅ |
| `CanManageProject` / `CanManageOrg` (update project, manage members, revoke tokens, list tokens) | ❌ | ✅ | ✅ | ✅ |
| Add member with role `Member`/`Admin` | ❌ | ✅ | ✅ | ✅ |
| **Grant `Owner` role** (AddMember, `ProjectAuthorization.cs:46`) | ❌ | ❌ | ✅ | ✅ |
| Remove a non-Owner member (also: self-leave always allowed) | self only | ✅ | ✅ | ✅ |
| **Remove an `Owner`** (requires >1 owner; `:66–77`) | ❌ | ❌ | ✅ | ✅ |
| Create a token **without** `Admin` cap | ❌ | ✅ | ✅ | ✅ |
| **Create a token with `Admin` cap** (`:97–101`) | ❌ | ❌ | ✅ | ✅ |
| Revoke a token (`RevokeToken`) | ❌ | ✅ | ✅ | ✅ |
| **`ManageTokens`** (`:85`, requires `actor.IsAdmin`) | ❌ | ❌ | ❌ | ✅ |

Notes on the table:
- **ApiToken** is blocked from every management action above (`actor.IsApiToken → Forbidden` in `AddMember` / `CreateToken` / `RevokeToken` / `ManageTokens`, and `CanManage*Async` returns `false` for tokens). Tokens act only through their granted capabilities on the non-management surface (§2.3).
- **System admin** (`User.IsAdmin`) passes all of the above regardless of membership.
- The `ManageTokens` helper (line 83) is system-admin-only but is **not referenced by any handler** (dead code). The actual token HTTP endpoints route through `CreateToken` / `RevokeToken` (project Owner/Admin), so token management in practice is Owner/Admin, not system-admin.

### 2.3 Api-token capabilities

`ApiTokenCapability` (`ProjectBeacon.Domain/Enums/ApiTokenCapability.cs`) is a `[Flags] long`: `TaskRead`, `TaskWrite`, `SessionDrive`, `ContextRead`, `Admin`.

Capability gates work as follows (`ActorRequirementExtensions.HasCapability`):

- If the actor is **not** an `ApiToken` (i.e. Human or Device) → the check **always returns `true`**.
- If the actor **is** an `ApiToken` → it passes only if its granted set includes the required capability, **or** includes `Admin`.

**Consequence:** `RequireHumanOrApiToken(X)` does **not** restrict humans or devices at all — it only restricts api tokens. A human always passes any capability gate. The capability system is a token-scoping mechanism, not a human-authorization mechanism.

### 2.4 The three HTTP enforcement layers

1. **Route gate** — endpoint filters (`ActorRequirementExtensions`): `RequireAuthorization` (401 for anon), `RequireHuman()` (403 for non-humans), `RequireHumanOrApiToken(cap)` (403 for tokens lacking cap; Admin bypasses), `RequireDevice()` (401 for non-devices + adds `AllowDeviceActorAttribute`), `AllowAnonymous`. Each typed actor gate now also emits `RouteActorRequirementMetadata`, used by the generated route inventory.
2. **Device-actor boundary** — `DeviceActorBoundaryMiddleware` runs on every request: if the actor is a `Device` and the endpoint **lacks** the `AllowDeviceActorAttribute` (added by `RequireDevice()`), the request is rejected with **403**. A device can therefore **only** reach the `RequireDevice()` routes.
3. **Handler-level checks** — Application handler role checks:
   - `ProjectAuthorization.*` role checks (see 2.2).
   - - **Do not infer Human identity from a non-null `UserId`.** An API token may carry `CreatedByUserId` as creator metadata, but remains `ActorType.ApiToken`; human-only actions must check `IsHuman`. `finish_work` accepts a token by `TokenId`, binds it to its project and `Work/Execute`, records `ApiToken`/`TokenId` attribution, and does not create a human-authored comment. Model registry/proxy endpoints are `RequireHuman()`.

Because of layer 2, a Device can reach only routes marked with `RequireDevice()`. The current device surface contains five device-management/daemon routes plus three chat ingestion routes: append part, mark idle, and report usage.

---

## 3. A. Resource-group rollup matrix

Legend for the actor columns:

- **H** = Human (any role)
- **H-manage** = Human with a manager role (project `Owner`/`Admin`, or org `Owner`/`Admin`, or system admin)
- **T** = ApiToken (any caps)
- **T(cap)** = ApiToken holding the stated capability (or `Admin`)
- **D** = Device
- **A** = allowed, **A(cap)** = allowed only for tokens holding the cap, **B** = blocked
- **RLS** = visibility further narrowed by tenant / project / user row-level filters in the handler

| Resource group | Read | Create | Update | Delete | Execute / Drive | Administer | Actor reality (today) |
|---|---|---|---|---|---|---|---|
| **Auth (self)** | A (self) | — | A (self) | — | — | bootstrap/recover = break-glass | Human self-service; anon auth surface rate-limited |
| **Version / public** | A | — | — | — | — | — | `AllowAnonymous` |
| **Project (meta)** | read = Human + `Project/Read` | create = Human + Org/Administer + project entitlement | update = Human + Project/Administer | delete/restore = Human owning Org Owner or System Admin | — | members/invites/tokens = H-manage | Project discovery is limited to direct ProjectMembers and inherited Org Owner/Admin, and every customer project read model (discovery, switcher, current-project binding, overview/pulse and the `/v1/projects` inventory including the System Admin branch) includes only non-deleted projects in Active organizations; System Admin does not bypass Suspended/Closed lifecycle in customer read models and operator inspection remains in the Control Plane (PRs #549/#552). A suspended-only membership binds no tenant: `CurrentProjectLookup` resolves active organizations only and a live circuit whose organization was suspended is signed out fail-closed unless another active membership remains. `GetProjectHandler` independently enforces exact `Project/Read` (canonical AuthorizationService, which checks active Project and Organization lifecycle) before reading the project row and redacts `ReviewCheckCommand` unless Project/Administer. Project deletion is a separate lifecycle boundary: only the owning Org Owner or System Admin may move the project to Trash for a fixed 30-calendar-day recovery window; restore is available only before the deadline. Worker purges after expiry. Project credentials are revoked and pending Project invites expire; restore does not reactivate either. Local workstation files/worktrees are not deleted. Active commands, live Pipeline sessions and streaming Chat block deletion. |
| **Org (meta)** | read = Human Org member | create = Human, disabled in InviteOnly Alpha | update = Human + Org/Administer | — | — | invites = H-manage | `CreateOrgHandler` provisions the initial Owner only when InviteOnly is disabled; deployed Alpha provisioning remains operator-managed. Update requires Org Owner/Admin. Ordinary Org Members do not receive project visibility from Org membership alone. |
| **Project membership** | list = H-manage | add = H-manage | role change = H-manage (Owner transition = Owner) | remove = H-manage | — | — | Human-only. Roster Read and Member/Admin role changes require Project/Administer (project or inherited org Owner/Admin); any change to/from Owner additionally requires a Project/Org Owner or system admin. The last Owner cannot be demoted. |
| **Api tokens** | list/get = H-manage | create = H-manage | — | revoke = H-manage | — | — | Human-only (ApiToken forbidden in handler) |
| **Invites** | list = H | create = H-manage | — | revoke = H-manage | — | — | Human-only |
| **Task (core CRUD)** | list/get = Human / T(TaskRead) | create = Human / T(TaskWrite) | update = Human / T(TaskWrite) | delete = Human | — | — | API filters enforce actor type/capability; Application handlers additionally check `Task/Read`, `Task/Create`, `Task/Update` or `Task/Delete`. Project Members can read/create/update tasks; task deletion is restricted by Project Administer. Token access is project-bound. |

The Blazor `/delivery` overview is backed by `GetDeliveryOverviewHandler` (no HTTP mutation or executor route). It requires a verified `ActorContext` with `Task/Read` for the exact project, applies the same project-scoped EF/RLS filters, and caps the read model at 100 delivery-relevant tasks and 100 recent Candidate snapshots. It exposes separate truncation flags for both caps. Candidate evidence is projected only for the exact Release.CandidateId/ReleaseCandidateSnapshot pair; raw immutable snapshot JSON is never returned.
| **Task (status/claim/substage/deps/review/steps/comments)** | steps = Human / T(TaskRead) | status/claim/substage/deps/review-notes = Human / T(TaskWrite); comments = Human | steps = Human / T(TaskWrite) | step toggle/delete = Human | — | — | Application handlers enforce `Task/Update`, `Task/Create` and `TaskStep/Read/Create/Update/Delete`. Project Members may create TaskSteps; TaskStep Update/Delete are Project Administer-only. Comments are Human-only at the route and require Task/Create. |
| **Pipeline** | read = Human / T(TaskRead) | start, subtask and review drive = Human / T(SessionDrive) | session launch/result/review drive = Human / T(SessionDrive) | cancel/restart = Human / T(SessionDrive) | verdict = Human Project/Org Owner/Admin or exact task/session-pinned T(Review); final approve = Human Project/Org Owner/Admin | force-close = Human or T(Admin), with privileged handler policy | Project Members and inherited Org Owners/Admins may read and drive sessions within scope; interactive form replies additionally require ownership of the exact non-revoked workstation pinned to the session and its attached ProjectRuntime. Ordinary Org Members without ProjectMember remain denied. Members cannot submit human Approve/Reopen verdicts or final approval. General SessionDrive tokens cannot submit verdicts. No persisted human reviewer assignment exists yet. |
| **Context / brief** | Human project member or inherited Org Owner/Admin; bound T(ContextRead) | Human Native upsert is immediately Reviewed; Actor drafts/imported files remain NeedsReview pending Human approval | Human member edits reviewed content; Actor may revise only its own NeedsReview draft | Context node delete = Project/Administer | Compile/export = ContextRead; task-scoped compile additionally requires TaskRead for task title/description (PR #323) | Constraint activate/reject and Decision/Constraint history restore = Project/Administer | PR #323 (merged) validates Project/Repo/Path/Task locators, same-org Repo and same-project Task ownership, scope selection/precedence and effective SourceNodeIds. Compile and non-human list/get expose Reviewed sections only; Human reviewers retain NeedsReview visibility. Shared export selector is PR #331. No composite TaskId FK yet; native Context UI remains Project-only. |
| **Decisions** | Human project member or inherited Org Owner/Admin; bound T(ContextRead) | Human member creates Proposed decision; live task-bound Actor may submit a proposal | Accept/deprecate/supersede = Human Project/Org Owner/Admin | — | — | Project/Org Owner/Admin | Reads are project-bound for tokens. Supersede requires a replacement in the same project; restoring Decision history is Owner/Admin-only. |
| **Milestones** | list/get = Human project member or inherited org Owner/Admin | create/update/close/reopen/delete = same membership gate | — | — | — | `RequireHuman` plus explicit project membership in all handlers; project-scoped reads verify the URL ProjectId |
| **Labels** | list/match = Human or TaskRead token (project scope) | create = H-manage | update/path/delete = H-manage | — | — | — | Application handlers require `Label + Create/Update/Delete` (Project Administer); reads remain project-scoped and token reads require `TaskRead` |
| **Reports** | Human project member or inherited Org Owner/Admin (HTTP routes are Human-only) | Human project member generates snapshot | — | — | Context-cost report = Human + Task/Read on resolved task | — | Report handlers authorize Report/Read or Report/Create; PR #323 preserves the list endpoint's Forbidden result as HTTP 403. |
| **Chat** | sessions/parts = H | session = H | prompt/abort = H | — | append-part/idle/usage = **D** (`RequireDevice`) | — | Human for drive; device-only stream ingestion routes are explicitly marked `RequireDevice` |
| **Device (registration)** | list = H | create = H | — | revoke = H | — | — | Human-only |
| **Device (commands/runtimes)** | Runtime summary = Human `ProjectRuntime/Read` (Project Member or inherited Org Owner/Admin); diagnostics adds LocalRoot only for device owner or Project/Org Owner/Admin | attach = Human `ProjectRuntime/Read` + device must belong to caller | — | exact device owner may detach their own binding without `ProjectRuntime/Read`; other callers require `ProjectRuntime/Read` plus `Project/Administer` | heartbeat/claim/complete/config = **D** | — | PR #330 (merged) revokes bindings when project/org membership changes remove all effective access, preserving direct membership, inherited Org Owner/Admin and System Administrator access. Workstation command enqueue authorizes through canonical `AuthorizationService.CanAsync(ProjectRuntime, Execute)` at preflight and inside the transaction-locked recheck, so a Suspended organization or deleted project cannot queue commands even for direct ProjectMembers, while inherited Org Owner/Admin access still queues against an explicitly attached runtime (PR #554). Device-originated Chat callbacks (`AppendChatPart`/`MarkChatIdle`/`ReportChatUsage`) and harness credential refresh require the exact active-tenant project row lock (`DeletedAtUtc == null` and owning `Org.LifecycleStatus == Active`) before mutating session state or re-issuing credentials; a harness refresh for a suspended tenant is Forbidden and revokes the previous credential without a replacement (PR #555). Pending runtime commands run normal failure completion effects; harness tokens for Pending/Running are revoked. Running processes remain active; no generic stop/ack handshake exists. LocalRoot is not exposed to ordinary Project Members |
| **Model backends** | personal registry = Human (own account); proxy status = Human-only route + exact current project scope | personal backend upsert = Human (own account) | role binding/unbinding = Human + Project/Administer | personal backend delete = Human (own account; only when unbound) | proxy reload/unload = Human + Project/Administer | — | Personal backend/template configuration remains account-owned. Proxy status requires an exact tenant-selected project and reads only an online device referenced by that project's `ProjectRuntime`; an arbitrary online device or project membership alone is not consent. Reload/unload additionally require Project/Administer, queue a command with the exact ProjectId under the project mutation lock, and are serialized against runtime detach/revocation. No attached, offline or ambiguous target returns unavailable without host/device details. |
| **Eval** | — | run = H | — | — | — | — | Human-only (`UserId is null → 401`) |
| **Work (finish_work)** | — | — | — | — | finish = Human / T(TaskWrite) | — | API route requires Human or TaskWrite token; `FinishWorkHandler` checks `Work/Execute` before and after the project lock. Worker completion is a separate internal path authenticated by the WorkerToken. |
| **Content proposals / policies** | list = H (project member); mine = T(ContextRead, own live Actor) | H (project member) / T(ContextRead, project-bound live Actor) | withdraw = original author only; policy = H-manage | — | accept/reject = H (project member); Decision/Constraint = H-manage | H-manage changes policy | List is human-only; token submission/withdrawal is bound to its active Actor task/subtask/session; RepoPatch is docs-writer-only and applies through a device command after approval. |
| **Worker** | — | — | — | — | — | — | **Not an HTTP actor.** DB role + unscoped RLS, all projects. `BEACON_WORKER_TOKEN` is only an `ActorId` for finish-work / force-close (constant-time compare), never a bearer. |

---

## 4. B. Full endpoint appendix

Columns: **Method** · **Route** · **Source** (file:line) · **Actor-type requirement** · **Required capability** · **Application / handler check** · **Scope** · **Notes / status**.

> Note: The "Application / handler check" column includes inline guards that predate the endpoint-filter consolidation. For `RequireHuman` routes the filter returns 403 before the handler runs, making any `UserId is null → 401` guard unreachable by non-humans. For `RequireHumanOrApiToken` routes the guard remains as a creator-identity check.

Actor-type requirement shorthand (effective, after all three layers):
- **Any-auth** = `RequireHumanOrApiToken(cap)` — Human or ApiToken with the required cap (or `Admin`); **Device blocked** by the device boundary.
- **Human-only** = `RequireHuman()` → 403 (blocks tokens and devices).
- **Human-manager** = Human-only + `ProjectAuthorization` manager check.
- **Token-gated** = tokens further limited by the required capability; humans unaffected.
- **Device** = `RequireDevice()` → 401 + `AllowDeviceActorAttribute` (device boundary pass).
- **Anon** = `AllowAnonymous`.

### 4.1 Auth (`AuthEndpoints.cs`)

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/auth/bootstrap` | AuthEndpoints.cs:20 | Anon | — | `BOOTSTRAP_ADMIN_TOKEN` checked in constant time; one-time bootstrap transaction with process gate + PostgreSQL advisory lock; denied attempts audited | global / Control Plane host only | CURRENT BEHAVIOR: Web ControlHostMiddleware permits the route only on the control origin; customer host returns 404; standalone API always returns 404. Endpoint uses the `auth` IP rate-limit policy. Creates exactly one initial System Administrator and returns its generated password once. |
| POST | `/v1/auth/recover-admin` | AuthEndpoints.cs:21 | Anon | — | separate `ADMIN_RECOVERY_TOKEN` checked in constant time; requires an active System Administrator; password + TOTP/recovery state reset and SessionVersion invalidation are audited | global / Control Plane host only | CURRENT BEHAVIOR: available only through the Web Control Plane origin; customer host and standalone API return 404. Uses the `auth` IP rate-limit policy; fails closed if the dedicated secret is absent and never accepts the bootstrap token. Generated password is returned once. |
| POST | `/v1/auth/login` | AuthEndpoints.cs:22 | Anon | — | credential check | global | rate-limited (`auth`) |
| POST | `/v1/auth/register` | AuthEndpoints.cs:23 | Anon | — | invite required if `AUTH_LOCAL_INVITE_ONLY` | global | rate-limited |
| POST | `/v1/auth/forgot-password` | AuthEndpoints.cs:24 | Anon | — | always 200 (no enumeration) | global | rate-limited |
| POST | `/v1/auth/reset-password` | AuthEndpoints.cs:25 | Anon | — | reset token (`bcr_`, SHA-256) | global | rate-limited |
| POST | `/v1/auth/change-password` | AuthEndpoints.cs:26 | Human-only | — | `UserId is null → 401` (:127) | self | rate-limited |
| POST | `/v1/auth/logout` | AuthEndpoints.cs:27 | Human-only | — | `UserId is null → 401` (:163) | self | rate-limited |
| GET | `/v1/auth/me` | AuthEndpoints.cs:28 | Human-only | — | `UserId is null → 401` (:176) | self | |
| GET | `/v1/auth/options` | AuthEndpoints.cs:29 | Anon | — | — | global | |
| GET | `/v1/invites/{token}` | AuthEndpoints.cs:30 | Anon | — | invite token lookup (`IgnoreQueryFilters`) | global | rate-limited |
| POST | `/v1/invites/{token}/accept` | AuthEndpoints.cs:31 | Human-only | — | `UserId is null → 401` (:149) | self | |

### 4.2 Version (`VersionEndpoints.cs`)

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| GET | `/v1/version` | VersionEndpoints.cs:11 | Anon | — | — | global | `{ version, gitSha }` |

### 4.3 Projects (`ProjectEndpoints.cs`)

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/projects` | ProjectEndpoints.cs | Human-only | — | `CreateProjectHandler` requires `ActorType.Human` even on direct Application invocation, then checks canonical Org/Administer (including Organization lifecycle), project entitlement and persisted user; creator becomes Project Owner | active org → project | API-token `CreatedByUserId` is metadata, not Human identity. Direct construction without an injected `IAuthorizationService` uses a local `AuthorizationService` fallback; it does not use a membership-only bypass. Suspended/Closed Organizations are rejected for Owners, Admins and System Admins. |
| PUT | `/v1/projects/{projectId}` | ProjectEndpoints.cs | Human-only | — | `Project/Administer` | project | Rename and description. |
| DELETE | `/v1/projects/{projectId}` | ProjectEndpoints.cs | Human-only | — | owning Org Owner or System Admin (`ProjectLifecycleAuthorization`), independent of `Project/Administer` | exact project → owning Org | Soft-deletes to Trash for 30 calendar days. Restore is allowed only while the original fixed deadline is still in the future. Worker purges after expiry. Delete conflicts while workstation commands, live Pipeline sessions or streaming Chat remain. Project API tokens are revoked and pending Project invites expire; neither is reactivated on restore. User-owned workstation directories/worktrees are never deleted. |
| POST | `/v1/projects/{projectId}/restore` | ProjectEndpoints.cs | Human-only | — | owning Org Owner or System Admin (`ProjectLifecycleAuthorization`); restore also rechecks project entitlement | exact project → owning Org | Restores only while the original fixed 30-calendar-day purge deadline is still in the future. Expired projects cannot be restored; tokens and pending invites stay revoked/expired. |
| GET | `/v1/orgs/{orgId}/projects/trash` | ProjectEndpoints.cs | Human-only | — | owning Org Owner or System Admin (`ListDeletedProjectsHandler`) | exact Org | Lists only deleted projects in the requested Org whose purge deadline has not passed; bounded to 100 rows. Org Admin and Project Owner/Admin do not inherit Trash visibility. |
| GET | `/v1/projects/trash` | ProjectEndpoints.cs | Human-only | — | Org Owner across owned Orgs or System Admin (`ListDeletedProjectsHandler`) | owned Orgs / system-wide | Org Owners see deleted projects only in Orgs they own; System Admin sees all eligible projects. Results exclude expired purge deadlines and are bounded to 100 rows. |
| GET | `/v1/projects/{projectId}` | ProjectEndpoints.cs | Human-only | — | `GetProjectHandler`: exact `Project/Read`; `ReviewCheckCommand` is returned only to Project/Administer | project | Handler independently authorizes the target project; route tenant selection is an additional boundary, not the sole read check. |
| GET | `/v1/orgs/{orgId}/projects` | ProjectEndpoints.cs | Human-only | — | `ListProjectsHandler`: direct ProjectMember or inherited Org Owner/Admin, with requested OrgId filter | org | Ordinary Org Members do not discover projects through Org membership alone. |
| GET | `/v1/projects` | ProjectEndpoints.cs | Human-only | — | `ListProjectsHandler`: direct ProjectMember or inherited Org Owner/Admin; System Admin uses explicit operator path | tenant | Not a general unfiltered project list. |
| POST | `/v1/projects/{projectId}/members` | ProjectEndpoints.cs | Human-only | — | `AddProjectMemberHandler`: `CanAddMemberAsync`, duplicate guard and `OrgMemberCapacity.CheckReservationAsync` | exact project + owning Org capacity lock | Direct ProjectMember addition is serialized with Org/Project invitation and acceptance operations. The shared seat evaluator counts distinct active users reached through OrgMember or ProjectMember; an already-counted user consumes no duplicate seat. |
| DELETE | `/v1/projects/{projectId}/members/{userId}` | ProjectEndpoints.cs | Human-only | — | `RemoveProjectMemberHandler`: ProjectMember/Delete and Owner-transition rules | project | After removal, exact ProjectRuntime bindings and pending project commands are revoked/cancelled only when the target user has no remaining effective project access (direct membership, inherited Org Owner/Admin or System Admin). Running process tokens are revoked; local files/worktrees are preserved. |
| GET | `/v1/projects/{projectId}/members` | ProjectEndpoints.cs | Human-only | — | `ProjectMember/Read` → Project/Administer | project | Ordinary Project Members receive Forbidden; roster is limited to Project/Org Owner/Admin. |
| POST | `/v1/projects/{projectId}/invites` | ProjectEndpoints.cs | Human-only | — | `CanAddMemberAsync` / project or org manager checks plus `OrgMemberCapacity.CheckReservationAsync` | exact project + owning Org capacity lock | Pending Project and Org invitations share distinct normalized-email reservations. Project-invite acceptance creates only ProjectMember and consumes the reservation atomically; it does not create OrgMember or accept a separate Org invite. |
| GET | `/v1/projects/{projectId}/invites` | ProjectEndpoints.cs | Human-only | — | `Project/Administer` | project | Owner/Admin only. |
| DELETE | `/v1/projects/{projectId}/invites/{inviteId}` | ProjectEndpoints.cs | Human-only | — | `Project/Administer` | project | Pending invitations only. |
| POST | `/v1/projects/{projectId}/tokens` | ProjectEndpoints.cs | Human-only | — | `ProjectAuthorization.CreateToken` | project | Manager check; ApiToken cannot mint a token. |
| GET | `/v1/projects/{projectId}/tokens` | ProjectEndpoints.cs | Human-only | — | `Project/Administer` | project | Manager-only token inventory. |
| GET | `/v1/projects/{projectId}/tokens/{tokenId}` | ProjectEndpoints.cs | Human-only | — | `Project/Administer` | project | Manager-only token detail. |
| DELETE | `/v1/projects/{projectId}/tokens/{tokenId}` | ProjectEndpoints.cs | Human-only | — | `ProjectAuthorization.RevokeToken` | project | Revoke only within authorized project scope. |

### 4.4 Tasks (`TaskEndpoints.cs`)

All routes require authentication. The route-level actor/capability filter and Application-level resource check are separate and both apply.

| Method | Route | Actor | Cap | Application / handler check | Scope | Notes |
|---|---|---|---|---|---|---|
| POST | `/v1/projects/{pid}/tasks` | Human or ApiToken | TaskWrite | `Task/Create` | project | Project Members and project/org managers may create; token is project-bound. |
| PUT | `/v1/projects/{pid}/tasks/{tid}` | Human or ApiToken | TaskWrite | `Task/Update` | project | Project Members and managers may update. |
| PUT | `/v1/tasks/{tid}` | Human or ApiToken | TaskWrite | `Task/Update` | task-resolved | Same Application check after resolving the task. |
| DELETE | `/v1/projects/{pid}/tasks/{tid}` | Human-only | — | `Task/Delete` | project | Delete is Project Administer-only. |
| DELETE | `/v1/tasks/{tid}` | Human-only | — | `Task/Delete` | task-resolved | Same Application check after resolving the task. |
| GET | `/v1/projects/{pid}/tasks` | Human or ApiToken | TaskRead | `Task/Read` | project | Token must be bound to the project. |
| GET | `/v1/projects/{pid}/tasks/{tid}` | Human or ApiToken | TaskRead | `Task/Read` | project | The handler verifies task/project membership. |
| GET | `/v1/tasks/{tid}` | Human or ApiToken | TaskRead | `Task/Read` | task-resolved | This route has the same TaskRead gate as its project-scoped sibling. |
| PATCH | `/v1/projects/{pid}/tasks/{tid}/status` | Human or ApiToken | TaskWrite | `Task/Update` | project | |
| PATCH | `/v1/tasks/{tid}/status` | Human or ApiToken | TaskWrite | `Task/Update` | task-resolved | |
| PATCH | `/v1/projects/{pid}/tasks/{tid}/substage` | Human or ApiToken | TaskWrite | `Task/Update` | project | |
| PATCH | `/v1/tasks/{tid}/substage` | Human or ApiToken | TaskWrite | `Task/Update` | task-resolved | |
| PATCH | `/v1/projects/{pid}/tasks/{tid}/claim` | Human or ApiToken | TaskWrite | `Task/Update` | project | |
| PATCH | `/v1/tasks/{tid}/claim` | Human or ApiToken | TaskWrite | `Task/Update` | task-resolved | |
| POST | `/v1/projects/{pid}/tasks/{tid}/comments` | Human-only | — | `Task/Create` | project | Human comment creation; no API-token route. |
| POST | `/v1/tasks/{tid}/comments` | Human-only | — | `Task/Create` | task-resolved | Same handler check. |
| PUT | `/v1/projects/{pid}/tasks/{tid}/dependencies` | Human or ApiToken | TaskWrite | `Task/Update` | project | |
| PUT | `/v1/tasks/{tid}/dependencies` | Human or ApiToken | TaskWrite | `Task/Update` | task-resolved | |
| PATCH | `/v1/projects/{pid}/tasks/{tid}/review-notes` | Human or ApiToken | TaskWrite | `Task/Update` | project | |
| PATCH | `/v1/tasks/{tid}/review-notes` | Human or ApiToken | TaskWrite | `Task/Update` | task-resolved | |
| GET | `/v1/tasks/{tid}/steps` | Human or ApiToken | TaskRead | `TaskStep/Read` | task-resolved | |
| POST | `/v1/tasks/{tid}/steps` | Human or ApiToken | TaskWrite | `TaskStep/Create` | task-resolved | Project Members may create steps. |
| PATCH | `/v1/steps/{sid}` | Human-only | — | `TaskStep/Update` | step → task | Project Administer-only; ordinary Project Members are not allowed to toggle. |
| DELETE | `/v1/steps/{sid}` | Human-only | — | `TaskStep/Delete` | step → task | Project Administer-only. |

Task-step authorization was tightened in merged PR #302. Do not infer the role from the HTTP verb alone: Project Members may create steps, but cannot update or delete them. Task comments remain Human-only at the route. Task deletion is also separately Project Administer-gated in Application.

### 4.5 Pipeline (`PipelineEndpoints.cs`)

Pipeline drive routes use `RequireHumanOrApiToken(SessionDrive)`; Application handlers additionally bind actions to the task, pipeline stage, and (for Actor/Review tokens) the pinned session/role. Reads use `TaskRead`. Approval and force-close have separate stricter policies.

| Method | Route | Actor | Cap | Application / handler check | Scope | Notes |
|---|---|---|---|---|---|---|
| GET | `/v1/tasks/{tid}/pipeline` | Human or ApiToken | TaskRead | `Pipeline/Read` | task | |
| POST | `/v1/tasks/{tid}/pipeline/start` | Human or ApiToken | SessionDrive | `Pipeline/Execute`; API token must not already be bound to a pipeline role | task | Initial Planner start. |
| POST | `/v1/tasks/{tid}/subtasks` | Human or ApiToken | SessionDrive | Task/pipeline execution policy | task | |
| POST | `/v1/tasks/{tid}/subtasks/{sid}/session` | Human or ApiToken | SessionDrive | Task/pipeline execution policy | task/subtask | |
| POST | `/v1/sessions/{sid}/launch` | Human or ApiToken | SessionDrive | Session must belong to task; Actor/Review token must match pinned role/session | session/task | |
| POST | `/v1/tasks/{tid}/subtasks/{sid}/result` | Human or ApiToken | SessionDrive | Actor session/task binding | task/subtask/session | |
| POST | `/v1/tasks/{tid}/subtasks/{sid}/fail` | Human or ApiToken | SessionDrive | Actor session/task binding | task/subtask/session | |
| POST | `/v1/tasks/{tid}/pipeline/review/start` | Human or ApiToken | SessionDrive | Planner drive authorization; no competing open Planner/Actor sessions | task | |
| POST | `/v1/tasks/{tid}/pipeline/verdict` | Human or ApiToken | SessionDrive | Human Approve/Reopen requires Project/Org Owner/Admin; token requires exact task/session-pinned Review role | task/review session | Ordinary Members and generic SessionDrive tokens cannot submit verdicts. |
| POST | `/v1/tasks/{tid}/pipeline/review/check` | Human or ApiToken | SessionDrive | Human supplies a check command; token uses only the project's trusted ReviewCheckCommand; payload command is stripped | task/review run | |
| POST | `/v1/tasks/{tid}/pipeline/approve` | Human-only | — | `Pipeline/Administer` | task | Final approval/closure requires Project/Org Owner/Admin; this is separate from the review verdict route. |
| POST | `/v1/tasks/{tid}/pipeline/force-close` | Human or ApiToken | Admin | Privileged handler policy; worker-token path is separate from an HTTP bearer | task | Bypasses the normal review proof; reserve for privileged recovery. |

### 4.6 Context / brief (`ContextEndpoints.cs`)

Context reads are available to Human actors and project-bound ApiTokens with `ContextRead`. Normal content edits and governance transitions are Human-only; the dedicated draft/proposal routes admit only a live task-bound Actor token.

| Method | Route | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|
| GET | `/v1/projects/{pid}/context/nodes` | Human or ApiToken | ContextRead for token | `Context/Read` | project | Human reviewers see all scope types; non-human ContextRead tokens see only Reviewed nodes. Target-scope applicability is applied by compile/export, not by inventory list. |
| POST | `/v1/projects/{pid}/context/nodes` | Human-only | — | Reviewed-content write authorization | project | Human Native upsert creates Reviewed content immediately; revision checked and history appended. Imported/Actor content remains NeedsReview. |
| POST | `/v1/projects/{pid}/context/drafts` | Human or ApiToken | SessionDrive for token | Additional `PipelineRole.Actor` check; draft writer verifies project and proposal scope | project/task | Actor drafts remain `NeedsReview`; an Actor may update only its own eligible draft. |
| GET | `/v1/projects/{pid}/context/nodes/{nid}` | Human or ApiToken | ContextRead for token | `Context/Read`; node is resolved by both ProjectId and NodeId | project | Human reviewers may read NeedsReview drafts; non-human ContextRead tokens receive NotFound for unreviewed nodes. |
| DELETE | `/v1/projects/{pid}/context/nodes/{nid}` | Human-only | — | `Project/Administer` | project | Writes a tombstone ContentVersion and `content.deleted` audit event before deleting the section. |
| POST | `/v1/projects/{pid}/context/import` | Human-only | — | `Context/Create` | project | Imports request-supplied Markdown; source path uniqueness and content-version concurrency are checked. |
| GET | `/v1/projects/{pid}/context/export/agents-md` | Human or ApiToken | ContextRead for token | `Context/Read` | project/repo/path | PR #331 extracts the shared selector used by CompileBrief and export: Repo export includes Project fallback; Path export includes Repo + matching ancestors; Task and NeedsReview scopes are excluded; same-org Repo binding is validated. Stacked on merged PR #323; exact-head CI required. |
| POST | `/v1/projects/{pid}/context/compile` | Human or ApiToken | ContextRead for token; TaskRead additionally when TaskId is supplied | `Context/Execute` + `Task/Read` for task-scoped output (PR #323) | project/repo/path/task | PR #323 validates locators and target ownership, filters Project/Repo/ancestor-Path/exact-Task with specificity precedence, stores effective provenance, gates capsule flags and rejects unsupported handoff. Only Reviewed sections enter the brief. PR #328 (merged) forwards MCP scope/budget and enforces pipeline task pinning. |
| GET | `/v1/projects/{pid}/constraints` and `/constraints/{cid}` | Human or ApiToken | ContextRead for token | `Constraint/Read` | project | Token access is bound to the project. |
| GET | `/v1/projects/{pid}/content-versions` | Human or ApiToken | Target-bound: ContextRead for ProjectDescription, Reviewed ContextSection, Decision and Constraint; Milestone is Human-only | `Context/Read`, `Decision/Read` or `Constraint/Read` as appropriate; TaskDescription is excluded | project/target | Token history lookup verifies the current target: ContextSection must still exist and be Reviewed; NeedsReview/deleted sections return NotFound. Decision/Constraint must still exist. ProjectDescription targetId must equal projectId. Deleted-content tombstones and Milestone history are not exposed to tokens. Dedicated task-history route uses TaskRead and verifies the exact current task/project. |
| POST | `/v1/projects/{pid}/content-versions/{vid}/restore` | Human-only | — | Project membership; Milestone/Decision/Constraint history additionally requires `Project/Administer` | project/target | Revision-checked restore; release guards apply to Task and Milestone targets. |
| POST | `/v1/projects/{pid}/constraints` | Human-only | — | `Constraint/Create` | project | Creates a Proposed constraint; normal Project Members may propose. |
| POST | `/v1/projects/{pid}/constraints/propose` | Human or ApiToken | SessionDrive for token | Additional `PipelineRole.Actor`; proposal write authorization | project/task | Actor proposal path is task-bound and idempotent for a duplicate Proposed constraint. |
| POST | `/v1/projects/{pid}/constraints/{cid}/activate` or `/reject` | Human-only | — | `Project/Administer` | project | Governance transition is restricted to project or inherited organization Owner/Admin. |

### 4.7 Decisions (`DecisionEndpoints.cs`)

Reads are project-scoped and support Human actors plus ApiTokens carrying `ContextRead`. Proposal creation is available to project members and to the live task-bound Actor role. Governance transitions remain Human Owner/Admin operations.

| Method | Route | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|
| POST | `/v1/projects/{pid}/decisions` | Human-only | — | `ProposalProjectAuthorization.CanSubmitAsync` | project | Creates a Proposed decision; membership is required, but approval is a separate action. |
| POST | `/v1/projects/{pid}/decisions/propose` | Human or ApiToken | ContextRead at route; SessionDrive is not the route cap | Additional `PipelineRole.Actor` check; proposal handler verifies project-bound proposal authorization | project/task | Only a live Actor token may use the token path. |
| GET | `/v1/projects/{pid}/decisions` and `/decisions/{did}` | Human or ApiToken | ContextRead for token | `Decision/Read` | project | Token must be bound to the requested project. |
| POST | `/v1/projects/{pid}/decisions/{did}/accept` | Human-only | — | `Project/Administer` on the decision's actual owning project | project | Only project or inherited organization Owner/Admin. |
| POST | `/v1/projects/{pid}/decisions/{did}/deprecate` | Human-only | — | `Project/Administer` on the decision's actual owning project | project | Only project or inherited organization Owner/Admin. |
| POST | `/v1/projects/{pid}/decisions/{did}/supersede` | Human-only | — | `Project/Administer`; replacement must belong to the same project | project | Domain state transition is validated and persisted as a content revision. |
| POST | `/v1/projects/{pid}/content-versions/{vid}/restore` | Human-only | — | `Project/Administer` when target kind is Milestone, Decision or Constraint | project | See §4.6; this restores historical/authoritative state, not just Markdown. |

### 4.8 Milestones (`MilestoneEndpoints.cs`)

**Actor gate:** all routes are Human-only. Read routes require `Milestone/Read`; create, update, delete, close and reopen require `Milestone/Create|Update|Delete|Execute`, which the canonical policy restricts to Project/Organization Owner/Admin (or System Administrator). No API-token capability is granted.

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/projects/{pid}/milestones` | MilestoneEndpoints.cs:23 | Human-only | — | `Milestone/Create` → Project/Administer; Project/Org Owner/Admin or System Administrator | project | Creates initial ContentVersion atomically with the milestone. |
| PUT | `/v1/projects/{pid}/milestones/{mid}` | MilestoneEndpoints.cs:24 | Human-only | — | `Milestone/Update` → Project/Administer; also verifies the URL projectId matches the milestone | project | Revision-checked update; appends ContentVersion. |
| PUT | `/v1/milestones/{mid}` | MilestoneEndpoints.cs:25 | Human-only | — | `Milestone/Update` → Project/Administer after resolving the milestone project | project (resolved) | Legacy route; same authorization, revision and project binding as the project-scoped update. |
| DELETE | `/v1/projects/{pid}/milestones/{mid}` | MilestoneEndpoints.cs:26 | Human-only | — | `Milestone/Delete` → Project/Administer; checks expected projectId | project | A mismatched projectId returns NotFound; writes a tombstone ContentVersion and `content.deleted` audit atomically. |
| DELETE | `/v1/milestones/{mid}` | MilestoneEndpoints.cs:27 | Human-only | — | `Milestone/Delete` → Project/Administer after resolving the milestone project | project (resolved) | Legacy route; same tombstone, audit and authorization as the project-scoped delete. |
| GET | `/v1/projects/{pid}/milestones` | MilestoneEndpoints.cs:28 | Human-only | — | `Milestone/Read`; Project Member or inherited Org Owner/Admin | project | Lists only the requested project's milestones. |
| GET | `/v1/projects/{pid}/milestones/{mid}` | MilestoneEndpoints.cs:29 | Human-only | — | `Milestone/Read`; matches route ProjectId before returning the row | project | A mismatched project/target pair returns NotFound. |
| GET | `/v1/milestones/{mid}` | MilestoneEndpoints.cs:30 | Human-only | — | `Milestone/Read` after resolving the target project | project (resolved) | Legacy route; uses the same read authorization. |
| POST | `/v1/projects/{pid}/milestones/{mid}/close` | MilestoneEndpoints.cs:31 | Human-only | — | `Milestone/Execute` → Project/Administer; verifies the URL ProjectId and release mutation guard | project | Appends a ContentVersion when the state changes; repeated close is idempotent. |
| POST | `/v1/projects/{pid}/milestones/{mid}/reopen` | MilestoneEndpoints.cs:32 | Human-only | — | `Milestone/Execute` → Project/Administer; verifies the URL ProjectId and release mutation guard | project | Appends a ContentVersion when the state changes; repeated reopen is idempotent. |

### 4.9 Labels (`LabelEndpoints.cs`)

**Authorization contract:** label reads are project-scoped; API-token reads require `TaskRead`. All taxonomy mutations require a Human actor with Project Administer through the shared `AuthorizationService` Label action policy. Org Owner/Admin inherits project administration within the organization; ordinary Project Member and Org Member cannot mutate labels.

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| GET | `/v1/projects/{pid}/labels` | LabelEndpoints.cs:12 | Human or API token | TaskRead for token | project RLS | project | Read-only; available to Project Members and TaskRead tokens. |
| GET | `/v1/projects/{pid}/labels/match` | LabelEndpoints.cs:13 | Human or API token | TaskRead for token | project RLS | project | Read-only path matching. |
| POST | `/v1/projects/{pid}/labels/{lid}/paths` | LabelEndpoints.cs:14 | Human-only | — | `Label/Update` + Project Administer | project | Application handler rechecks actor and project scope. |

### 4.10 Reports (`ReportEndpoints.cs`)

All report routes are Human-only. The Application handlers still enforce the resource-level project/task permission; authentication at the HTTP route is not treated as sufficient by itself.

| Method | Route | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|
| POST | `/v1/projects/{pid}/reports` | Human-only | — | Human identity plus `Report/Create` | project | Generates a snapshot of project task and milestone state. Creator attribution is taken from the authenticated actor, not request data. |
| GET | `/v1/projects/{pid}/reports` | Human-only | — | `Report/Read` | project | Non-members are denied by the handler; PR #323 maps that denial to HTTP 403 and adds an HTTP integration regression test. |
| GET | `/v1/projects/{pid}/reports/{rid}` | Human-only | — | `Report/Read` | project/report | The report query is constrained by both ProjectId and ReportId. |
| GET | `/v1/reports/context-cost/{tid}` | Human-only | — | Resolves task, then requires `Task/Read` | task/project | Returns paired EvalRun context-cost data; no report-wide token capability is granted. |

### 4.11 Chat (`ChatEndpoints.cs`)

Human chat/session routes use `RequireHuman()`. Every human session list, read and mutation is additionally scoped in Application to `ChatSession.DeviceId → DaemonDevice.UserId` for the authenticated caller. Project membership does not grant visibility into another member's private provider conversation. Device ingestion routes use `RequireDevice()`; callbacks are bound to the exact session/device pair and, when a ProjectId is already resolved in the request tenant context, to that exact project as well.

| Method | Route | Source | Actor | Cap | Handler / route check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| GET | `/v1/chat/sessions` | ChatEndpoints.cs:22 | Human | — | `RequireHuman` | user | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions` | ChatEndpoints.cs:23 | Human | — | `RequireHuman` | user | |
| GET | `/v1/chat/sessions/{id:guid}` | ChatEndpoints.cs:24 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| PATCH | `/v1/chat/sessions/{id:guid}` | ChatEndpoints.cs:25 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions/{id:guid}/archive` | ChatEndpoints.cs:26 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| GET | `/v1/chat/sessions/{id:guid}/parts` | ChatEndpoints.cs:27 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| GET | `/v1/chat/sessions/{id:guid}/events` | ChatEndpoints.cs:28 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions/{id:guid}/prompt` | ChatEndpoints.cs:29 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions/{id:guid}/abort` | ChatEndpoints.cs:30 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions/{id:guid}/agent` | ChatEndpoints.cs:31 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions/{id:guid}/forms/{formId}/reply` | ChatEndpoints.cs:32 | Human | — | `RequireHuman` | session | Application requires the session's workstation owner to match the authenticated UserId. |
| POST | `/v1/chat/sessions/{id:guid}/parts` | ChatEndpoints.cs:33 | Device | — | `RequireDevice` | session | AppendChatPart additionally requires the exact active-tenant project row lock (`DeletedAtUtc == null` and owning `Org.LifecycleStatus == Active`) before mutating session state (PR #555). |
| POST | `/v1/chat/sessions/{id:guid}/idle` | ChatEndpoints.cs:34 | Device | — | `RequireDevice` | session | MarkChatIdle additionally requires the exact active-tenant project row lock before mutating session state (PR #555). |
| POST | `/v1/chat/sessions/{id:guid}/usage` | ChatEndpoints.cs:35 | Device | — | `RequireDevice` | session | ReportChatUsage additionally requires the exact active-tenant project row lock before storing usage totals (PR #555). |

### 4.12 Devices (`DeviceEndpoints.cs`)

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/devices` | DeviceEndpoints.cs:15 | Human-only | — | `UserId is null → 401` (:41) | user | |
| GET | `/v1/devices` | DeviceEndpoints.cs:16 | Human-only | — | `UserId is null → 401` (:52) | user | |
| DELETE | `/v1/devices/{id}` | DeviceEndpoints.cs:17 | Human-only | — | `UserId is null → 401` (:62) | user | |
| POST | `/v1/devices/me/heartbeat` | DeviceEndpoints.cs:18 | Device | — | `RequireDevice`; `DeviceId is null → 401` (:72) | device | |
| GET | `/v1/devices/me/commands` | DeviceEndpoints.cs:19 | Device | — | `RequireDevice`; `DeviceId is null → 401` (:83) | device | |
| POST | `/v1/commands/{id}/complete` | DeviceEndpoints.cs:20 | Device | — | `RequireDevice`; `DeviceId is null → 401` (:95) | command | |
| POST | `/v1/devices/{id}/commands` | DeviceEndpoints.cs:21 | Human-only | — | `UserId is null → 401` **and `IsDevice → 401`** (:106) | command | |
| GET | `/v1/commands/{id}` | DeviceEndpoints.cs:22 | Human-only | — | `UserId is null → 401` (:121) | command | |
| GET | `/v1/projects/{projectId}/runtimes` | DeviceEndpoints.cs:34 | Human-only | — | `ProjectRuntime/Read`: Project Member or inherited Org Owner/Admin; returns device name/status only | exact projectId | Device actor rejected by route filter. |
| GET | `/v1/projects/{projectId}/runtimes/{id}/diagnostics` | DeviceEndpoints.cs:35 | Human-only | — | Runtime must match both route projectId and runtimeId; `ProjectRuntime/Read` plus device-owner or `Project/Administer` for LocalRoot | exact projectId + runtime | Ordinary Project Member cannot read another user's local path. |
| POST | `/v1/projects/{projectId}/runtimes` | DeviceEndpoints.cs:36 | Human-only | — | `ProjectRuntime/Read` and device `UserId == actor.UserId`; Project/Org Owner/Admin can manage bindings but cannot attach another user's device | exact projectId + caller-owned device | Project Member may attach their own workstation. |
| DELETE | `/v1/projects/{projectId}/runtimes/{id}` | DeviceEndpoints.cs:37 | Human-only | — | Exact project/runtime pair; exact device owner path is resolved without exposing project data; other callers require `ProjectRuntime/Read` plus device-owner or `Project/Administer` | exact projectId + runtime | PR #330: owner-only revocation remains available after project access is lost; detach is serialized with harness-token issuance. |
| GET | `/v1/devices/me/llamaswap-config` | DeviceEndpoints.cs:26 | Device | — | `RequireDevice`; `DeviceId is null → 401` (:174) | device | |
| GET | `/v1/devices/me/provider-connections` | DeviceEndpoints.cs:27 | Device | — | `RequireDevice`; `DeviceId is null → 401` (:164) | device | |

### 4.13 Model backends (`ModelEndpoints.cs`)

All model routes are Human-only at the API boundary. Personal backend registry operations are account-owned. Project role binding and proxy reload/unload have additional project authorization.

| Method | Route | Actor | Cap | Application / handler check | Scope | Notes |
|---|---|---|---|---|---|---|
| GET | `/v1/models` | Human-only | — | UserId; own model registry | user | |
| POST | `/v1/models` | Human-only | — | UserId; upsert own backend | user | |
| DELETE | `/v1/models/{id}` | Human-only | — | UserId; delete own unbound backend | user | |
| POST | `/v1/models/bind` | Human-only | — | `Pipeline/Update` / Project Administer | project | The route is Human-only; do not describe it as an API-token TaskWrite route. |
| DELETE | `/v1/models/bind/{role}` | Human-only | — | `Pipeline/Update` / Project Administer | project | |
| GET | `/v1/models/proxy/status` | Human-only | — | `GetProxyStatusHandler` consumes ambient tenant scope plus optional `deviceId` query. `TenantIsolationMiddleware` validates the selected ProjectId; `DeviceLlamaSwapProxy` accepts the requested device only when an online `ProjectRuntime` row binds it to that exact project. Without `deviceId`, it selects only when exactly one attached runtime is online; multiple online runtimes return an explicit-selection message. | selected project + optional attached `deviceId` | No project scope, unattached/offline device or ambiguous no-target request returns unavailable without device/host details. The handler itself is actorless, so calls outside a bound project fail closed. |
| POST | `/v1/models/proxy/reload` | Human-only | — | `ModelProjectScope.CanAdministerProxyAsync` → Project/Administer; optional `deviceId` must resolve to an online `ProjectRuntime` in the exact project; queued with exact ProjectId, project-row lock and runtime re-resolution | selected project + optional attached `deviceId` | Without `deviceId`, proceeds only with exactly one online attached runtime; multiple candidates fail closed. Pending command is included in runtime detach/revocation cancellation. |
| POST | `/v1/models/proxy/unload` | Human-only | — | `ModelProjectScope.CanAdministerProxyAsync` → Project/Administer; optional `deviceId` must resolve to an online `ProjectRuntime` in the exact project; queued with exact ProjectId, project-row lock and runtime re-resolution | selected project + optional attached `deviceId` | Without `deviceId`, proceeds only with exactly one online attached runtime; multiple candidates fail closed. Pending command is included in runtime detach/revocation cancellation. |

### 4.14 Eval (`EvalEndpoints.cs`)

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/projects/{projectId}/evals/pair` | EvalEndpoints.cs:11 | Human-only | — | `RequireHuman`; `EvalPairHandler` requires a Human `ActorContext` with UserId and `EvalRun/Create` authorization (ProjectMember or inherited Org Owner/Admin) before task lookup; device ownership and runtime readiness are checked before enqueue | project | Human-only paired evaluation; ordinary Org Members without ProjectMember and API tokens are denied. |

### 4.15 Orgs (`OrgEndpoints.cs`)

All routes require a Human actor. Organization data is then scoped by the explicit route OrgId and the shared authorization policy; EF query filters and PostgreSQL RLS remain additional isolation layers.

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/orgs` | OrgEndpoints.cs | Human | — | `CreateOrgHandler` requires a persisted user; denied in invite-only SaaS mode because organization provisioning is operator-managed during alpha | global + new Org | No customer self-provisioning in deployed invite-only mode. |
| PUT | `/v1/orgs/{orgId}` | OrgEndpoints.cs | Human | — | `Org/Administer` | Org | Org Owner/Admin only; explicit OrgId tenant binding. |
| GET | `/v1/orgs/{orgId}` | OrgEndpoints.cs | Human | — | `Org/Read` | Org | Any member of the requested active Org. |
| GET | `/v1/orgs` | OrgEndpoints.cs | Human | — | UserId required; normal users use a narrow unscoped discovery query that derives distinct OrgIds only from exact OrgMember rows for the authenticated UserId, then selects active Orgs by those ids; System Admin uses the verified operator path | User's memberships / operator | No project rows are returned and normal users cannot enumerate other customers' organizations. A member without ProjectMember can discover only their organization profile. |
| GET | `/v1/orgs/administrable` | OrgEndpoints.cs | Human | — | `ListAdministrableOrgsHandler`: exact authenticated UserId → distinct OrgMember Owner/Admin OrgIds; System Admin uses the explicit operator path | administrable active Orgs | Returns only active organizations where the caller is Owner/Admin (or System Admin); ordinary Org Members are excluded. This is a bounded discovery read used by the existing-project creation wizard, not a general Org roster or project-list endpoint. |
| GET | `/v1/orgs/{orgId}/members` | OrgEndpoints.cs | Human | — | `OrgMember/Read` → `Org/Administer` | Org | Owner/Admin only; Login/Email roster is not available to ordinary Org Members. |
| PUT | `/v1/orgs/{orgId}/members/{userId}/role` | OrgEndpoints.cs | Human | — | `OrgMember/Update`; any change to/from Owner additionally requires `CanAddOrgMemberAsync(Owner)` | Org | Admin may change Member/Admin roles; only Owner may grant/demote another Owner; disabled users cannot become Owner; last active Owner cannot be demoted. |
| DELETE | `/v1/orgs/{orgId}/members/{userId}` | OrgEndpoints.cs | Human | — | `OrgMember/Delete` for manager removal; an actor may also leave their own Org | Org | Owner/Admin may remove Member/Admin; removing another Owner requires Owner. Self-leave is allowed unless it removes the last active Owner. Does not cascade separate ProjectMember rows. |
| POST | `/v1/orgs/{orgId}/invites` | OrgEndpoints.cs | Human | — | `CanAddOrgMemberAsync` + active Org + member-capacity checks | Org | Owner/Admin may invite Member/Admin; only Org Owner grants Owner. |
| GET | `/v1/orgs/{orgId}/invites` | OrgEndpoints.cs | Human | — | `Org/Administer` | Org | Owner/Admin only. |
| DELETE | `/v1/orgs/{orgId}/invites/{inviteId}` | OrgEndpoints.cs | Human | — | `Org/Administer` | Org | Owner/Admin only; pending invitations only. |
| GET | `/v1/orgs/{orgId}/export.zip` | OrgEndpoints.cs | Human | — | Owner/Admin export service check; active Org required | Org | `no-store`, rate-limited archive export. |

### 4.16 Work (`WorkEndpoints.cs`)

| Method | Route | Actor | Cap | Application / handler check | Scope | Notes |
|---|---|---|---|---|---|---|
| POST | `/v1/work/finish_work` | Human or ApiToken | TaskWrite | `Work/Execute` before and after acquiring the project lock | task/project | The server-resolved ActorContext is used; request body cannot choose the caller. Token access is project-bound. Internal Worker access uses the separate WorkerToken path. |

### 4.17 Proposals (`ProposalEndpoints.cs`)

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/projects/{projectId}/proposals` | ProposalEndpoints.cs | Any-auth | ContextRead | Human: project membership; token: project-bound ContextRead plus live Actor claims/profile grant | project | RepoPatch additionally requires the built-in docs-writer Actor profile and its documentation-only path grant. |
| GET | `/v1/projects/{projectId}/proposals` | ProposalEndpoints.cs | Human-only | — | project membership / inherited org Owner/Admin / system admin | project | Lists proposals visible in the project; API tokens and devices are blocked. |
| GET | `/v1/projects/{projectId}/proposals/mine` | ProposalEndpoints.cs | API token only | ContextRead | Project-bound token plus matching live Actor task/subtask/session and profile grant | task / subtask / session | Returns only the current token's proposals for its active Actor session. |
| POST | `/v1/projects/{projectId}/proposals/{proposalId}/accept` | ProposalEndpoints.cs | Human-only | — | project membership; Decision, Constraint, Milestone and ContextSection Delete additionally require Project Administer (project/org Owner/Admin or system admin) | project | Shared `ProposalReviewPolicy` drives both Application authorization and Inbox action visibility. RepoPatch acceptance queues ApplyProposalPatch; workstation revalidates local paths and hashes. |
| POST | `/v1/projects/{projectId}/proposals/{proposalId}/reject` | ProposalEndpoints.cs | Human-only | — | project membership; Decision, Constraint, Milestone and ContextSection Delete additionally require Project Administer | project | The Inbox hides Accept/Reject for these governance proposals from Members and shows an explicit Owner/Admin hint. Only Pending proposals can be rejected. |
| POST | `/v1/projects/{projectId}/proposals/{proposalId}/withdraw` | ProposalEndpoints.cs | Human or ApiToken | ContextRead | Original Human author with project access, or same project-bound token + original live Actor task/subtask/session | project / Actor session | Only the original author may withdraw its own Pending proposal. |
| GET | `/v1/projects/{projectId}/proposal-policies` | ProposalEndpoints.cs | Human-only | — | project membership / inherited org Owner/Admin / system admin | project | Members may inspect the policy matrix. |
| PUT | `/v1/projects/{projectId}/proposal-policies` | ProposalEndpoints.cs | Human-only | — | Project Administer; project/org Owner/Admin or system admin; optimistic policy revision | project | Auto is supported only for RepoPatch Update and still requires the documentation profile's explicit Auto setting. |

**Project Knowledge lifecycle boundary:** Human Project Knowledge reads/writes use the active project-scoped authorization path. Actor proposal/context submissions, own-proposal listing and withdrawal require the exact project-bound `ContextRead` capability plus the applicable live, pinned Actor session/profile/MCP grant. Content revision history remains readable by Human project members. A project-bound non-Actor token may read ProjectDescription, a currently Reviewed ContextSection, Decision and Constraint history with `ContextRead`; the handler applies the matching resource policy and checks that the current target remains readable. NeedsReview/deleted ContextSections and Milestone history are not exposed to tokens. TaskDescription remains on its dedicated TaskRead route. These reads still pass through `AuthorizationService` to enforce Project/Organization lifecycle without inventing an Actor-session requirement. All of these paths reject a soft-deleted Project and a Suspended/Closed owning Organization before reading or writing content. Application handlers delegate to `AuthorizationService`; membership-only checks and tenant query filters are not substitutes for the handler-level lifecycle gate. Human Accept/Reject/Withdraw actions authorize `Project/Read` before resolving the proposal id, so non-members cannot distinguish an existing proposal from a missing one. Decision Accept/Deprecate/Supersede handlers receive the route `projectId`, authorize Project Administer before lookup, and bind both the Decision and replacement id to that exact project. Proposal policy writes likewise authorize before loading the Project policy row. Constraint Activate/Reject likewise receive the route `projectId`, authorize Project Administer before lookup, and query only the matching project/constraint pair.

**Supported proposal operation pairs:** Update applies to the revisioned content targets and RepoPatch. Create is supported only for a new Milestone: MCP omits targetId, uses BaseRevision 0, and the server reserves the actual target ID before persisting the proposal. Delete is supported only for ContextSection, Milestone, Decision and Constraint. ContextSection/Milestone are physically removed after an immutable deletion snapshot is appended; Decision transitions to Deprecated and Constraint to Rejected. Decision/Constraint review still requires Project Administer. New Decision/Constraint records and new ContextSection drafts continue to use their existing Proposed/NeedsReview paths. RepoPatch is Update-only. Create/Delete are always Manual; Auto remains RepoPatch Update-only.

Deleted ContextSection/Milestone targets are listed through the project-scoped human-only history query. ContextSection restore requires project membership; Milestone restore additionally requires Project/Administer, consistent with the Owner/Admin-only milestone mutation contract. Both require the expected target kind/ID and the latest target revision to be the matching tombstone, and recreate the same target ID from the previous immutable snapshot as a new revision. Decision/Constraint history restore also requires Project/Administer, appends a new revision and restores the historical lifecycle status. API tokens and devices cannot inspect or restore deleted content.
The generic `GET /v1/projects/{projectId}/content-versions` route also performs Application-level scope checks: Human callers must be project members or inherited Owner/Admin. Non-human callers must be bound to the exact route project and hold the matching capability; ContextRead history is limited to ProjectDescription, existing Reviewed ContextSection, Decision and Constraint targets, while Milestone history remains Human-only. ContextSection histories for NeedsReview or deleted targets return NotFound; Decision/Constraint targets must still exist. ProjectDescription targetId must equal the route ProjectId. TaskDescription is excluded from this generic route and must use the dedicated TaskRead-scoped history read route, which verifies the current task belongs to the exact project. Task restore is Human-only at both route and handler, despite TaskWrite being available for other task mutations. The route middleware and RLS remain additional isolation layers, not substitutes for the handler check.

> ApplyProposalPatch is a workstation command, not an HTTP endpoint. It is never available through generic device-command enqueue and is created only by a human acceptance or the explicitly enabled RepoPatch Auto policy.

---

## 5. Reconciled findings and remaining review points

The initial endpoint inventory contained findings that were valid against an older implementation but are no longer true on the 2026-12-05 `main`. The current-source checks above supersede those older statements:

- `GET /v1/tasks/{tid}` is Human or TaskRead-token at the route and the handler checks `Task/Read`.
- Task mutations and sub-operations have route capability/type filters where applicable and Application-level `Task` / `TaskStep` checks. Step creation is available to Project Members; step update/delete are not.
- Model routes are Human-only. Proxy reload/unload additionally require Project/Administer; role bind/unbind are also manager-authorized.
- `POST /v1/projects` is Human-only and `CreateProjectHandler` requires Org Owner/Admin or System Admin plus project entitlement. `POST /v1/orgs` is Human-only and denied in InviteOnly Alpha.
- `finish_work` requires Human or TaskWrite token at the route and checks `Work/Execute` before and after the project lock.

The following points remain open for explicit verification; they are not yet confirmed authorization defects:

1. **Project metadata read scope — closed by the current handler-level guard.** `GetProjectHandler` calls `AuthorizationService.CanAsync(Project, Read)` for the exact requested ProjectId before reading the project row. A failed membership/scope check returns NotFound. The HTTP tenant selection is an additional boundary, not the sole read check; `ReviewCheckCommand` is redacted unless Project/Administer.
2. **Model proxy status/control device selection — closed by the current runtime-consent hardening PR.** API tenant middleware (and Web TenantContext binding) supplies a validated exact project scope. `DeviceLlamaSwapProxy` now reads only an online device referenced by that project's ProjectRuntime; membership alone is not consent. Reload/Unload are ProjectRuntime-scoped commands queued with ProjectId under the project mutation lock, so detach/revocation serializes with enqueue and cancels pending commands. Regression tests cover no binding, offline attached runtime with another member device online, and inherited Org Admin ownership.
3. **Workspace seat accounting — shared Org/Project Team metering implemented in PR #396 (8 Dec 2026).** Direct ProjectMember addition, Project invite reservation/acceptance and Org invite flows use the shared `OrgMemberCapacity` evaluator and organization capacity lock. Active users are deduplicated across OrgMember/ProjectMember access; pending Org/Project invitations are deduplicated by normalized email. Accepting a Project invite creates only ProjectMember, not OrgMember, and consumes the existing reservation atomically. The separate Personal workspace lifecycle, self-service onboarding, payer/payment-method ownership and provider-backed billing remain open product/commercial work.

### GitSync route

`POST /v1/projects/{projectId}/git-sync` and `GET /v1/projects/{projectId}/git-sync/{commandId}` — `RequireHuman`; both handlers require a human actor with project `Administer` permission (Owner/Admin membership or system admin). The POST queues the command to an attached online workstation; the GET reads only a GitSync command bound to that same project. API tokens, devices, workers, and ordinary project non-members are rejected; system administrators retain the explicit bypass. Neither human-facing response discloses the workstation's local filesystem path. Both routes appear in the generated route-policy inventory.

## 6. Route inventory cross-check

The route inventory is generated from the mapped `EndpointDataSource`, rather than maintained as an independent route count. This catches routes added after the manual resource-level review above and reports each HTTP method, route template, and route actor policy. The generated inventory is exercised by `EndpointAuthorizationInventoryTests`; any `/v1` route without explicit anonymous, authenticated, or typed actor metadata fails the test.

The resource-group rollup and handler-level findings in §§3–5 remain a separate authorization review: route metadata does not establish project membership, resource ownership, tenant scope, or authorization performed inside Application handlers.

The companion Blazor customer/operator page-route inventory is recorded in [customer-control-page-route-matrix-2026-12-13.md](../docs/customer-control-page-route-matrix-2026-12-13.md). It documents each Razor route's page authentication, shell/host boundary and the known resource/operator gate; it does not replace the per-handler checks in this matrix.

## 6.e Generated route-policy inventory

The route-level matrix can be generated from the mapped API endpoints with `EndpointAuthorizationInventory.Create(EndpointDataSource)` and rendered with `EndpointAuthorizationInventory.ToMarkdown(...)`. The inventory records method, route template, and the declared route policy (`Anonymous`, `Authenticated`, typed actor, and optional capability). `RequireHuman`, `RequireDevice`, `RequireApiToken`, and `RequireHumanOrApiToken` emit typed metadata; routes with neither `AllowAnonymous`, authorization metadata, nor typed actor metadata are marked `UNCLASSIFIED`. `EndpointAuthorizationInventoryTests` asserts that every mapped `/v1` route is classified and checks representative human/device/anonymous routes. This is the mechanical route inventory; the resource-specific handler checks and the `REVIEW REQUIRED` findings in §3–§5 remain a separate manual authorization review.

---

## 7. TARGET STATE (stub)

*Empty by design. H1.1 records current behavior only. Each `REVIEW REQUIRED` item above will receive its target decision in the relevant H1.2+ work item.*
