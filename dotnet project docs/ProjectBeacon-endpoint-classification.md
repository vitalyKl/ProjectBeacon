# ProjectBeacon — API endpoint classification and capability model

> Current enforcement reference, checked 2026-12-13. This document describes the route filters and API-token capability semantics that are enforced by the current source.
>
> The full current-behavior route appendix and resource-specific handler checks live in [ProjectBeacon-authorization-matrix.md](ProjectBeacon-authorization-matrix.md). The approved policy target lives in [ProjectBeacon-authorization-target-matrix.md](ProjectBeacon-authorization-target-matrix.md).
>
> The manually copied H1.3 route tables formerly in this file were an October/November 2026 snapshot and had drifted from current endpoints. They are intentionally replaced by the generated route inventory described below; do not use that historical table for current permissions.

## 1. Enforcement layers

A successful route filter is not, by itself, permission to read or mutate a resource. Authorization is enforced in layers:

1. **Host boundary.** Web Control Plane routes are constrained by `ControlHostMiddleware`; the standalone public API separately hides operator bootstrap/recovery and `/v1/admin` routes.
2. **Route actor policy.** Every mapped `/v1` endpoint must declare an anonymous or typed actor policy. The typed filters reject actors outside that class before handler execution.
3. **Credential and tenant boundary.** API-token authentication, device-actor boundary and tenant middleware bind the request to the credential's project, device or organization scope.
4. **Application authorization.** Handlers recheck resource/action permissions, target ownership, task/session pinning and exact project scope. EF query filters and PostgreSQL RLS remain active except for narrow, explicit unscoped operations.

A route inventory records layers 1–2 only where they are expressed as endpoint metadata. It does not replace the Application checks or resource-specific behavior documented in H1.1.

## 2. Actor filters

| Filter | Accepted actor | Important boundary |
|---|---|---|
| `AllowAnonymous` | No credential required | Sensitive anonymous endpoints still use explicit secrets, host restrictions and/or rate limits. |
| `RequireHuman()` | Authenticated Human with `UserId` | API tokens and device tokens are rejected, including a token with `Admin`. |
| `RequireApiToken(capability)` | API token with the required capability or `Admin` | A Human or Device actor is rejected. |
| `RequireHumanOrApiToken(capability)` | Human, or API token with the required capability or `Admin` | Device actors are rejected. Application authorization still runs. |
| `RequireDevice()` | Device token with `DeviceId` | Adds `AllowDeviceActorAttribute`; Human and API-token actors are rejected. |

An API token can carry `CreatedByUserId` in the `UserId` field as creator metadata, but its `ActorType` remains `ApiToken` and `IsHuman` remains false. Never use `UserId != null` as a substitute for `IsHuman`. Content attribution maps a token to `ApiToken`/`TokenId` (or to its pinned Agent identity for a harness Actor); `finish_work` writes human task comments only for a Human actor.

The device-actor boundary rejects a device credential on any route that does not explicitly opt in through `RequireDevice()`. A bare `RequireAuthorization()` does not provide a complete actor classification and is rejected by the route-inventory test.

## 3. API-token capability flags

`ApiTokenCapability` is a flags enum. The current wire values are:

| Capability | Value | Current purpose |
|---|---:|---|
| `TaskRead` | 1 | Read project-bound tasks and read-only Pipeline state; read label taxonomy where allowed. |
| `TaskWrite` | 2 | Create/update task data and checklist steps; task-scoped work completion; selected landing request/revert operations. |
| `SessionDrive` | 4 | Drive pinned Pipeline work (start/cancel/retry/subtask/session/review operations) and use the explicitly Actor-scoped Context draft / Constraint proposal paths. |
| `ContextRead` | 8 | Read and compile/export reviewed project knowledge, subject to exact project and TaskRead checks where task scope is requested. |
| `Admin` | 16 | Satisfy a capability check on routes that accept API tokens; currently used for privileged token force-close paths. It is not a Human role or a Project/Organization Admin membership. |

`SessionDrive` is actively used by current HTTP routes; it is not reserved or unused. In particular, Pipeline drive routes do not use `TaskWrite`. Application handlers additionally require the exact project-bound token and the pinned task/session/role context where applicable.

The `Admin` flag bypasses the capability comparison in `RequireApiToken` and `RequireHumanOrApiToken`. It does **not** make an API token a Human or Device actor, does not pass `RequireHuman()` or `RequireDevice()`, and does not create Project Owner/Admin or Organization Owner/Admin membership. Resource/action checks in Application remain authoritative. Issuance of a token carrying `Admin` is Owner/System Admin controlled.

## 4. Important current route distinctions

This is a behavior summary, not a second copy of the full route appendix:

- **Task and checklist routes:** read uses `TaskRead`; task writes and TaskStep creation use `TaskWrite`. TaskStep update/delete and task deletion have stricter Project Administer checks in Application.
- **Pipeline:** read uses `TaskRead`; Pipeline drive and execution orchestration use `SessionDrive`. Review tokens must also match the exact task/session-pinned Review role. Human Approve/Reopen and final approval are stricter Owner/Admin operations. The separate landing flow is not one uniform permission: requesting a landing and reverting use `TaskWrite`, reading an attempt uses `TaskRead`, and executing the local landing is Human-only.
- **Project Knowledge:** Context/Decision/Constraint reads use `ContextRead`; Actor draft creation and Constraint proposal use `SessionDrive`; authoritative Context mutations and constraint activation/rejection are Human-only and receive their own Application authorization.
- **Model backends:** all `/v1/models` registry, role-binding and proxy routes are Human-only. Project/Organization administration is additionally required for project role bindings and proxy reload/unload. A `TaskWrite` or `Admin` API token does not pass these Human-only routes.
- **Work completion:** `POST /v1/work/finish_work` accepts a Human or a project-bound API token with `TaskWrite`; the handler applies the separate task-scoped `Work/Execute` authorization. For a token, the request is attributed to `ApiToken`/`TokenId`, not to its creator as a Human; token completion creates no human-authored task comment.
- **Chat:** human session list/read/transcript/mutation routes are Human-only and further scoped to the owner of the workstation backing the session. Device ingestion routes require the exact bound device; when a project is already selected in request scope, that project must match the session as well.
- **Project, Organization, membership, invitations, model settings and other human management surfaces:** use Human-only route filters. A token capability must never be treated as a substitute for persisted membership or manager authorization.

For the exact current method, route template, actor policy, handler check and resource scope, use H1.1 §4 in [ProjectBeacon-authorization-matrix.md](ProjectBeacon-authorization-matrix.md).

## 5. Generated route-policy inventory

`EndpointAuthorizationInventory.Create(EndpointDataSource)` builds the mapped `/v1` method/path/route-policy inventory from live endpoint metadata. `EndpointAuthorizationInventory.ToMarkdown(...)` renders it. It reports `Anonymous`, `Human`, `Device`, `API token`, `Human or API token`, and any required capability.

`ProjectBeacon.API.Tests/EndpointAuthorizationInventoryTests.cs` verifies that:

- every mapped `/v1` route has explicit anonymous or typed actor metadata;
- no route is left `UNCLASSIFIED`;
- representative Human, Device, API-token and capability-specific routes have the expected current policy;
- the rendered inventory is stable Markdown.

Additional enforcement coverage lives in `ActorRequirementMatrixHttpTests`, `CapabilityWallHttpTests`, `P0SecurityHttpTests`, and Application authorization tests. These validate the route filter and selected resource/action behavior; the H1.1 matrix remains the full human-reviewed route-by-route current-behavior record.
