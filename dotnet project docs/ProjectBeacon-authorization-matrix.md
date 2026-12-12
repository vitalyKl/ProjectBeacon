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
   - `actor.UserId is null → 401`: still present on `RequireHumanOrApiToken` routes where a concrete creator identity is needed (e.g. `finish_work`, model registry).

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
| **Project (meta)** | read = Human + `Project/Read` | create = Human + Org/Administer + project entitlement | update = Human + Project/Administer | delete = Human + current Project/Administer implementation | — | members/invites/tokens = H-manage | Project discovery is limited to direct ProjectMembers and inherited Org Owner/Admin. `GetProjectHandler` enforces exact `Project/Read` before reading metadata and redacts `ReviewCheckCommand` unless Project/Administer. Creation is not open to every human. Deletion remains physical when no Release exists and conflicts when Release history exists; approved 30-day owner-only lifecycle is not implemented. |
| **Org (meta)** | read = Human Org member | create = Human, disabled in InviteOnly Alpha | update = Human + Org/Administer | — | — | invites = H-manage | `CreateOrgHandler` provisions the initial Owner only when InviteOnly is disabled; deployed Alpha provisioning remains operator-managed. Update requires Org Owner/Admin. Ordinary Org Members do not receive project visibility from Org membership alone. |
| **Project membership** | list = H-manage | add = H-manage | role change = H-manage (Owner transition = Owner) | remove = H-manage | — | — | Human-only. Roster Read and Member/Admin role changes require Project/Administer (project or inherited org Owner/Admin); any change to/from Owner additionally requires a Project/Org Owner or system admin. The last Owner cannot be demoted. |
| **Api tokens** | list/get = H-manage | create = H-manage | — | revoke = H-manage | — | — | Human-only (ApiToken forbidden in handler) |
| **Invites** | list = H | create = H-manage | — | revoke = H-manage | — | — | Human-only |
| **Task (core CRUD)** | list/get = Human / T(TaskRead) | create = Human / T(TaskWrite) | update = Human / T(TaskWrite) | delete = Human | — | — | API filters enforce actor type/capability; Application handlers additionally check `Task/Read`, `Task/Create`, `Task/Update` or `Task/Delete`. Project Members can read/create/update tasks; task deletion is restricted by Project Administer. Token access is project-bound. |

The Blazor `/delivery` overview is backed by `GetDeliveryOverviewHandler` (no HTTP mutation or executor route). It requires a verified `ActorContext` with `Task/Read` for the exact project, applies the same project-scoped EF/RLS filters, and caps the read model at 100 delivery-relevant tasks and 100 recent Candidate snapshots. It exposes separate truncation flags for both caps. Candidate evidence is projected only for the exact Release.CandidateId/ReleaseCandidateSnapshot pair; raw immutable snapshot JSON is never returned.
| **Task (status/claim/substage/deps/review/steps/comments)** | steps = Human / T(TaskRead) | status/claim/substage/deps/review-notes = Human / T(TaskWrite); comments = Human | steps = Human / T(TaskWrite) | step toggle/delete = Human | — | — | Application handlers enforce `Task/Update`, `Task/Create` and `TaskStep/Read/Create/Update/Delete`. Project Members may create TaskSteps; TaskStep Update/Delete are Project Administer-only. Comments are Human-only at the route and require Task/Create. |
| **Pipeline** | read = Human / T(TaskRead) | start, subtask and review drive = Human / T(SessionDrive) | session launch/result/review drive = Human / T(SessionDrive) | cancel/restart = Human / T(SessionDrive) | verdict = Human Project/Org Owner/Admin or exact task/session-pinned T(Review); final approve = Human Project/Org Owner/Admin | force-close = Human or T(Admin), with privileged handler policy | Ordinary Project Members may read and drive task pipeline operations but cannot submit human Approve/Reopen verdicts or final approval. General SessionDrive tokens cannot submit verdicts. No persisted human reviewer assignment exists yet. |
| **Context / brief** | Human project member or inherited Org Owner/Admin; bound T(ContextRead) | Human Native upsert is immediately Reviewed; Actor drafts/imported files remain NeedsReview pending Human approval | Human member edits reviewed content; Actor may revise only its own NeedsReview draft | Context node delete = Project/Administer | Compile/export = ContextRead; task-scoped compile additionally requires TaskRead for task title/description (PR #323) | Constraint activate/reject and Decision/Constraint history restore = Project/Administer | PR #323 (merged) validates Project/Repo/Path/Task locators, same-org Repo and same-project Task ownership, scope selection/precedence and effective SourceNodeIds. Compile and non-human list/get expose Reviewed sections only; Human reviewers retain NeedsReview visibility. Shared export selector is PR #331. No composite TaskId FK yet; native Context UI remains Project-only. |
| **Decisions** | Human project member or inherited Org Owner/Admin; bound T(ContextRead) | Human member creates Proposed decision; live task-bound Actor may submit a proposal | Accept/deprecate/supersede = Human Project/Org Owner/Admin | — | — | Project/Org Owner/Admin | Reads are project-bound for tokens. Supersede requires a replacement in the same project; restoring Decision history is Owner/Admin-only. |
| **Milestones** | list/get = Human project member or inherited org Owner/Admin | create/update/close/reopen/delete = same membership gate | — | — | — | `RequireHuman` plus explicit project membership in all handlers; project-scoped reads verify the URL ProjectId |
| **Labels** | list/match = Human or TaskRead token (project scope) | create = H-manage | update/path/delete = H-manage | — | — | — | Application handlers require `Label + Create/Update/Delete` (Project Administer); reads remain project-scoped and token reads require `TaskRead` |
| **Reports** | Human project member or inherited Org Owner/Admin (HTTP routes are Human-only) | Human project member generates snapshot | — | — | Context-cost report = Human + Task/Read on resolved task | — | Report handlers authorize Report/Read or Report/Create; PR #323 preserves the list endpoint's Forbidden result as HTTP 403. |
| **Chat** | sessions/parts = H | session = H | prompt/abort = H | — | append-part/idle/usage = **D** (`RequireDevice`) | — | Human for drive; device-only stream ingestion routes are explicitly marked `RequireDevice` |
| **Device (registration)** | list = H | create = H | — | revoke = H | — | — | Human-only |
| **Device (commands/runtimes)** | Runtime summary = Human `ProjectRuntime/Read` (Project Member or inherited Org Owner/Admin); diagnostics adds LocalRoot only for device owner or Project/Org Owner/Admin | attach = Human `ProjectRuntime/Read` + device must belong to caller | — | exact device owner may detach their own binding without `ProjectRuntime/Read`; other callers require `ProjectRuntime/Read` plus `Project/Administer` | heartbeat/claim/complete/config = **D** | — | PR #330 (merged) revokes bindings when project/org membership changes remove all effective access, preserving direct membership, inherited Org Owner/Admin and System Administrator access. Pending runtime commands run normal failure completion effects; harness tokens for Pending/Running are revoked. Running processes remain active; no generic stop/ack handshake exists. LocalRoot is not exposed to ordinary Project Members |
| **Model backends** | personal registry = Human (own account); proxy status = Human-only route, handler returns proxy status without actor/project scope | personal backend upsert = Human (own account) | role binding/unbinding = Human + Project/Administer | personal backend delete = Human (own account; only when unbound) | proxy reload/unload = Human + Project/Administer | — | Personal backend/template configuration remains account-owned. Reload/unload are checked by `ModelProjectScope.CanAdministerProxyAsync`; proxy status has no project/user authorization in its handler and needs a separate tenancy/isolation review. |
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
| POST | `/v1/auth/bootstrap` | AuthEndpoints.cs:20 | Anon | — | break-glass admin token | global | `REVIEW REQUIRED`: break-glass; gated by `BOOTSTRAP_ADMIN_TOKEN`, rate-limited |
| POST | `/v1/auth/recover-admin` | AuthEndpoints.cs:21 | Anon | — | break-glass admin token | global | `REVIEW REQUIRED`: break-glass recovery path |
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
| POST | `/v1/projects` | ProjectEndpoints.cs | Human-only | — | `CreateProjectHandler`: Org/Administer, project entitlement and persisted user; creator becomes Project Owner | org → project | Not open to every authenticated user. |
| PUT | `/v1/projects/{projectId}` | ProjectEndpoints.cs | Human-only | — | `Project/Administer` | project | Rename and description. |
| DELETE | `/v1/projects/{projectId}` | ProjectEndpoints.cs | Human-only | — | `DeleteProjectHandler` + `ProjectLifecycleAuthorization`: Organization Owner or System Admin only | project | Soft-deletes into Trash for 30 calendar days, then Worker purges Beacon-side data. Pending workstation commands and active Pipeline/Chat sessions block deletion. Project/Org Admin are not lifecycle authorities. Local worktrees and user-owned devices are never deleted. |
| GET | `/v1/projects/{projectId}` | ProjectEndpoints.cs | Human-only | — | `GetProjectHandler`: exact `Project/Read`; `ReviewCheckCommand` is returned only to Project/Administer | project | Handler independently authorizes the target project; route tenant selection is an additional boundary, not the sole read check. |
| GET | `/v1/orgs/{orgId}/projects` | ProjectEndpoints.cs | Human-only | — | `ListProjectsHandler`: direct ProjectMember or inherited Org Owner/Admin, with requested OrgId filter | org | Ordinary Org Members do not discover projects through Org membership alone. |
| GET | `/v1/projects` | ProjectEndpoints.cs | Human-only | — | `ListProjectsHandler`: direct ProjectMember or inherited Org Owner/Admin; System Admin uses explicit operator path | tenant | Not a general unfiltered project list. |
| POST | `/v1/projects/{projectId}/members` | ProjectEndpoints.cs | Human-only | — | `AddProjectMemberHandler`: manager/Owner grant checks, duplicate guard, shared workspace seat evaluator and organization transaction lock | project | Distinct active OrgMember/ProjectMember users share the `members` cap; a user reached through several projects consumes one seat. |
| DELETE | `/v1/projects/{projectId}/members/{userId}` | ProjectEndpoints.cs | Human-only | — | `RemoveProjectMemberHandler`: ProjectMember/Delete and Owner-transition rules; `ProjectRuntimeAccessRevocation` rechecks effective access | project | When the removed user loses their last effective project access, exact runtime bindings are detached and pending project commands/harness credentials are revoked. Local worktrees and device ownership remain intact. |
| GET | `/v1/projects/{projectId}/members` | ProjectEndpoints.cs | Human-only | — | `ProjectMember/Read` → Project/Administer | project | Ordinary Project Members receive Forbidden; roster is limited to Project/Org Owner/Admin. |
| POST | `/v1/projects/{projectId}/invites` | ProjectEndpoints.cs | Human-only | — | Project/Org manager and Owner-grant checks; shared workspace seat evaluator and organization transaction lock | project | Distinct pending Org/Project invitation emails reserve one seat; accepting a Project invite creates only ProjectMember and does not accept a separate Org invite. |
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
| GET | `/v1/projects/{pid}/context/export/agents-md` | Human or ApiToken | ContextRead for token | `Context/Read` | project/repo/path | Merged PR #331 extracts the shared selector used by CompileBrief and export: Repo export includes Project fallback; Path export includes Repo + matching ancestors; Task and NeedsReview scopes are excluded; same-org Repo binding is validated. |
| POST | `/v1/projects/{pid}/context/compile` | Human or ApiToken | ContextRead for token; TaskRead additionally when TaskId is supplied | `Context/Execute` + `Task/Read` for task-scoped output (PR #323) | project/repo/path/task | PR #323 validates locators and target ownership, filters Project/Repo/ancestor-Path/exact-Task with specificity precedence, stores effective provenance, gates capsule flags and rejects unsupported handoff. Only Reviewed sections enter the brief. PR #328 (merged) forwards MCP scope/budget and enforces pipeline task pinning. |
| GET | `/v1/projects/{pid}/constraints` | Human or ApiToken | ContextRead for token | `Constraint/Read` | project | Token access is bound to the project. |
| GET | `/v1/projects/{pid}/constraints/{cid}` | Human or ApiToken | ContextRead for token | `Constraint/Read`; target resolved by exact ProjectId + ConstraintId | project/constraint | Token access is bound to the project. |
| GET | `/v1/projects/{pid}/content-versions` | Human or ApiToken | ContextRead for token | `Context/Read`; TaskDescription history is explicitly denied to ContextRead-only tokens | project/target | A dedicated task-history route uses TaskRead. |
| POST | `/v1/projects/{pid}/content-versions/{vid}/restore` | Human-only | — | Project membership; Decision/Constraint history additionally requires `Project/Administer` | project/target | Revision-checked restore; release guards apply to Task and Milestone targets. |
| POST | `/v1/projects/{pid}/constraints` | Human-only | — | `Constraint/Create` | project | Creates a Proposed constraint; normal Project Members may propose. |
| POST | `/v1/projects/{pid}/constraints/propose` | Human or ApiToken | SessionDrive for token | Additional `PipelineRole.Actor`; proposal write authorization | project/task | Actor proposal path is task-bound and idempotent for a duplicate Proposed constraint. |
| POST | `/v1/projects/{pid}/constraints/{cid}/activate` | Human-only | — | `Project/Administer` | project/constraint | Governance transition is restricted to project or inherited organization Owner/Admin. |
| POST | `/v1/projects/{pid}/constraints/{cid}/reject` | Human-only | — | `Project/Administer` | project/constraint | Governance transition is restricted to project or inherited organization Owner/Admin. |

### 4.7 Decisions (`DecisionEndpoints.cs`)

Reads are project-scoped and support Human actors plus ApiTokens carrying `ContextRead`. Proposal creation is available to project members and to the live task-bound Actor role. Governance transitions remain Human Owner/Admin operations.

| Method | Route | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|
| POST | `/v1/projects/{pid}/decisions` | Human-only | — | `ProposalProjectAuthorization.CanSubmitAsync` | project | Creates a Proposed decision; membership is required, but approval is a separate action. |
| POST | `/v1/projects/{pid}/decisions/propose` | Human or ApiToken | ContextRead at route; SessionDrive is not the route cap | Additional `PipelineRole.Actor` check; proposal handler verifies project-bound proposal authorization | project/task | Only a live Actor token may use the token path. |
| GET | `/v1/projects/{pid}/decisions` | Human or ApiToken | ContextRead for token | `Decision/Read` | project | Token must be bound to the requested project. |
| GET | `/v1/projects/{pid}/decisions/{did}` | Human or ApiToken | ContextRead for token | `Decision/Read`; target resolved by exact ProjectId + DecisionId | project/decision | Token must be bound to the requested project. |
| POST | `/v1/projects/{pid}/decisions/{did}/accept` | Human-only | — | `Project/Administer` on the decision's actual owning project | project | Only project or inherited organization Owner/Admin. |
| POST | `/v1/projects/{pid}/decisions/{did}/deprecate` | Human-only | — | `Project/Administer` on the decision's actual owning project | project | Only project or inherited organization Owner/Admin. |
| POST | `/v1/projects/{pid}/decisions/{did}/supersede` | Human-only | — | `Project/Administer`; replacement must belong to the same project | project | Domain state transition is validated and persisted as a content revision. |
| POST | `/v1/projects/{pid}/content-versions/{vid}/restore` | Human-only | — | `Project/Administer` when target kind is Decision | project | See §4.6; this restores historical governance state, not just Markdown. |

### 4.8 Milestones (`MilestoneEndpoints.cs`)

**No capability gate, no role gate.**

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/projects/{pid}/milestones` | MilestoneEndpoints.cs:23 | Human-only | — | Human project member or inherited org Owner/Admin; enforced by `CreateMilestoneHandler` | project | Creates initial ContentVersion atomically with the milestone. |
| PUT | `/v1/projects/{pid}/milestones/{mid}` | MilestoneEndpoints.cs:24 | Human-only | — | Human project member or inherited org Owner/Admin; handler also verifies the URL projectId matches the milestone | project | Revision-checked update; appends ContentVersion. |
| PUT | `/v1/milestones/{mid}` | MilestoneEndpoints.cs:25 | Human-only | — | Human project member or inherited org Owner/Admin after resolving the milestone project | project (resolved) | Legacy route; same revision and membership checks as the project-scoped update. |
| DELETE | `/v1/projects/{pid}/milestones/{mid}` | MilestoneEndpoints.cs:26 | Human-only | — | `RequireHuman`; handler checks expected projectId and requires project membership or inherited org Owner/Admin | project | A mismatched projectId returns NotFound without deletion; writes a tombstone ContentVersion and `content.deleted` audit atomically. |
| DELETE | `/v1/milestones/{mid}` | MilestoneEndpoints.cs:27 | Human-only | — | `RequireHuman`; handler resolves the milestone project and requires project membership or inherited org Owner/Admin | project (resolved) | Legacy route; same tombstone, audit and restore semantics as project-scoped delete. |
| GET | `/v1/projects/{pid}/milestones` | MilestoneEndpoints.cs:28 | Human-only | — | Human project member or inherited org Owner/Admin; the handler checks membership before querying across tenant filters | project | Lists only the requested project's milestones. |
| GET | `/v1/projects/{pid}/milestones/{mid}` | MilestoneEndpoints.cs:29 | Human-only | — | Human project member or inherited org Owner/Admin; handler matches route ProjectId and checks membership before returning the row | project | A mismatched project/target pair returns NotFound. |
| GET | `/v1/milestones/{mid}` | MilestoneEndpoints.cs:30 | Human-only | — | Human project member or inherited org Owner/Admin after resolving the target project | project (resolved) | Legacy route; membership is enforced in the handler. |
| POST | `/v1/projects/{pid}/milestones/{mid}/close` | MilestoneEndpoints.cs:31 | Human-only | — | Human project member or inherited org Owner/Admin; handler also verifies the URL projectId matches the milestone | project | Appends a ContentVersion when the state changes; repeated close is idempotent. |
| POST | `/v1/projects/{pid}/milestones/{mid}/reopen` | MilestoneEndpoints.cs:32 | Human-only | — | Human project member or inherited org Owner/Admin; handler also verifies the URL projectId matches the milestone | project | Appends a ContentVersion when the state changes; repeated reopen is idempotent. |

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
| POST | `/v1/chat/sessions/{id:guid}/parts` | ChatEndpoints.cs:33 | Device | — | `RequireDevice` | session | |
| POST | `/v1/chat/sessions/{id:guid}/idle` | ChatEndpoints.cs:34 | Device | — | `RequireDevice` | session | |
| POST | `/v1/chat/sessions/{id:guid}/usage` | ChatEndpoints.cs:35 | Device | — | `RequireDevice` | session | |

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
| POST | `/v1/projects/{projectId}/evals/pair` | EvalEndpoints.cs:11 | Human-only | — | `UserId is null → 401` (:23) | project | human-only (`StartPair`) |

### 4.15 Orgs (`OrgEndpoints.cs`)

All routes require a Human actor. Organization data is then scoped by the explicit route OrgId and the shared authorization policy; EF query filters and PostgreSQL RLS remain additional isolation layers.

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/orgs` | OrgEndpoints.cs | Human | — | `CreateOrgHandler` requires a persisted user; denied in invite-only SaaS mode because organization provisioning is operator-managed during alpha | global + new Org | No customer self-provisioning in deployed invite-only mode. |
| PUT | `/v1/orgs/{orgId}` | OrgEndpoints.cs | Human | — | `Org/Administer` | Org | Org Owner/Admin only; explicit OrgId tenant binding. |
| GET | `/v1/orgs/{orgId}` | OrgEndpoints.cs | Human | — | `Org/Read` | Org | Any member of the requested active Org. |
| GET | `/v1/orgs` | OrgEndpoints.cs | Human | — | UserId required; normal users use a narrow unscoped discovery query that derives distinct OrgIds only from exact OrgMember rows for the authenticated UserId, then selects active Orgs by those ids; System Admin uses the verified operator path | User's memberships / operator | No project rows are returned and normal users cannot enumerate other customers' organizations. A member without ProjectMember can discover only their organization profile. |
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
| POST | `/v1/projects/{projectId}/proposals/{proposalId}/accept` | ProposalEndpoints.cs | Human-only | — | project membership; Decision/Constraint additionally require Project Administer (project/org Owner/Admin or system admin) | project | RepoPatch acceptance queues ApplyProposalPatch; workstation revalidates local paths and hashes. |
| POST | `/v1/projects/{projectId}/proposals/{proposalId}/reject` | ProposalEndpoints.cs | Human-only | — | project membership; Decision/Constraint additionally require Project Administer | project | Only Pending proposals can be rejected. |
| POST | `/v1/projects/{projectId}/proposals/{proposalId}/withdraw` | ProposalEndpoints.cs | Human or ApiToken | ContextRead | Original Human author with project access, or same project-bound token + original live Actor task/subtask/session | project / Actor session | Only the original author may withdraw its own Pending proposal. |
| GET | `/v1/projects/{projectId}/proposal-policies` | ProposalEndpoints.cs | Human-only | — | project membership / inherited org Owner/Admin / system admin | project | Members may inspect the policy matrix. |
| PUT | `/v1/projects/{projectId}/proposal-policies` | ProposalEndpoints.cs | Human-only | — | Project Administer; project/org Owner/Admin or system admin; optimistic policy revision | project | Auto is supported only for RepoPatch Update and still requires the documentation profile's explicit Auto setting. |

**Supported proposal operation pairs:** Update applies to the revisioned content targets and RepoPatch. Create is supported only for a new Milestone: MCP omits targetId, uses BaseRevision 0, and the server reserves the actual target ID before persisting the proposal. Delete is supported only for ContextSection, Milestone, Decision and Constraint. ContextSection/Milestone are physically removed after an immutable deletion snapshot is appended; Decision transitions to Deprecated and Constraint to Rejected. Decision/Constraint review still requires Project Administer. New Decision/Constraint records and new ContextSection drafts continue to use their existing Proposed/NeedsReview paths. RepoPatch is Update-only. Create/Delete are always Manual; Auto remains RepoPatch Update-only.

Deleted ContextSection/Milestone targets are listed through the project-scoped human-only history query. Restore requires project membership, the expected target kind/ID, and the latest target revision to be the matching tombstone; it recreates the same target ID from the previous immutable snapshot as a new revision. Decision/Constraint history restore similarly appends a new revision and restores the historical lifecycle status. API tokens and devices cannot inspect or restore deleted content.
The generic `GET /v1/projects/{projectId}/content-versions` route also performs Application-level scope checks: Human callers must be project members or inherited Owner/Admin; ApiToken callers must be bound to the exact route project and hold ContextRead or Admin. TaskDescription is excluded and must use its dedicated TaskRead-scoped history read route. Task restore is Human-only at both the route and handler, despite TaskWrite being available for other task mutations. The route middleware and RLS remain additional isolation layers, not substitutes for the handler check.

> ApplyProposalPatch is a workstation command, not an HTTP endpoint. It is never available through generic device-command enqueue and is created only by a human acceptance or the explicitly enabled RepoPatch Auto policy.

---



### 4.18 Project policy and lifecycle routes added after the original appendix baseline

| GET | `/v1/orgs/administrable` | OrgEndpoints.cs | Human-only | — | `ListAdministrableOrgsHandler`: authenticated human UserId; exact Org Owner/Admin memberships; System Admin sees active Orgs | user / operator | Returns active Orgs only; ordinary Org Members are not included. Used by the Create Project organization selector. |
| PUT | `/v1/projects/{projectId:guid}/members/{userId:guid}/role` | ProjectEndpoints.cs | Human-only | — | `ChangeProjectMemberRoleHandler`: Member/Admin changes require `Project/Administer`; transitions to/from Owner require Project/Org Owner or System Admin; last active Owner cannot be demoted | project/member | Role transfer is serialized by the project lock and rechecks the target membership. |
| GET | `/v1/tokens/{tokenId:guid}` | ProjectEndpoints.cs | Human-only | — | Resolves token's owning ProjectId, then requires `Project/Administer`; Harness tokens are excluded from user-facing token details | owning project/token | Legacy non-project-scoped alias; metadata only, never returns the raw token secret. |
| DELETE | `/v1/tokens/{tokenId:guid}` | ProjectEndpoints.cs | Human-only | — | Resolves token's owning ProjectId, then requires `Project/Administer`; revocation/deletion is constrained to that project | owning project/token | Legacy alias; does not allow an administrator from another Project to revoke the token. |

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| GET | `/v1/projects/{projectId:guid}/git-policy` | ProjectEndpoints.cs | Human-only | — | Direct ProjectMember or inherited Org Owner/Admin; `GetProjectGitPolicyHandler` checks membership/Project Administer | project | Read-only policy summary; does not return workstation credentials or local paths. |
| PUT | `/v1/projects/{projectId:guid}/git-policy` | ProjectEndpoints.cs | Human-only | — | `Project/Administer`; human Owner/Admin only; revision-checked and audited | project | Changes landing/AutoSync policy; ordinary Project Members cannot update it. |
| GET | `/v1/projects/{projectId:guid}/version-policy` | ProjectEndpoints.cs | Human or ApiToken | TaskRead for token | Human: `Project/Read`; token: project-bound `Task/Read` | project | Returns safe policy/version metadata; release behavior remains feature-gated. |
| PUT | `/v1/projects/{projectId:guid}/version-policy` | ProjectEndpoints.cs | Human-only | — | `Project/Administer`; revision checked under release/project mutation coordination | project | Updates version policy and release-management configuration; not available to ordinary Members or API tokens. |
| POST | `/v1/projects/{projectId:guid}/restore` | ProjectEndpoints.cs | Human-only | — | `ProjectLifecycleAuthorization`: Organization Owner or System Admin; restore before immutable purge deadline | project | Project Owner/Admin and Org Admin do not gain lifecycle authority. Restore does not reactivate revoked tokens or expired invitations. |
| GET | `/v1/orgs/{orgId:guid}/projects/trash` | ProjectEndpoints.cs | Human-only | — | `ListDeletedProjectsHandler`: exact Org Owner or System Admin | Org | Lists soft-deleted projects for one organization; Org Admin and Project roles are insufficient. |
| GET | `/v1/projects/trash` | ProjectEndpoints.cs | Human-only | — | `ListDeletedProjectsHandler`: Organization Owner across owned Orgs or System Admin | user / operator | Aggregated Trash does not enumerate projects outside the caller's owned organizations. |

### 4.19 Extended Pipeline control and local landing routes

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/tasks/{taskId:guid}/pipeline/cancel` | PipelineEndpoints.cs | Human or ApiToken | SessionDrive | `AuthorizationService` checks `ResourceType.Pipeline/AuthAction.Update`; exact task and project mutation gate | task | Cancels current pipeline work; command cancellation and stop acknowledgement remain source-of-truth. |
| POST | `/v1/tasks/{taskId:guid}/pipeline/restart` | PipelineEndpoints.cs | Human or ApiToken | SessionDrive | `AuthorizationService` checks `ResourceType.Pipeline/AuthAction.Update`; task/project lock and current task reread | task | Rejected for Done/Closed tasks or any task with immutable RemoteLandingProof; delivered work continues through follow-up task/hotfix. |
| POST | `/v1/tasks/{taskId:guid}/pipeline/sessions/{sessionId:guid}/cancel` | PipelineEndpoints.cs | Human or ApiToken | SessionDrive | `AuthorizationService` checks `ResourceType.Pipeline/AuthAction.Update`; session must belong to the exact task; command/task state is revalidated under the project gate | task/session | Cannot cancel a session from another task/project. |
| POST | `/v1/tasks/{taskId:guid}/subtasks/{subtaskId:guid}/cancel` | PipelineEndpoints.cs | Human or ApiToken | SessionDrive | `AuthorizationService` checks `ResourceType.Pipeline/AuthAction.Update`; subtask must belong to the exact task | task/subtask | Cancellation is not a general workstation command primitive. |
| POST | `/v1/sessions/{sessionId:guid}/retry` | PipelineEndpoints.cs | Human or ApiToken | SessionDrive | Session/task relationship and retry state validated by `RetryPipelineSessionHandler` | task/session | Creates a new immutable attempt with one-based AttemptNumber and RetryOfSessionId; prior attempt remains history. |
| POST | `/v1/tasks/{taskId:guid}/pipeline/sessions/{sessionId:guid}/forms/{formId}/reply` | PipelineEndpoints.cs | Human-only | — | Direct ProjectMember who owns the non-revoked workstation bound to the exact ProjectRuntime for the waiting session; exact task/session/form and unanswered state | task/session/device | A visible waiting form is not sufficient authority; only the credential-owning workstation user can answer. |
| POST | `/v1/tasks/{taskId:guid}/pipeline/land` | PipelineEndpoints.cs | Human or ApiToken | TaskWrite | Task update/landing policy; exact task-pinned workstation and latest eligible landing ReviewRun | task | Requests a preview only; does not execute the landing. |
| GET | `/v1/tasks/{taskId:guid}/pipeline/land/{attemptId:guid}` | PipelineEndpoints.cs | Human or ApiToken | TaskRead | Task read and exact LandingAttempt-to-Task match | task/attempt | Returns typed landing state; it does not read arbitrary workstation paths. |
| POST | `/v1/tasks/{taskId:guid}/pipeline/land/{attemptId:guid}/execute` | PipelineEndpoints.cs | Human-only | — | Human task authorization; attempt must still be the current successful preview with exact review proof and pinned device | task/attempt | Queues execution only after server-side revalidation; API tokens cannot execute a landing. |
| POST | `/v1/tasks/{taskId:guid}/pipeline/land/{attemptId:guid}/revert` | PipelineEndpoints.cs | Human or ApiToken | TaskWrite | Task update authority; exact attempt and current target must still match its recorded merge commit | task/attempt | Guarded revert of the same landing; cannot select an arbitrary commit or branch. |

### 4.20 Device-only command, bootstrap and remote-landing routes

| POST | `/v1/projects/{projectId:guid}/git-sync` | DeviceEndpoints.cs | Human-only | — | `ProjectGitSyncAuthorization.CanAdministerAsync` → `Project/Administer`; eligible online workstation must be attached to the exact project | project/runtime | Queues only the project GitSync operation; selects among attached, online GitSync-capable Native/MAF runtimes and does not accept a local path from the caller. |
| GET | `/v1/projects/{projectId:guid}/git-sync/{commandId:guid}` | DeviceEndpoints.cs | Human-only | — | `Project/Administer`; command must match both route ProjectId and GitSync kind | project/command | Returns typed command state; no workstation-local path is disclosed. |
| DELETE | `/v1/projects/{projectId:guid}/git-sync/{commandId:guid}` | DeviceEndpoints.cs | Human-only | — | `Project/Administer`; exact command/project/kind; only an unclaimed Pending command can be cancelled | project/command | Running GitSync cannot be stopped through this route; returns Conflict once the workstation has claimed it. |

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/commands/{id:guid}/progress` | DeviceEndpoints.cs | Device | — | `ReportCommandProgressHandler` requires the exact DeviceId/CommandId pair, supported command kind, Running status and current generation | device/command | Progress JSON is bounded and validated; terminal or stale generations cannot overwrite completion. |
| POST | `/v1/commands/{id:guid}/harness-token` | DeviceEndpoints.cs | Device | — | `IssueHarnessTokenHandler` requires the exact device-owned command, allowed command kind, active lease, Running status and matching generation | device/command | Issues a short-lived command-bound harness credential; it is not a general project token. |
| GET | `/v1/devices/me/auto-sync-targets` | DeviceEndpoints.cs | Device | — | Authenticated DeviceId; query returns only ProjectRuntime rows bound to that device | device + attached projects | No arbitrary ProjectId or local path can be requested by the caller. |
| POST | `/v1/devices/me/remote-landings/reconcile` | DeviceEndpoints.cs | Device | — | Authenticated DeviceId; reconciliation checks the exact task, current LandingAttempt, review/source/tree evidence and project remote repository binding | device/task/attempt | Creates immutable RemoteLandingProof only after daemon-reported facts match server-pinned landing evidence. |
| POST | `/v1/devices/me/remote-landings/status` | DeviceEndpoints.cs | Device | — | Authenticated DeviceId; exact pending/known remote landing proof and source/task binding | device/task/proof | Status callback cannot choose an unrelated task or workstation. |
| POST | `/v1/devices/me/remote-landings/failure` | DeviceEndpoints.cs | Device | — | Authenticated DeviceId; exact task/attempt and remote operation state | device/task/attempt | Failure reporting is a typed state transition; arbitrary payloads are not exposed as customer notification content. |
| GET | `/v1/devices/me/tasks/{taskId:guid}/workspace-bootstrap` | DeviceEndpoints.cs | Device | — | Task.PipelineDeviceId must equal authenticated DeviceId and the exact ProjectRuntime binding must remain attached | device/task/project | Hotfix branch/commit comes from published Release proof, not client-supplied branch or local HEAD. |

### 4.21 Task attachments and workspace routes

| GET | `/v1/projects/{projectId:guid}/tasks/{taskId:guid}/content-versions` | TaskEndpoints.cs | Human or ApiToken | TaskRead | `ListContentVersionsHandler`: `Task/Read`, exact ProjectId + TaskId; only Task-description history is returned | project/task | Distinct from project Context history; ContextRead-only tokens cannot read TaskDescription history. |
| POST | `/v1/projects/{projectId:guid}/tasks/{taskId:guid}/content-versions/{versionId:guid}/restore` | TaskEndpoints.cs | Human-only | — | `RestoreContentVersionHandler`: exact task target/version and expected latest revision; project mutation/release guards apply | project/task/version | Human restore only; restores a prior Task description as a new immutable revision rather than rewriting the old record. |
| GET | `/v1/tasks/{taskId:guid}/version-impact` | TaskEndpoints.cs | Human or ApiToken | TaskRead | `GetTaskVersionImpactHandler`: `Task/Read` for the exact task | task | Safe typed summary of the Actor-declared version impact and review state. |
| PUT | `/v1/tasks/{taskId:guid}/version-impact` | TaskEndpoints.cs | Human or ApiToken | TaskWrite | `SetTaskVersionImpactHandler`: `Task/Update`, expected revision and project/task mutation coordination | task | Actor declaration can be updated only under the task-scoped TaskWrite grant. |
| POST | `/v1/tasks/{taskId:guid}/version-impact/review` | TaskEndpoints.cs | Human or ApiToken | TaskWrite | Handler requires an API token with TaskWrite, `PipelineRole.Review`, exact active Reviewer session for the same task and matching revision | task/review session | Despite the Human-capable route filter, ordinary Human actors are rejected by Application; only the active Reviewer pipeline session can Confirm or Challenge. |

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| GET | `/v1/projects/{projectId:guid}/tasks/{taskId:guid}/attachments` | TaskAttachmentEndpoints.cs | Human or ApiToken | TaskRead | `Task/Read`; exact ProjectId + TaskId; attachment metadata is project-bound | project/task | Returns metadata only; bytes are fetched through the separate download route. |
| POST | `/v1/projects/{projectId:guid}/tasks/{taskId:guid}/attachments` | TaskAttachmentEndpoints.cs | Human or ApiToken | TaskWrite | `Task/Update` and exact project/task authorization; streaming size/type/signature checks and project quotas | project/task | Cookie-auth uploads require same-origin Origin validation; request body is streamed and bounded. |
| GET | `/v1/projects/{projectId:guid}/tasks/{taskId:guid}/attachments/{attachmentId:guid}` | TaskAttachmentEndpoints.cs | Human or ApiToken | TaskRead | `Task/Read`; exact ProjectId + TaskId + AttachmentId; payload signature revalidated | project/task/attachment | Private no-store response; PDF is not rendered inline; optional inline mode is limited to verified raster images. |
| GET | `/v1/tasks/{taskId:guid}/workspace` | TaskWorkspaceEndpoints.cs | Human or ApiToken | TaskRead | `WorkspaceIndexHandler` rechecks TaskRead and exact task scope | task | Bounded index/search of task-scoped workspace artifacts; no project-wide filesystem access. |
| GET | `/v1/tasks/{taskId:guid}/workspace/{**key}` | TaskWorkspaceEndpoints.cs | Human or ApiToken | TaskRead | `WorkspaceReadHandler` rechecks TaskRead, exact task and normalized key | task/key | Reads only an authorized task artifact. |
| POST | `/v1/tasks/{taskId:guid}/workspace` | TaskWorkspaceEndpoints.cs | Human or ApiToken | TaskWrite | `WorkspaceWriteHandler` checks TaskWrite plus live task/session/profile grants for non-human Actor tokens | task/key | API body TaskId cannot override route TaskId; revision and key validation remain server-side. |

### 4.22 Eval and operator audit routes

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| POST | `/v1/projects/{projectId:guid}/evals/pair` | EvalEndpoints.cs | Human-only | — | `EvalPairHandler` checks exact project/task, authenticated requester, task access and caller-owned/authorized workstation | project/task/device | UserId is taken from authenticated ActorContext, not request data. |
| GET | `/v1/admin/audit` | AuditEndpoints.cs | Human-only | — | `IAdminGate.RequireAsync(..., OperatorPermission.AuditRead)` | operator | System operator permission; not a customer project activity feed. Response is no-store. |
| GET | `/v1/admin/audit/export.csv` | AuditEndpoints.cs | Human-only | — | `IAdminGate.RequireAsync(..., OperatorPermission.AuditExport)` | operator | Separate export permission; bounded rows/pages, no-store and nosniff. |

### 4.23 Release Management (`ReleaseEndpoints.cs`)

All routes are feature-gated by the target project's `ReleaseManagementEnabled` policy. Read routes support Human and project-bound TaskRead tokens. Release mutations require a Human Owner/Admin in the exact Project; API tokens cannot create, mutate, prepare, verify or publish Releases.

| Method | Route | Source | Actor | Cap | Handler check | Scope | Notes / status |
|---|---|---|---|---|---|---|---|
| GET | `/v1/projects/{projectId:guid}/releases` | ReleaseEndpoints.cs | Human or ApiToken | TaskRead for token | `ReleaseAuthorization.CanReadProjectAsync` + `RequireEnabledAsync`; exact Project membership/role boundary | project | Returns safe Release summaries and Candidate proof summaries only when Release Management is enabled. |
| GET | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}` | ReleaseEndpoints.cs | Human or ApiToken | TaskRead for token | Same project read and feature gate; ReleaseId must belong to route ProjectId | project/release | Does not disclose raw Candidate snapshot JSON or private task/review content. |
| POST | `/v1/projects/{projectId:guid}/releases` | ReleaseEndpoints.cs | Human-only | — | `ReleaseAuthorization.RequireAdminAsync` + `RequireEnabledAsync`; project mutation coordinator | project | Only Project/Org Owner/Admin can create a Release. |
| PUT | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}` | ReleaseEndpoints.cs | Human-only | — | `ReleaseAuthorization.RequireAdminAsync` + feature gate; exact Release/Project pair and expected revision | project/release | Optimistic concurrency; request ProjectId/ReleaseId must match route values. |
| PATCH | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}/status` | ReleaseEndpoints.cs | Human-only | — | Owner/Admin, feature gate, exact Release/Project pair and expected revision | project/release | Candidate and Published states are reserved for Prepare/Publish workflows; direct status mutation cannot bypass them. |
| DELETE | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}` | ReleaseEndpoints.cs | Human-only | — | `ReleaseAuthorization.RequireAdminAsync` + feature gate; exact Release/Project pair | project/release | Deletion is blocked when release preparation/publication state or dependent delivery evidence makes it unsafe. |
| PUT | `/v1/projects/{projectId:guid}/milestones/{milestoneId:guid}/release` | ReleaseEndpoints.cs | Human-only | — | Owner/Admin; project mutation gate; milestone and requested Release must belong to exact ProjectId | project/milestone/release | Updates release membership without allowing cross-project milestone/release assignment. |
| POST | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}/hotfix-tasks` | ReleaseEndpoints.cs | Human-only | — | Owner/Admin; exact Release must contain verified published deployment provenance; user-owned pinned workstation is checked before Hotfix creation | project/release/task | Creates an ordinary Task pinned to the exact deployed production commit/branch; idempotency RequestId is required. |
| POST | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}/prepare` | ReleaseEndpoints.cs | Human-only | — | Human Project/Org Owner/Admin; feature gate, project lock, expected Release revision and owner-authorized workstation selection | project/release/candidate | Captures immutable Candidate v2 evidence; task ReviewRun, local landing and external merge proofs are pinned at Prepare. |
| POST | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}/verify-landing` | ReleaseEndpoints.cs | Human-only | — | Human Project/Org Owner/Admin; project lock and expected preparation revision; immutable Candidate evidence rechecked against current task facts | project/release/candidate | Verification rejects post-Prepare drift; does not silently rewrite the frozen Candidate. |
| POST | `/v1/projects/{projectId:guid}/releases/{releaseId:guid}/publish` | ReleaseEndpoints.cs | Human-only | — | Explicit Human Project/Org Owner/Admin confirmation; feature gate, exact Release/publication revisions and verified Candidate proof | project/release/publication | Publication is separate from Prepare/Verify and uses the user's authorized workstation; API tokens cannot publish. |

## 5. Reconciled findings and remaining review points

The initial endpoint inventory contained findings that were valid against an older implementation but are no longer true on the 2026-12-05 `main`. The current-source checks above supersede those older statements:

- `GET /v1/tasks/{tid}` is Human or TaskRead-token at the route and the handler checks `Task/Read`.
- Task mutations and sub-operations have route capability/type filters where applicable and Application-level `Task` / `TaskStep` checks. Step creation is available to Project Members; step update/delete are not.
- Model routes are Human-only. Proxy reload/unload additionally require Project/Administer; role bind/unbind are also manager-authorized.
- `POST /v1/projects` is Human-only and `CreateProjectHandler` requires Org Owner/Admin or System Admin plus project entitlement. `POST /v1/orgs` is Human-only and denied in InviteOnly Alpha.
- `finish_work` requires Human or TaskWrite token at the route and checks `Work/Execute` before and after the project lock.

The following points remain open for explicit verification; they are not yet confirmed authorization defects:

1. **Project metadata read scope.** `GetProjectHandler` relies on the request tenant/query-filter scope rather than calling `Project/Read` directly. Verify how API route/header scope is established and prove that a Human cannot select an unrelated project ID and read its metadata.
2. **Model proxy status/control device selection — closed by the current runtime-consent hardening PR.** API tenant middleware (and Web TenantContext binding) supplies a validated exact project scope. `DeviceLlamaSwapProxy` now reads only an online device referenced by that project's ProjectRuntime; membership alone is not consent. Reload/Unload are ProjectRuntime-scoped commands queued with ProjectId under the project mutation lock, so detach/revocation serializes with enqueue and cancels pending commands. Regression tests cover no binding, offline attached runtime with another member device online, and inherited Org Admin ownership.
3. **Personal workspace lifecycle / self-service billing remains open.** Shared Org/Project seat accounting, distinct invitation reservation and the organization transaction lock were implemented in merged PR #396. Personal workspace creation/conversion, payer/payment-method ownership and provider-backed subscription remain separate commercial work.

### GitSync route

`POST /v1/projects/{projectId}/git-sync` and `GET /v1/projects/{projectId}/git-sync/{commandId}` — `RequireHuman`; both handlers require a human actor with project `Administer` permission (Owner/Admin membership or system admin). The POST queues the command to an attached online workstation; the GET reads only a GitSync command bound to that same project. API tokens, devices, workers, and ordinary project non-members are rejected; system administrators retain the explicit bypass. Neither human-facing response discloses the workstation's local filesystem path. Both routes appear in the generated route-policy inventory.

## 6. Route inventory cross-check

The route inventory is generated from the mapped `EndpointDataSource`, rather than maintained as an independent route count. This catches routes added after the manual resource-level review above and reports each HTTP method, route template, and route actor policy. The generated inventory is exercised by `EndpointAuthorizationInventoryTests`; any `/v1` route without explicit anonymous, authenticated, or typed actor metadata fails the test.

The resource-group rollup and handler-level findings in §§3–5 remain a separate authorization review: route metadata does not establish project membership, resource ownership, tenant scope, or authorization performed inside Application handlers.

## 6.e Generated route-policy inventory

The route-level matrix can be generated from the mapped API endpoints with `EndpointAuthorizationInventory.Create(EndpointDataSource)` and rendered with `EndpointAuthorizationInventory.ToMarkdown(...)`. The inventory records method, route template, and the declared route policy (`Anonymous`, `Authenticated`, typed actor, and optional capability). `RequireHuman`, `RequireDevice`, `RequireApiToken`, and `RequireHumanOrApiToken` emit typed metadata; routes with neither `AllowAnonymous`, authorization metadata, nor typed actor metadata are marked `UNCLASSIFIED`. `EndpointAuthorizationInventoryTests` asserts that every mapped `/v1` route is classified and checks representative human/device/anonymous routes. This is the mechanical route inventory; the resource-specific handler checks and the `REVIEW REQUIRED` findings in §3–§5 remain a separate manual authorization review.

---

## 7. TARGET STATE (stub)

*Empty by design. H1.1 records current behavior only. Each `REVIEW REQUIRED` item above will receive its target decision in the relevant H1.2+ work item.*
