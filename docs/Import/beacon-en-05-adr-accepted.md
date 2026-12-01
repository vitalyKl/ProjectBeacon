# ProjectBeacon — ADRs: accepted decisions

One Decisions record per `## ADR-NNN`. "Accepted" means the decision is recorded by the owner or reflected in code/docs on `main` (state of 8 Nov 2026, v0.7.5.2). Each record says whether it is fully implemented. Implementation claims come from reading docs and commit history, not from running the build.

---

## ADR-001. Hosted multi-tenant SaaS; control plane, not a hosted agent

**Status:** Accepted (`AGENTS.md`, `README.md`, `docs/saas-operator-foundation.md`).
**Context:** The product manages work of AI agents on code. Open questions were whether the server runs agents and whether customers self-host.
**Decision:** ProjectBeacon is a hosted multi-tenant SaaS run by one operator. Customer self-hosting, self-host licensing and per-installation billing are out of scope; Docker Compose is development infrastructure only. The server, API, Web and Worker neither execute user project code nor host coding agents; the agent loop runs only in `beacon client` on the enrolled workstation owner's machine.
**Consequences:** Execution and source code stay on the device; the server holds state and queues commands. Older wording ("no Beacon-hosted agent") must be read as "no server-hosted agent".
**Alternatives:** Server-side agent execution; self-hosted distribution — rejected.

## ADR-002. Layering and a deliberate EF Core dependency in Application

**Status:** Accepted and implemented.
**Context:** Layered architecture with simple handlers.
**Decision:** `Domain ← Application ← Infrastructure`; Application references only Domain. The `IBeaconDb` port stays EF-shaped (exposes `DbSet<T>`), recorded as a documented compromise; no generic repository layer. Feature-first folders by bounded context; no `Interfaces/`, `Implementations/` or `Services/` folders; manual DI registration.
**Consequences:** Simple handlers, coupled to EF Core. Storage-neutral ports are deferred until an independently deployable module needs one.

## ADR-003. Two-layer tenant isolation with a fail-closed database role guard

**Status:** Accepted and implemented.
**Context:** Multiple customers in one database; an EF filter bug must not leak data.
**Decision:** EF query filters (fail-closed) plus PostgreSQL RLS with `FORCE ROW LEVEL SECURITY` on tenant-scoped tables (migrations `EnableRls`, `EnableRlsChildTables`; child tables inherit through `EXISTS`). The app connects as `beacon_app` (`NOSUPERUSER NOBYPASSRLS`); migrations run as the owner. `EnsureAppRoleAsync` creates the role; a guard verifies the actual connected role and in Production Web, Worker and the migrate Job refuse to start if it is SUPERUSER/BYPASSRLS/unverifiable. Tests run against real migrations and the real role, plus a drift guard over tenant-scoped tables.
**Consequences:** Protects against application bugs, not against SQL run as `beacon_app` (it can set the GUCs) or against the schema owner. Old configurations pointing at the superuser must be migrated (documented in `README.md`).

## ADR-004. Command queue with explicit delivery contract

**Status:** Accepted and implemented.
**Context:** Server and workstation communicate through a durable queue; LLM turns must not run twice.
**Decision:** `WorkstationCommand` kinds each have a delivery contract (at-most-once or idempotent), lease, attempt generation and version. Atomic claim by guarded SQL. Stale-lease recovery: at-most-once → Failed, idempotent → one requeue. The client retries completion with bounded backoff. Completion persists `FailureReason`. Command completion runs under the command's exact project tenant.
**Consequences:** Predictable failure behaviour. A new kind must be registered in `WorkstationCommandCatalog` (startup verifies full enum coverage) and its delivery contract.

## ADR-005. Concurrency through guarded updates and `StateRevision`

**Status:** Accepted and implemented.
**Context:** Races on task, pipeline, review and command transitions.
**Decision:** Compare-and-swap through `ExecuteUpdateAsync` with the expected state; only the race winner produces side effects; the loser gets 409 or an idempotent Ok. Guarded task finishes compare-and-swap `TaskItem.StateRevision`; the winner commits the state write and its comment in one transaction. Workstation completion and pipeline reports are made atomic.
**Consequences:** No `xmin`/rowversion needed. Accepted residuals (recorded in `AGENTS.md`): unguarded writers never touch `StateRevision`, so a stale sub-stage may remain on a Done task (display only); `Description` and `ReviewNotes` are last-writer-wins text.
**Alternatives:** `xmin`/`rowversion` concurrency tokens — not chosen.

## ADR-006. Agent tokens cannot supply the review shell command

**Status:** Accepted and implemented (verified in the 15 Oct audit).
**Context:** A token with `TaskWrite` could pass `CheckCommand` and run an arbitrary command on its issuer's workstation.
**Decision:** Tokens cannot send `CheckCommand` (400); the command comes from `Project.ReviewCheckCommand` (409 if unset), changeable only by a human with Administer. The sandbox strips `checkCommand` from `RunReviewCheck` payloads and the handler refuses without a trusted command.
**Consequences:** An agent can no longer widen its own execution.

## ADR-007. One agent runtime: native; OpenCode retired

**Status:** Accepted and implemented (`AGENTS.md`: "There is one supported agent runtime; do not add an external agent-server dependency").
**Context:** OpenCode's surface kept growing; pipeline needed provider-specific execution under Beacon's control.
**Decision:** `NativeAgentRuntime` in `beacon client` is the only supported chat and pipeline runtime. There is no runtime selector; legacy selector values are ignored and legacy settings are migrated. Retired external-agent configuration command kinds are disabled and must not be reintroduced. Chat parity features (live deltas, turn status, tool parts, question forms, Plan/Act, reasoning effort, usage, abort) are provided by the native runtime.
**Consequences:** Agent quality depends on prompts, tool descriptions and the model's tool-calling (needs `--jinja` for `llama-server`). Pipeline requires an online native workstation and a bound role model. Provider-specific pipeline spawning for non-`LlamaCpp` backends stays gated until a provider execution contract exists. Some documents still mention OpenCode and should be cleaned up.

## ADR-008. Native harness command execution: policy and worktree isolation

**Status:** Accepted and implemented (`SECURITY.md`).
**Context:** The harness runs commands with the workstation user's permissions.
**Decision:** Argv-only execution (`UseShellExecute=false`), allowlisted child environment (no Beacon tokens or provider keys), timeout, bounded output, process-tree termination. `commandPolicy`: `off`, `ask` (default), `auto`. Approvals are tied to the current manifest/workflow snapshot and stored locally; manifests and CI files are suggestions, never consent. Each chat prompt and Actor session runs in a detached Git worktree; only the agent's diff is applied on success; the worktree is kept on failure. A pending approval puts the session in `WaitingForUser` with timeouts suspended. Profiles can set their own command policy.
**Consequences:** Defense in depth, **not a sandbox**: commands keep the user's OS permissions. Stronger isolation requires a container or a low-privilege account.

## ADR-009. Unified client connection model (step 3.5) — partially implemented

**Status:** Accepted; partially implemented. Token schema (`ClientKind`, `DeviceId`, `CommandId`, `RevokedAt`) is in code; `ProjectBeacon-step-3.5-progress.md` still lists C1–C8 as "not started", so remaining state must be verified.
**Context:** Several client kinds (daemon, harness, external agent) needed credentials; `beacon mcp` had a direct-database mode.
**Decision:** `beacon mcp` works only through `/v1`. Connection tokens are `bcn_` tokens with a client kind, optional device/command binding and soft revocation, issued by the device for its own running command with a server-side rights ceiling (`ContextRead | TaskRead | TaskWrite`) and revoked when the command ends. Admin actions are closed to tokens. `SessionDrive` is declared but not enforced. Server-side enforcement of `AllowedMcpTools`/`AllowedPaths` is not part of this step.
**Consequences:** Breaking for users of the DB mode of `beacon mcp`. **Divergence from the plan:** model role binding authorization was implemented as Project Administer for human actors and TaskWrite for API-token actors (HTTP routes keep TaskWrite token access), not as an `Admin`-only token gate.

## ADR-010. Data protection key separate from the JWT secret

**Status:** Accepted and implemented.
**Context:** The stored-secret key was derived from the JWT secret with a constant fallback.
**Decision:** `JWT:Secret` signs tokens only. `DATA_PROTECTION_KEY` (≥32 chars, required outside safe environments, fail-closed) keys v2 AES-GCM ciphertexts (`v2:` prefix, HKDF-SHA256, AAD-bound). v1 rows are readable through `DATA_PROTECTION_LEGACY_KEY` (or a temporary JWT bridge with a warning). `DATA_PROTECTION_WRITE_V2` is off by default; `DataKeyMigration` re-encrypts v1→v2 in place and never masks a failed row.
**Consequences:** Rotating the JWT secret no longer breaks stored secrets once migrated.

## ADR-011. Code-first operation and command catalogs, typed dispatch, stable error codes

**Status:** Accepted; foundation implemented (branch `refactor/unified-application-contracts-2026-10-28`, merged state to verify); some items deferred by decision.
**Context:** Properties of command kinds and operations were scattered; errors were selected by message text.
**Decision:** `OperationCatalog` and `WorkstationCommandCatalog` (stable IDs, version, scope, payload contract, security boundary, retry semantics; completeness validated against the enum), typed `ICommandDispatcher`/`IQueryDispatcher`, stable error codes on `Result` and a `code` ProblemDetails extension, typed `LocalMcpServer`/`RemoteMcpServer`. Deliberately retained: EF-shaped `IBeaconDb`, compile-time composition, process-local chat signal. Catalogs are metadata, not authorization.
**Consequences:** Legacy `Failure(string)` sites remain until touched. Wire contracts and typed command payloads are still open (see proposed ADR on contracts).

## ADR-012. Server-driven actor queue and Planner wake

**Status:** Accepted and implemented (PR #75 merged 8 Nov, PR #78).
**Context:** Pipeline progress depended on an LLM Planner; a sleeping Planner cannot be a running command because the daemon runs one command at a time.
**Decision:** The Planner only creates subtasks. The server starts the oldest Pending subtask after the Planner command and after each Actor command; one Actor per task at a time. "Sleep" is server state, not a process: when the queue empties, or a subtask with an explicit checkpoint (`wakePlannerAfter`) finishes, the server starts a new short Planner session built from state. The Planner may add subtasks or start review; review can be auto-launched; reopened subtasks resume the queue; manual Planner launch and retry are allowed during execution. Explicit and automatic Actor failures mark the subtask Failed and advance the queue.
**Consequences:** Guards against duplicate wake-ups and loops are required (tests exist for queue advancement and stale recovery). Cancelling Pending subtasks is not supported (no "cancelled" status).

## ADR-013. Task workspace instead of comments or Description

**Status:** Accepted and implemented (commit 7 Nov "Add task workspace…", PR #75).
**Context:** Agent results must not live in `Description` or the flat comment feed (no author role, hard for small models to scan).
**Decision:** Per-task sections with title, abstract, kind, author and revision; tools `workspace_index`, `workspace_read`, `workspace_write` (task-scoped MCP access). Subtask reports are immutable and versioned and written by the server atomically with command completion, including failure reports. System sections are reserved for server-managed status. Actors pull what they need (pull, not push). Section content is untrusted data. Humans can add notes in the UI.
**Consequences:** New RLS-covered tables; risk that a model skips checking the workspace (needs eval measurement).

## ADR-014. Built-in, user-overridable agent profiles with immutable snapshots

**Status:** Accepted and implemented (PR #75).
**Context:** The Planner hand-wrote tool and path lists for every subtask; empty lists meant "unrestricted".
**Decision:** A built-in profile catalog (explorer, implementer, bugfixer, test-writer, refactorer, docs-writer, build-config, verifier); users may override profiles; the Planner selects `profile` on `task_create_subtask`; the effective profile is persisted as an immutable snapshot with each subtask; profiles define instruction, mode, tools, path policy (hardened paths, safe directory prefixes) and command policy, and may optionally grant attachment tools. The runtime enforces profile mode and command settings.
**Consequences:** Closes the "empty = everything" gap for profiled subtasks. Profile wording is not eval-validated.

## ADR-015. Task attachments stored in PostgreSQL

**Status:** Accepted and implemented (commit 8 Nov).
**Context:** Tasks need files; the SaaS pods have a read-only filesystem.
**Decision:** Metadata in `TaskAttachments`, bytes in `TaskAttachmentContents` (`bytea`), one transaction, tenant-isolated, with quotas (10 MiB per file, 50 per task, 10,000 and 1 GiB per project), magic-byte type detection, rejected SVG/HTML/archives/executables, safe download headers and same-origin checks for cookie uploads. Agents read attachments only through task-bound MCP tools, treated as untrusted data; an Actor needs an explicit subtask grant.
**Consequences:** Backups include attachment bytes; if volume grows, content moves behind an object-store provider. No antivirus or expiry yet.

## ADR-016. Account access revocation through session version (A0)

**Status:** Accepted and implemented (commit 8 Nov; migration `20261108130000_AddUserAccessState`).
**Context:** A cookie lived up to 24 h; disabled or demoted accounts kept access.
**Decision:** `Users.DisabledAt` and `Users.SessionVersion`; signed `sv` claim; every cookie/JWT pipeline and Blazor circuit validates account existence, enabled state, version and admin claim, with a 30-second per-process cache. Version increments on password change/reset, disable/enable, admin change, forced logout and break-glass recovery. Logout deactivates `UserSession` history rows instead of deleting them; `UserSession` is history, not the authority.
**Consequences:** Revocation propagates within the cache TTL across replicas; shared invalidation can replace the cache later without changing the port.

## ADR-017. Append-only audit journal in PostgreSQL

**Status:** Accepted; foundation implemented (A1/A2), coverage partial.
**Context:** No evidence trail for security and operator actions.
**Decision:** `AuditEvents`: append-only (trigger blocks UPDATE/DELETE), no foreign keys, RLS forced even for the owner, ≤4 KiB allowlisted scalar details. `IAuditWriter.Stage` joins the caller's unit of work so mutation and event are atomic. Scope rules: a project tenant reads/writes only its own; an organization tenant reads its whole organization and writes only organization-level events; platform events are visible only in the explicit unscoped operator path. `IAuditReader` needs an `AdminActor` with `AuditRead`.
**Consequences:** Protects against in-app mistakes, not a stolen database password. Remaining: org/project/device lifecycle, other account operations, denied attempts, operator endpoints, UI, export, retention.

## ADR-018. Database-backed operator gate and permission model

**Status:** Accepted; gate implemented, operator UI not.
**Context:** Operator actions must not depend on a stale claim or on page attributes.
**Decision:** `IAdminGate` resolves the current human from persisted `User.IsAdmin` and returns a non-forgeable `AdminActor`; handlers require named `OperatorPermission`s. Reserved roles: SystemAdministrator, Support, Billing, Auditor (only SystemAdministrator assignable in the alpha). Tokens, devices and workers never get operator permissions. Elevation fails closed until a step-up provider exists.
**Consequences:** A future role store replaces the `IsAdmin` mapping in one component.

## ADR-019. SaaS operating model: invite-only alpha, entitlement separate from billing

**Status:** Accepted as contracts; persistence, enforcement and provider adapters not implemented.
**Context:** Customers must move from an operator-managed alpha to paid production without recreating their organization.
**Decision:** Invite-only registration is the only active mode (all deployed environments fail closed; `ApprovalRequired` and `OpenWithVerifiedEmail` are reserved contracts, not options). Organization lifecycle, entitlement and subscription/invoices are separate concerns. `IEntitlementService` is the single boundary for effective access (sources AlphaProgram, Subscription, Complimentary, OperatorOverride); `ConvertAlphaToProductionAsync` replaces the alpha grant atomically and idempotently without migrating the organization. Provider-neutral billing contracts (`IBillingProvider` with hosted checkout/portal/payment-method setup, normalized events idempotent on `(ProviderKey, ExternalEventId)`, integer minor units, ISO 4217); no card data is ever stored; no provider is selected. Plans can exist without prices; commercial units are not fixed.
**Consequences:** Superseded the earlier idea of an auto-created personal org with the user as payer. Delivery order: A0, A1, A2, B1 alpha onboarding, B4 operations, B2/B3 commercial conversion, B5 provider, B6 data lifecycle.
