# ProjectBeacon Security Model

This document describes the trust boundaries, identity model, and tenant-isolation
mechanisms of ProjectBeacon, and states explicitly what the mechanisms do **not**
protect against. Implementation status per hardening block is tracked in
[`dotnet project docs/ProjectBeacon-Hardening-Roadmap-Updated-2026-10-10.md`](dotnet%20project%20docs/ProjectBeacon-Hardening-Roadmap-Updated-2026-10-10.md);
endpoint-by-endpoint current behavior and handler scope are recorded in `dotnet project docs/ProjectBeacon-authorization-matrix.md`. Approved target permissions are recorded separately in `dotnet project docs/ProjectBeacon-authorization-target-matrix.md`. `dotnet project docs/ProjectBeacon-endpoint-classification.md` explains the actor-filter and API-token capability contract; the mapped route-policy inventory is generated from endpoint metadata and guarded by `EndpointAuthorizationInventoryTests`.

## Trust boundaries

ProjectBeacon has three trust domains:

| Domain | Runs | Trusts |
|---|---|---|
| **Control plane** | `ProjectBeacon.Web` host (Blazor Server UI + thin `/v1` API), `ProjectBeacon.Worker` (background expiry jobs) | The database it connects to (see role split below) |
| **Local workstation** | `beacon client` (`ProjectBeacon.Cli`) on the developer's machine: owns the working tree, native agent harness state, and the local model processes (internal runtime manager) | The control plane over outbound HTTPS only (enroll, heartbeat, long-poll commands) |
| **Database** | PostgreSQL | — |

Key boundary rules:

- The workstation connects **outbound only**; there is no inbound tunnel, no hosted clone,
  and no WSS sidecar channel.
- The control plane **does not read the user's disk and does not start model processes**.
  Device commands (`ListDir`, `InitProject`, `ApplyOp`, `SaveWorkstation`, …) execute only
  on the selected online workstation. Directory browsing stays scoped to the configured
  `projects`/`models` roots; the model-add dialog may request the unrooted scope
  (`rootKind: "any"`) on the owner's own device — it is read-only, one level deep, and
  `EnqueueCommandHandler` verifies that the requesting user owns the device; unrooted
  Windows listings additionally report the machine's drive roots as jump targets.
- Agents talk to the project through `beacon mcp` (stdio, local) and to the control
  plane through `/v1`; `POST /v1/work/finish_work` is the only way an agent finishes a task.
- The Worker authenticates as the database role and runs **unscoped across projects**;
  it does not execute workstation commands.

## Identity and tokens

All handlers receive a single caller identity — `ActorContext`
(`ProjectBeacon.Application/Authorization/`) — resolved **once** at the HTTP boundary
(`ActorContextFactory.FromPrincipal` / `HttpContext.GetActor()`). Razor components and
Application handlers never read `ClaimsPrincipal` directly and never accept
client-supplied identity fields.

Token types (all shown once at creation, never persisted raw):

| Token | Prefix | Purpose | Storage |
|---|---|---|---|
| Project/org API token | `bcn_` | Machine API access with capability scopes | SHA-256 hash only |
| Device token | `bcd_` | Workstation client enrollment + command polling | SHA-256 hash only |
| Invite token | `bci_` | Registration invitation (required for all SaaS alpha account creation) | SHA-256 hash only |
| Password-reset token | `bcr_` | One-shot password reset link | SHA-256 hash only |
| JWT session | — | Human session cookie; signed with `JWT:Secret` **only** | signed, not encrypted |
| Bootstrap admin token | — | `BOOTSTRAP_ADMIN_TOKEN`; one-time creation of the initial administrator only | env/config only |
| Admin recovery token | — | `ADMIN_RECOVERY_TOKEN`; `/control/recover` break-glass password/MFA recovery, not a user reset; independent of bootstrap | env/config only |

`BEACON_WORKER_TOKEN` is **not** a bearer token: it is an `ActorId` string compared in
constant time, used only by `finish_work` and pipeline force-close. It does not make the
caller an admin of any project, and the Worker process does not read it.

Password hashing is BCrypt in `ProjectBeacon.Infrastructure` (`PasswordHasher`).
Forgot-password always returns 200 (no account enumeration).

## Tenant isolation (defense in depth)

Tenant isolation has two independent layers; either one alone would be sufficient to
hide another tenant's rows, and both are enforced:

1. **EF Core query filters.** Every tenant query goes through `TenantScope`
   (AsyncLocal, carried in DI scopes). Filters are fail-closed: a null
   `FilterProjectId`/`FilterOrgId` returns no rows; `Guid.Empty` matches no tenant.
2. **Postgres row-level security (RLS)** on the application database, enforced for the
   `beacon_app` role regardless of any EF filter bug:
   - **Roles.** `beacon` (Postgres superuser) owns the schema and runs migrations only.
     The application connects as `beacon_app` (`LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB
     NOCREATEROLE`) with per-table GRANTs. At startup,
     `PostgresConnection.EnforceAppRoleAsync` verifies the actually-connected role via
     `current_user` + `pg_roles`; in Production it **aborts** if the role is SUPERUSER,
     BYPASSRLS, or unverifiable (never fail-open). In Development it logs a warning.
   - **GUCs.** On every opened Postgres connection,
     `TenantRlsConnectionInterceptor` copies the scope into `set_config` GUCs:
     `app.tenant_project_id`, `app.tenant_org_id`, `app.tenant_unscoped` (local,
     per-session).
   - **Policies.** Every tenant-scoped table has `ENABLE ROW LEVEL SECURITY` +
     `FORCE ROW LEVEL SECURITY` and a policy built on `USING
     (current_setting('app.tenant_unscoped', true) = 'true' OR <column> =
     current_setting('app.tenant_*', true))` (migrations `EnableRls` and
     `EnableRlsChildTables`). Tables without their own tenant column derive visibility
     from the parent through `EXISTS` subqueries that are themselves RLS-checked:
     - `TaskComments` — visible while the owning `Task` is in scope;
     - `TaskDependencies` — both linked `Task`s must be in scope (a cross-tenant pair is
       invisible from every tenant);
     - `DecisionTasks` — both the `Decision` and the linked `Task` must be in scope.
   - `TenantScope.EnterUnscoped()` is reserved for bootstrap, migrations, tests, and the
     Worker's expired-record cleanup.

Unscoped access is observable in the system (`app.tenant_unscoped = 'true'`), and the
integration tests (`RlsRuntimeRoleTests`, `RlsIsolationTests`, `TenantRebindRlsTests`,
`AppRoleGuardTests` in `ProjectBeacon.API.Tests`) verify RLS behavior against real
migrations and the real `beacon_app` role, including an automatic drift guard that fails
when any tenant-scoped table (direct column or FK to a tenant-scoped table) lacks the
required policy.

### What RLS does NOT protect against

- **Arbitrary SQL run as `beacon_app`.** The policies key off GUCs that the same role can
  set itself: `SELECT set_config('app.tenant_unscoped', 'true', true)` and then any
  query sees every tenant. RLS here is a guard against missing or buggy tenant filters
  in the application query layer, not against a compromised database credential.
  A stolen `beacon_app` password is a full data compromise.
- **Schema owner.** `beacon` (superuser) bypasses RLS by definition; the fail-closed
  startup guard only checks the *application* connection, not the migration connection.
- **In-memory SQLite test hosts.** No RLS boundary exists there; tenant behavior in those
  tests comes from the EF filters only.

## Key separation and secret handling

- `JWT:Secret` signs JWTs and nothing else.
- `DATA_PROTECTION_KEY` (≥ 32 chars, required in non-safe environments, fail-closed
  startup without it) keys the v2 AES-GCM ciphertexts for stored secrets
  (`v2:` prefix, HKDF-SHA256 derived key, AAD-bound). v1 rows are readable only via
  `DATA_PROTECTION_LEGACY_KEY` (absent legacy falls back to a temporary `JWT:Secret`
  bridge with a warning). `DATA_PROTECTION_WRITE_V2` (off by default) switches writes to
  v2; `DataKeyMigration` re-encrypts v1→v2 in place and never masks a failed row.
- Tokens (`bcn_`/`bcd_`/`bci_`/`bcr_`) and keys are shown at most once; never logged or
  printed afterward. Invite/password-reset lookups use `IgnoreQueryFilters` because the
  actor is not in the tenant yet.
Authentication lifecycle and abuse protection:

- `POST /v1/auth/bootstrap` is a one-time operation. The configured
  `BOOTSTRAP_ADMIN_TOKEN` is checked in constant time. The absence check, initial
  administrator insert, and audit event run in one transaction. A process-local async
  gate serializes callers in one host; PostgreSQL hosts additionally take a transaction-
  scoped advisory lock, so two Web replicas cannot both complete bootstrap.
- `POST /v1/auth/recover-admin` is an explicit break-glass path using the separate
  `ADMIN_RECOVERY_TOKEN`; it never falls back to `BOOTSTRAP_ADMIN_TOKEN`. It is not the
  ordinary password-reset flow. It resets the active platform administrator's password,
  clears TOTP/recovery codes, bumps `SessionVersion`, and writes audit events. The
  operation is rate-limited and failures are audited without storing the supplied secret.
  Keep both values high-entropy, distinct, and outside source control; recovery stays
  fail-closed when `ADMIN_RECOVERY_TOKEN` is absent.
- `GET /logout` clears only the current customer browser cookie.
  `POST /control/logout` audits and clears only the current operator Control Plane
  cookie. `POST /v1/auth/logout` is deliberately account-wide: it bumps
  `SessionVersion`, deactivates all active `UserSession` records, and invalidates
  previously issued customer JWT/cookie credentials.
- Sensitive auth endpoints and task attachment uploads use independent fixed-window
  policies. Every policy first partitions by the trusted client IP. After customer
  cookie/JWT authentication, humans also consume a per-user bucket. After `bcn_`
  validation, API tokens consume a per-creator bucket (falling back to token id for a
  token without a creator). Anonymous bootstrap/login/recovery/registration remains
  IP-only because there is no authenticated identity yet. The API token identity stage
  runs after token validation; the early IP gate remains before token lookup.
- Web and standalone API hosts share `ForwardedHeadersOptionsFactory`. Explicit
  `KnownProxies`/`KnownIPNetworks` replace the framework loopback defaults as the
  complete trust set; untrusted `X-Forwarded-For` values are ignored. Regression tests
  cover trusted/untrusted peers, IP isolation, human identity partitions, API-token
  creator partitions, and independent policy buckets.

## Native agent command execution

The native workstation harness exposes a single argv-based command interface. Its
workstation-local `commandPolicy` is `ask` by default:

- `off` disables command execution tools;
- `ask` requires a user decision for commands that are not covered by a
  previously reviewed local approval for the current manifest/workflow snapshot;
- `auto` skips the approval prompt but still applies the command validator and uses
  the isolated session worktree.

Project manifests and GitHub Actions workflows are **discovery sources, not consent**.
A new project has no trusted manifest fingerprint. Even familiar commands such as
`dotnet test` or `npm test` require the first user decision. The full suggestion list
can be reviewed and selected in one form; only after every displayed suggestion is
selected is that exact manifest/workflow snapshot remembered as trusted. Individual
`always` approvals are also stored locally against the exact snapshot. Changing a
relevant manifest or workflow invalidates both snapshot trust and remembered prefix
approvals, so commands from the changed snapshot require fresh review.

The command runner uses `UseShellExecute=false` and passes an argument vector directly;
it does not interpret shell pipelines or command separators. The workstation environment
passed to child processes is rebuilt from a small allowlist. Beacon tokens, provider API
keys, and the daemon's arbitrary environment variables are not forwarded. `HOME`,
temporary directories, and common package-manager caches are redirected to a per-session
directory. Every command has a timeout, bounded response output, a paged log, and
process-tree termination. Long-running services have explicit start/status/log/stop tools
and are stopped at session completion or abort. Windows child processes are assigned to
a kill-on-job-close job where available; stale service process records are checked on the
next daemon start.

Each native chat prompt and pipeline Actor session uses a detached Git worktree seeded
from a snapshot of the current project files. The original Git index is not modified.
On successful completion, only the agent's diff is applied to the original working tree;
if the turn fails or the patch conflicts, the worktree is retained for recovery. Worktree
creation refuses repositories with configured Git content filters or symbolic links,
and internal Git commands run with hooks disabled.

**This is isolation for correctness and defense in depth, not a security sandbox.** A
command executes with the workstation user's operating-system permissions. Code in a
test, build script, package lifecycle hook, compiler plugin, or application can still
access the network, read files by absolute path, write outside the worktree, or use any
other capability available to that OS account. A malicious repository can also influence
what an approved build or test command does. The deny-list and argv-prefix approvals
catch only obvious mistakes; they do not establish a security boundary. The `auto`
mode therefore skips consent, not the underlying OS permissions. A container with
restricted mounts/network or a dedicated low-privilege OS account is required for a
stronger boundary.

Manifest- and CI-derived prefixes are suggestions for convenience only; they are never
automatically approved on first observation. Changing a relevant manifest or workflow
during an agent turn invalidates manifest trust for that turn, so a newly introduced
command requires a user decision. Project-specific approvals and reviewed fingerprints
are stored locally outside the repository and are never uploaded to the control plane.

In a pipeline Actor turn, a pending command approval keeps the session and subtask in
`WaitingForUser`; the normal idle and absolute turn timeouts are suspended while the
form remains pending. This is an intentional pause, not a failed subtask.

## Structured repository synchronization

Human-only `POST /v1/projects/{projectId}/git-sync` queues a typed `GitSync` command, and human-only `GET /v1/projects/{projectId}/git-sync/{commandId}` returns its project-bound status to the most recently active online workstation attached to that project that advertises the `git-sync-v1` heartbeat capability. Both routes require project Owner/Admin membership or system administrator authority; API tokens, device actors, workers, and ordinary project non-members cannot invoke either route. The generic device-command enqueue endpoint explicitly rejects `GitSync`, so it cannot bypass this project-role gate. The payload carries only the project id and a fixed mode. The workstation resolves the configured project root locally and never accepts a path or Git argv from the caller.

The client runs Git without a shell, with hooks redirected to an empty temporary directory, `core.fsmonitor=false`, configured clean/smudge/process filters disabled, bounded output, a timeout, and interactive terminal prompts disabled. It inherits the workstation user's normal credential environment so private remotes continue to use the user's configured Git authentication; environment variables and credentials are not logged or copied into agent context. It fetches only the current branch's configured upstream with tags disabled. The only worktree-changing operation is `git merge --ff-only` after the client verifies a clean tree, attached branch, configured upstream, no divergence, and no active native session. A repository operation gate serializes this against creation and removal of agent snapshots.

Native agents do not receive Git credentials or a raw repository-management tool. `repo_status` is a bounded, read-only status tool for Planner and Actor sessions; `run_command` blocks Git configuration overrides, external execution options, repository-changing subcommands, and `git push`. Repository output is untrusted data.


## Revision-bound proposals and documentation patches

Proposal data is project-scoped and subject to the project's RLS boundary. Proposal payloads, rationale, Markdown, unified diffs, and all repository-derived text are untrusted input. The Inbox renders content through the shared sanitized MarkdownView; the line diff is rendered as escaped text, never interpreted as Markdown or HTML.

Only a Human project member (or inherited project/org Owner/Admin and system administrator) can list proposals and review ordinary content proposals. Only a Human can accept or reject. Decision and Constraint proposals additionally require Project Administer, so only project/org Owner/Admin or a system administrator can decide them. API tokens cannot accept, reject, or change policies.

An API token can submit and inspect only its own proposals, or withdraw its own Pending proposal, when it has ContextRead, is bound to the project, and carries the claims for its live Actor task, subtask, and session. The application verifies the active Actor session and the profile's persisted MCP grant; client-supplied author, role, task, subtask, and session values are not trusted. A project member without membership in the project cannot use an organization Member role alone to access its Inbox.

Proposal operation pairs are intentionally narrow. Update supports revisioned content targets and RepoPatch. Create is limited to a new Milestone (BaseRevision 0; the server reserves its ID before review). Delete is limited to ContextSection, Milestone, Decision and Constraint: the first two are removed with an immutable tombstone snapshot, while Decision is deprecated and Constraint rejected. RepoPatch remains Update-only. Existing Proposed/NeedsReview flows remain the creation path for Decision, Constraint and ContextSection. Create/Delete cannot use Auto; automatic application remains restricted to RepoPatch Update with both project and profile switches enabled.

The deleted-content history query and restore operation are Human-only and project-member-scoped. Restore of a physically deleted ContextSection/Milestone is allowed only when the latest revision for that same target is the expected deletion tombstone; it recreates the prior target ID from the previous snapshot and appends a new revision. It does not restore from a tombstone payload, override a later recreation/update, or expose deleted content to API tokens or devices.
The generic content-version history read accepts a Human only when the Application handler confirms project membership/inherited Owner/Admin. An API token must have ContextRead (or Admin) and its bound ProjectId must exactly equal the route ProjectId. The generic route refuses TaskDescription so task content history cannot be enumerated with ContextRead. Endpoint actor filters, tenant middleware and PostgreSQL RLS are defense-in-depth; the Application handler repeats the project check for direct callers.

Milestone list and get endpoints are Human-only and additionally require project membership or inherited organization Owner/Admin access in the Application handlers. The project-scoped GET binds both ProjectId and MilestoneId; a mismatched pair returns NotFound. The legacy GET resolves the target's project and applies the same membership check. Mutation handlers resolve the explicitly requested project/target across the ambient EF tenant filter, then enforce membership before changing state; each IgnoreQueryFilters call is reviewed in `docs/ignore-query-filters.allowlist`. This prevents filtered absence from turning an unauthorized request into a misleading BadRequest/NotFound or bypassing the explicit access decision.

Direct ContextSection and Milestone mutation endpoints are Human-only. The application handlers independently require project membership or inherited org Owner/Admin rights for create, update, close, reopen and delete. Project-scoped Milestone update/delete/close/reopen routes also pass their path projectId into the handler; a mismatch returns NotFound without mutation. ContextSection/Milestone deletion tombstone, ContentVersion and `content.deleted` audit event are committed in the same unit of work; a denied or conflicted delete cannot leave a tombstone or audit event behind.

RepoPatch is restricted to the built-in documentation docs-writer profile and its granted docs/ / root README.md paths; it is not a code-review mechanism. Human acceptance (or a separately enabled RepoPatch-only Auto policy plus the profile's explicit Auto setting) queues ApplyProposalPatch. Generic device-command enqueue rejects this kind. The workstation resolves the real project root itself, revalidates repository-to-project path mapping, rejects symlinks/reparse points, checks each file's exact base SHA-256, runs git apply --check, applies the patch, verifies result hashes, and restores captured bytes if verification fails. It serializes application with snapshot creation and waits for active native sessions to finish while renewing the command lease. An active session is never forced to consume or overwrite a pending documentation patch.

Audit records contain only allowlisted transition metadata (state, target kind, policy code, and identifiers). The `content.restored` event records the source ContentVersion ID and the resulting revision, never the restored snapshot or Markdown. Audit records must not contain proposal payloads, rationale, Markdown, diffs, tokens, secrets, or raw repository content. A secret-pattern check rejects common credential formats before proposal persistence; it is defense in depth, not a substitute for keeping secrets out of prompts and repository content.

## Project-configured external MCP approvals

The `AllowProjectMcpServers` workstation setting is only a master switch. It is not consent for any individual project MCP configuration. Individual approval is created and revoked only by the local `beacon mcp` CLI and is stored in the user's local ProjectBeacon data directory; it is not writable through `SaveWorkstation`, project settings, or an API request.

A local approval is scoped to the project, server name, and a SHA-256 descriptor fingerprint. The descriptor covers the transport, command, argument vector, endpoint, enabled state, environment/header names, and non-secret environment/header values. Values classified as credentials are excluded so credential rotation does not require re-consent. Credential-bearing command-line options (for example `--token`, `--password`, `--api-key`, `--access-key`, `--private-key`, `--signing-key`, `--signature`, `--passphrase`, `--cookie`, `--client-secret`, `--auth`, `--user=value`, and `--basic-auth=value`), Basic user/password flags, and `-H`/`--header`/`--headers` options that carry Authorization, Cookie, token, secret, or API-key headers, including credential keys inside JSON header maps are rejected; place credentials in encrypted environment variables or configured HTTP headers, never in argv. Legacy credential-option and credential-header values are redacted before descriptor hashing and are still refused at runtime. Legacy HTTP endpoints with user-info, query strings, or fragments are also refused; use HTTPS (or loopback HTTP) and put credentials in HTTP headers. The client adds the resolved absolute executable path and, where present, SHA-256 hashes of the resolved server entrypoint scripts (including shell and PowerShell scripts), executable binary, and recognized project dependency manifests and lock files at the worktree root and along each approved script's parent path. The per-session working directory is deliberately excluded from the descriptor; at launch it is resolved to a physical path and must remain inside the project, authorized task worktree, or ProjectBeacon-managed isolated snapshot.

For ephemeral launchers (`npx`, `bunx`, `bun x`, `npm exec`, `pnpm dlx`, `yarn dlx`, `uvx`, `uv tool run`, `pipx run`, and their Corepack-wrapped equivalents), a persistent approval requires an explicit package version. Corepack also requires an exact `packageManager` version in the project's `package.json`. Unpinned launcher invocations are refused. Ordinary project commands such as `npm run`, `pnpm exec`, and `yarn start` are not treated as package-download launchers; their recognized project manifests and lock files are included in the local runtime fingerprint where present. Deno remote script URLs are denied; use a local, reviewed entrypoint with its dependency manifest/lock file. Project-supplied environment variables cannot override executable search, user-profile/temp/cache locations, or runtime code-loading and trust variables such as `PATH`, `PATHEXT`, `COMSPEC`, `HOME`, `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, `TEMP`, `TMP`, `TMPDIR`, `XDG_*`, `SSH_AUTH_SOCK`, `GIT_ASKPASS`, `SSH_ASKPASS`, `SYSTEMROOT`, `WINDIR`, `PSModulePath`, `PSExecutionPolicyPreference`, `COR_*`, `NODE_OPTIONS`, `NODE_EXTRA_CA_CERTS`, `NODE_TLS_REJECT_UNAUTHORIZED`, `LD_*`, `DYLD_*`, `PYTHONPATH`, `PYTHONSTARTUP`, `PYTHONHTTPSVERIFY`, `RUBYLIB`, `PERL5LIB`, `CLASSPATH`, `JAVA_HOME`, `JAVA_TOOL_OPTIONS`, `GIT_SSL_NO_VERIFY`, .NET runtime roots, or .NET startup hooks.

The workstation reports non-secret approval fingerprints in its authenticated heartbeat. The server uses this report as preflight on the workstation pinned to the task, before persisting a subtask or queuing an Actor, and checks it again immediately before issuing an Actor harness token. The report is not a substitute for local authorization: the daemon independently reads its own local approval store and recomputes the identity immediately before launching the server.

Project MCP credentials are not sent to an unapproved workstation. An interactive ChatPrompt may receive enabled server descriptors before approval only after credential-looking environment/header values and legacy credential-shaped argv values have been removed; non-secret values and variable/header names remain so the workstation can calculate the same descriptor fingerprint and display the local approval command. Legacy HTTP endpoint user-info, query strings, and fragments are stripped before a descriptor reaches the device; malformed legacy endpoint values are omitted. Because URL credentials are unsupported by the runtime, Actor token issuance rejects such endpoints until they are removed in Project Settings. The device's authenticated heartbeat must report the workstation master switch enabled and the exact project/server descriptor approval before the server includes full credential values in a later harness-token response. The token response identifies servers whose credential values were withheld. The local client will not start those servers even if a local grant was created after that token was issued; start a new chat after the next heartbeat. For legacy HTTP endpoints, remove user-info, query strings, and fragments in Project Settings and save the server. Actor token issuance is stricter: every externally granted server must still be enabled, match the persisted subtask grant, have the workstation master switch enabled, and be reported approved by the pinned device, otherwise token issuance is rejected. A harness-token refresh revokes any prior token for that command before revalidating mutable project/session permissions, so a rejected refresh cannot leave the previous credential active. Missing, stale, or changed approvals fail closed; an Actor is not started with a silently reduced external-tool set.

The identity covers the configured entrypoint and recognized project dependency manifests/lock files, not every possible runtime dependency, dynamically loaded module, global package, classpath directory, remote service implementation, or transitive executable. Version pins and lock-file hashes reduce this gap but do not prove the full runtime is immutable. This approval mechanism also does not add process-tree supervision or child-process lifecycle tracking; those remain separate controls.

**A local Project MCP approval is an explicit trust decision, not an OS sandbox.** An approved `stdio` MCP server is executable code launched on the workstation as the workstation user. Its configured working directory being inside the project/worktree restricts only its initial current directory; it does not restrict filesystem access, network access, child-process creation, or any other capability granted to that OS account. The local fingerprint approval and workstation master switch establish project/device consent and detect selected configuration/code changes, but they do not contain the process. `AllowedMcpTools` limits which advertised tool names the trusted Beacon harness exposes to an Actor; it does not sandbox what the approved MCP server process can do internally. A `streamable-http` MCP server executes remotely under that service's own privileges, and configured credentials are available to that remote service. Use only reviewed server configurations and code. If external MCP must be prevented from reading other user files or reaching arbitrary networks, run it under a dedicated low-privilege OS identity or a container with explicit filesystem mounts and network policy; the current approval mechanism does not provide that isolation.

`beacon mcp approvals` lists local grants. `beacon mcp revoke --project-id <guid> --server <name>` removes one server's grant. A configuration or code fingerprint change requires a new local review and approval.

The explicit argv path validator resolves existing symbolic links and Windows junctions
component-by-component before processing parent-directory segments. It rejects path-like
arguments that resolve outside the worktree, including symlink/`..` escapes. File URIs with
literal or percent-encoded dot segments, or encoded path separators, are rejected before URI
normalization can erase those segments; use native filesystem paths for unambiguous arguments.
This is a narrow validation of supplied arguments, not mediation of filesystem access performed
by scripts or tools.

## Known limitations (open)

- **Single-token revocation.** The current JWT contract uses account-wide
  `SessionVersion`: `POST /v1/auth/logout` revokes all credentials for the account.
  There is no targeted revoke-one-JWT operation. Browser cookie logout remains local to
  that browser. A separate per-session JWT identifier and revoke contract would be needed
  before offering targeted session revocation.
- **`REVIEW REQUIRED` endpoints.** A number of `/v1` endpoints are still marked
  `REVIEW REQUIRED` in the authorization matrix and must not be treated as audited.
- **Hardening blocks H5–H7, H10, H13** are not closed by code evidence alone and remain
  open per the hardening roadmap.
- **Release gate.** The two consecutive full green CI-equivalent runs required for a
  verified release have **NOT** been completed (`NOT VERIFIED`).
