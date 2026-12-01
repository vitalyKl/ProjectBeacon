# ProjectBeacon — architecture

Verified against `AGENTS.md`, `README.md`, `SECURITY.md` and `docs/*` on `main` (8 Nov 2026). Build and tests were not run.

## Layers

Dependency direction: `Domain ← Application ← Infrastructure`. Hosts (API, Web, Cli, Worker) reference Application and Infrastructure. Application never references Infrastructure; Domain references nothing; Web references API only to map `/v1` in-process.

- **Domain**: entities grouped by bounded context (`Identity`, `Projects`, `Tasks`, `Roadmap`, `Context`, `Reports`, `Chat`, `Agents`, `Devices`, `Evals`), enums (status enums live in `ProjectBeacon.Domain.Enums`).
- **Application**: CQRS (`ICommand<T>`, `IQuery<T>`, `Result<T>` with stable error codes), all handlers, DTOs next to their command/query, ports. It deliberately uses the EF Core API through `IBeaconDb` (documented compromise, no repository layer). Typed `ICommandDispatcher`/`IQueryDispatcher` route requests by contract.
- **Infrastructure**: EF Core, Npgsql, `BeaconDbContext`, BCrypt hashing, SMTP, secret protection, migrations, RLS.
- **API**: thin `/v1` endpoints; errors are RFC 7807 ProblemDetails with a `code` extension.
- **Web**: Blazor Server + MudBlazor, `Features/{Name}`, calls Application handlers in-process. Razor never injects `BeaconDbContext` and never reads `ClaimsPrincipal`.
- **Worker**: Generic Host. README states it expires sessions, API tokens, password-reset tokens and invites, and recovers stale workstation command leases (requeue idempotent work, fail at-most-once work). It does not launch pipeline sessions or run workstation commands. (`AGENTS.md` describes only the expiry jobs; the recovery location should be verified.)
- **Cli**: `beacon mcp` (stdio) and `beacon client` (TUI + headless daemon). Contains the native agent harness.

DI registration is manual in `Application/DependencyInjection.cs`. Table names are frozen (anchored by `DbSet` property names).

## Main flows

### Command queue (server → device)
The device enrolls, heartbeats and long-polls for commands over outbound HTTPS only. It processes one command at a time; control-lane kinds (`ChatAbort`, `ChatSwitchAgent`, `ChatReplyForm`) are accepted during a running turn. Each kind has a delivery contract (at-most-once or idempotent), a lease and an attempt generation; the stale-lease recovery requeues idempotent work and fails at-most-once work. Completion persists `FailureReason`. Command kinds are described in `WorkstationCommandCatalog`, which verifies complete enum coverage at startup. The catalog is metadata, not an authorization grant.

### Chat
Parts (text, reasoning, tool calls, forms, errors, usage) are posted to the control plane and shown through SSE. The chat signal is process-local by design (single-process topology); a shared transport is needed only when readers and writers run in separate processes.

### MCP
`beacon mcp` provides file and code tools plus control-plane tools. Task workspace tools (`workspace_*`) and attachment tools (`task_list_attachments`, `task_read_attachment`) are task-scoped. Pipeline Actors receive subtask-level grants (`AllowedMcpTools`, `AllowedPaths`), which are enforced client-side only.

### Agent runtime
`NativeAgentRuntime` is the only supported chat and pipeline runtime. There is no runtime selector. `ManualSessionSpawner` resolves the role model and prepares the launch spec (a llama-swap spec only for `LlamaCpp`); it does not spawn a process. Pipeline sessions run as `RunPipelineSession` commands.

### Local models
The model process runs on the workstation client (`ClientLlamaSwap`), not in Web. Proxy status comes from device heartbeat (`DeviceLlamaSwapProxy`). Local model backends and agent templates belong to the user account; applying a template writes that project's role bindings. A project has no single root path: `ProjectRuntime` is `(ProjectId, DeviceId, LocalRoot)`.

## Data

Tenant isolation is two-layered (EF filters + PostgreSQL RLS). `DaemonDevice` is user-owned and not tenant-filtered. Task attachments (metadata and bytes) live in PostgreSQL. `AuditEvents` is append-only with no foreign keys. Details: file 04.

## Deployment and operations

- Kubernetes blue/green for Web; migrations run as a Job. Release tags `v*` build an image with the version and git SHA; the pipeline scans the image and deploys by digest.
- Compose/PostgreSQL is for development and tests only; port 5432 is published to `127.0.0.1`.
- Process logs go to stdout. There is no log-reading UI.
- Product version is `Version` in `Directory.Build.props`; `GET /v1/version` returns `{ version, gitSha }`.

## Tests and CI

xUnit; PostgreSQL integration tests never pass vacuously (without a database they fail; the only sanctioned skip is `BEACON_TEST_SKIP_POSTGRES=1` and it must show `Skipped`). CI checks migrations consistency, formatting, and multi-OS runs. Canonical procedure: `docs/development/test-environment.md`.
