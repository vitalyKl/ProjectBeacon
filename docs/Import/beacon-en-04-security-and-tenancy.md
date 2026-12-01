# ProjectBeacon — security and tenancy

Source: `SECURITY.md`, `AGENTS.md`, `README.md`, `docs/account-access-revocation.md`, `docs/saas-audit-foundation.md`, `docs/saas-operator-foundation.md`, `docs/task-attachments.md` (state on `main`, 8 Nov 2026). Where `SECURITY.md` itself is still stale it is noted.

## Trust domains

| Domain | Runs | Trusts |
|---|---|---|
| Control plane | Web host (UI + thin `/v1`), Worker | The database role it connects with |
| Local workstation | `beacon client`: working tree, native harness, model process | The control plane over outbound HTTPS only |
| Database | PostgreSQL | — |

No inbound tunnel, hosted clone or WSS channel exists. The control plane does not read the user's disk and does not start model processes. Agents reach the project through `beacon mcp` (stdio) and `/v1`.

## Identity and tokens

All handlers receive a single `ActorContext`, resolved once at the HTTP boundary. Razor and handlers never read `ClaimsPrincipal` or accept client-supplied identity.

| Token | Prefix | Purpose |
|---|---|---|
| Project/org API token | `bcn_` | Machine API access with capabilities (default for agents: ContextRead + TaskRead + TaskWrite) |
| Device token | `bcd_` | Workstation enrollment and command polling |
| Invitation | `bci_` | Registration; required for all alpha account creation |
| Password reset | `bcr_` | One-shot reset link |
| Session | JWT / cookie | Human session; signed with `JWT:Secret` only; carries `sv` (session version) and `isAdmin` claims |
| Bootstrap admin token | — | `/recover` break-glass, not a user reset |

All stored token values are SHA-256 hashes, shown once. `BEACON_WORKER_TOKEN` is not a bearer: it is an `ActorId` string for `finish_work` and force-close, compared in constant time. `ApiToken` carries `ClientKind`, `DeviceId`, `CommandId`, `RevokedAt` for connection tokens.

## Account access revocation (A0, implemented)

`Users.DisabledAt` and `Users.SessionVersion`. Every cookie and JWT is validated for a non-empty subject, valid `sv`, an existing non-disabled account, matching session version and matching admin claim. Per-process cache with a 30-second TTL; a mismatch forces an immediate refresh; Blazor circuits re-check every 60 s and on reconnect. `SessionVersion` increments on password change/reset, disable/enable, admin grant/removal, forced logout and break-glass recovery. A disabled account gets the same generic invalid-credentials response. Maximum stale-ticket window across replicas is bounded by the cache TTL.

## Tenant isolation

1. **EF query filters**, fail-closed (null filter id returns no rows; `Guid.Empty` matches no tenant).
2. **PostgreSQL RLS**, `ENABLE` + `FORCE`, enforced for role `beacon_app`. Policies key off per-connection GUCs `app.tenant_project_id`, `app.tenant_org_id`, `app.tenant_unscoped` set by `TenantRlsConnectionInterceptor`. Child tables without a tenant column (`TaskComments`, `TaskDependencies`, `DecisionTasks`) derive visibility through RLS-checked `EXISTS` subqueries. An automatic drift guard fails when any tenant-scoped table lacks the policy.

Role split: `beacon` (superuser) owns the schema and runs migrations; the app connects as `beacon_app` (`NOSUPERUSER NOBYPASSRLS`). `EnsureAppRoleAsync` creates the role and grants privileges; a fail-closed guard verifies the actually connected role and, in Production, makes Web, Worker and the migrate Job refuse to start if it is SUPERUSER, BYPASSRLS or unverifiable.

`TenantScope.EnterUnscoped()` is reserved for bootstrap, migrations, tests, expired-record cleanup, invite/reset lookups (the actor is not in the tenant yet) and the reviewed admin data-access path. Every `IgnoreQueryFilters` use is listed in `docs/ignore-query-filters.allowlist`.

### What RLS does not protect against
- Arbitrary SQL as `beacon_app` (the role can set the same GUCs): a stolen `beacon_app` password is a full data compromise.
- The schema owner (`beacon`), which bypasses RLS; the startup guard checks only the application connection.
- SQLite test hosts, which have no RLS boundary.

## Audit journal (A1/A2, foundation implemented)

`AuditEvents`: append-only (trigger rejects UPDATE/DELETE), no foreign keys (evidence survives deletion of accounts or tenants), RLS forced even for the owner. Records time, actor kind/id, action code, target, org/project scope, outcome, IP/user-agent/trace id and a ≤4 KiB allowlisted scalar details object (no free text, credentials, payment data, chat, task text, code). `IAuditWriter.Stage` adds the event to the caller's unit of work, so mutation and event commit or roll back together. `IAuditReader` requires an `AdminActor` with `AuditRead`. Instrumented so far: project API-token creation/revocation, project invitations, project membership, organization invitations, first-time registration through an invitation. Not covered: org/project lifecycle, device lifecycle, other account/password operations, denied attempts, operator endpoints, audit UI, export, retention.

## Operator gate (implemented foundation)

`IAdminGate` (database-backed) resolves the current human operator from persisted `User.IsAdmin` and returns a non-forgeable `AdminActor` (internal constructor). Handlers ask for a named `OperatorPermission`, never for a role name or `IsAdmin`. Reserved role keys: SystemAdministrator, Support, Billing, Auditor (only SystemAdministrator is assignable in the alpha). API tokens, devices and workers never receive operator permissions. Operations requiring elevation fail closed until a step-up authentication provider exists. No operator UI or endpoint exists yet.

## Secrets

`JWT:Secret` signs tokens only. `DATA_PROTECTION_KEY` (≥32 characters, required outside safe environments, fail-closed startup) keys v2 AES-GCM ciphertexts (`v2:` prefix, HKDF-SHA256, AAD-bound). v1 rows are read through `DATA_PROTECTION_LEGACY_KEY` (or a temporary `JWT:Secret` bridge with a warning). `DATA_PROTECTION_WRITE_V2` is off by default; `DataKeyMigration` re-encrypts v1→v2 and never masks a failed row. Registration is invite-only in every deployed environment (the legacy `AUTH_LOCAL_INVITE_ONLY` opt-out is ignored; only an explicit `Testing` environment has a narrow opt-out). Forgot-password always returns 200. All auth endpoints are rate-limited.

## Agent command execution (native harness)

`commandPolicy` is workstation-local: `off` disables command tools; `ask` (default) requires a user decision for commands not covered by an approval tied to the current manifest/workflow snapshot; `auto` skips the prompt but keeps the validator and the isolated worktree. Manifests and CI workflows are discovery sources, not consent; changing one invalidates trust. Commands use `UseShellExecute=false` with an argument vector (no pipelines), a rebuilt allowlisted environment (no Beacon tokens or provider keys; HOME, temp and package caches redirected per session), timeout, bounded output, process-tree termination, and kill-on-close job objects on Windows. Each chat prompt and Actor session works in a detached Git worktree (repositories with Git content filters or symlinks are refused; Git hooks disabled). Approvals and fingerprints stay local and are never uploaded.

**This is isolation for correctness and defense in depth, not a sandbox.** A command runs with the workstation user's OS permissions. A malicious repository can influence what an approved build or test command does. A stronger boundary needs a container or a dedicated low-privilege account.

## Remote execution threat model

Remote execution on the workstation is a property of the architecture. A compromised human session, device owner session or the control plane could cause execution there (command kinds, install allowlist, model launch commands, harness commands). Mitigations: shell check command cannot be supplied by an agent token (comes from `Project.ReviewCheckCommand`, changeable only by a human with Administer); command-bound, device-issued tokens revoked at completion/recovery are the design of step 3.5 (schema present; enforcement status to verify); `AllowedMcpTools`/`AllowedPaths` are client-side guidance, not a server boundary.

## Known open limitations

- Per-account rate limiting behind proxies is not implemented (H11).
- A number of `/v1` endpoints are still `REVIEW REQUIRED` in the authorization matrix.
- Hardening blocks H5–H7, H10, H13 are open.
- The two consecutive green full CI-equivalent runs required for a verified release have not been completed (`NOT VERIFIED`).
- `SECURITY.md` still mentions OpenCode configuration in its trust table and links the hardening roadmap by an older filename; the README still says version 0.6.0.
- No antivirus on attachments; file-type checks do not protect an agent from prompt injection in text, images or PDFs.
