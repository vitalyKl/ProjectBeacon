# ProjectBeacon

.NET 10 LTS project operating system for mixed human + agent development. Blazor Server + MudBlazor on `:5083`. Agents use stdio `beacon mcp`, not HTTP MCP. The workstation client (`beacon client`) talks outbound HTTPS to the control plane; the Web host does not read the user's disk.

Product operating model: `docs/saas-operator-foundation.md` (SaaS operator, alpha access and future billing contracts); `docs/control-plane-access.md` (separate operator host, login, and route boundary). Authoritative engineering docs: `dotnet project docs/ProjectBeacon-master-roadmap-v1.md` (execution entrypoint), `dotnet project docs/ProjectBeacon-design-doc-v3.md` (architecture), `dotnet project docs/ProjectBeacon-code-review-roadmap-v3.md` (backend/quality), `dotnet project docs/ProjectBeacon-Hardening-Roadmap.md` (security/hardening), and `dotnet project docs/ProjectBeacon-ui-ux-review-roadmap-v1.1.md` plus `UI Design Migration Specification.md` (UI). `ProjectBeacon-authorization-matrix.md` records current authorization behavior and the full route appendix; `ProjectBeacon-authorization-target-matrix.md` records approved target policy. `ProjectBeacon-endpoint-classification.md` explains actor filters and token capabilities; the live route-policy inventory is generated from endpoint metadata and checked by `EndpointAuthorizationInventoryTests`. Process contract: `AGENTS.md`. Historical plans are in `archive/docs/` and are not requirements.

## Local development database

ProjectBeacon is being developed as a hosted multi-tenant SaaS. Customer self-hosted deployments are not a supported product path. The Compose/PostgreSQL setup below is for local development and tests only.

1. Copy `.env.example` to `.env` and set `POSTGRES_PASSWORD` and/or `ConnectionStrings__Default`, `BOOTSTRAP_ADMIN_TOKEN`, the separate `ADMIN_RECOVERY_TOKEN`, `JWT__Secret`, and `CONTROL_HOST=control.localhost`.
2. Start Postgres: `docker compose up -d` (or let `DockerPostgresHelper` start it on first Web run). Both use image `postgres:16-bookworm`, container `beacon-postgres`, and the named volume `pgdata` mounted at `/var/lib/postgresql/data`. Port `5432` is published to `127.0.0.1` only — connections come from the host; remote clients are not supported.
3. `dotnet run --project ProjectBeacon.Web --launch-profile http` — Web loads `.env` from the repo root.
4. Open the customer application at `http://localhost:5083/` and sign in at `/login`. Open the separate Control Plane at `http://control.localhost:5083/control/login`; create the first administrator at `/control/bootstrap` when required. Break-glass recovery at `/control/recover` requires the independent `ADMIN_RECOVERY_TOKEN` and is unavailable on the customer host.
5. Users: `/register` requires an operator-issued organization or project invitation. Public self-service registration is disabled for the SaaS alpha. Invitation links use `bci_` tokens and are emailed when `MAIL__*` is set. Forgot password is `/forgot` → `/reset`.
6. Product version is centrally defined in `Directory.Build.props`. `GET /v1/version` returns `{ version, gitSha }`. The drawer footer shows `Beacon v` plus that version.

**Postgres roles.** The application connects as `beacon_app` (`NOSUPERUSER NOBYPASSRLS`); migrations run as the superuser `beacon`. At Web startup (and in the k8s migrate Job) `EnsureAppRoleAsync` idempotently creates the runtime role and grants privileges. A fail-closed role guard then verifies the **actual** connected role via `pg_roles`/`current_user`: in **Production** the Web host, the Worker, and the migrate Job refuse to start (the Job fails) if the application role has `SUPERUSER` or `BYPASSRLS`, or if the role cannot be verified. In Development/Testing the guard logs a warning and continues.

**Migrating from an old configuration** where `ConnectionStrings__Default` pointed at the superuser `beacon` (the application ran with RLS bypassed):

1. As the superuser, create the runtime role once: `CREATE ROLE beacon_app LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD '<password>';`
2. Point `ConnectionStrings__Default` at `beacon_app` (keep `ConnectionStrings__Migration` on `beacon`).
3. Start the Web host or run the migrate Job — `EnsureAppRoleAsync` grants schema/table/sequence privileges to `beacon_app`.

The order matters: while `Default` still points at the superuser login, role bootstrap is skipped (logins match) and Production startup is refused by the role guard — that refusal is the intended fail-closed behavior until steps 1–2 are done.

Customer navigation follows five product areas: Workspace (Overview, Tasks/Board, Backlog, Pipeline while a task pipeline is active), Project Knowledge (Context, Decisions, Proposal Inbox), Delivery (Delivery overview, Roadmap, Reports), AI & Runtime (Agents, Workstations, Chat, Connections), and Administration (Projects, Create Project, permission-conditional Organization/Billing, Settings). Search remains a global entry point. Desktop drawer, mobile More and Ctrl+K Command Palette use the same group labels. On phones the fixed bottom navigation keeps Overview, Tasks, Inbox and Chat pinned; More contains the remaining destinations without duplicates. `/agents` redirects to `/settings/agents`. `ChatDock` is a global docked chat surface that currently shares much of the `/chat` interaction model; the two entry points are being consolidated. The Command Palette navigates to known destinations; it is not a full-text project search. Language is a cookie (`GET /culture`). Appearance is Dark, Light, or System (`beacon-theme` cookie): header toggles Dark/Light, Settings has all three. `/project/settings` lists projects and can create, rename, and delete the open one (`DELETE /v1/projects/{id}`, project administer). Overview shows current workstation load. UI screens live in `ProjectBeacon.Web/Features/` and call Application handlers. `ProjectBeacon.Worker` expires sessions, API tokens, password-reset tokens, and invites, and recovers stale workstation command leases (requeueing safe idempotent work or failing at-most-once work).

## Tests

Canonical environment setup and test procedures (unit, PostgreSQL integration, Playwright E2E): `docs/development/test-environment.md`. Read it before starting the app or running tests.

## Workstation client

The Web UI never browses the developer machine. A local client enrolls, heartbeats, and runs commands (initialize project files, manage model processes, install tools). Agents and model backends belong to the user; a project only binds a device and a local root.

1. In a terminal, run the first-run walkthrough (URL, sign-in, paths, probe/install, Windows autostart):
   ```
   dotnet run --project ProjectBeacon.Cli -- client
   ```
   Keep that window open. Keys: **S** settings, **P** probe, **R**/**U** llama-swap reload/unload, **A** autostart, **L** log, **O** open Web, **Q** quit.
2. Non-interactive enroll (CI / `--headless`):
   ```
   dotnet run --project ProjectBeacon.Cli -- client enroll --url http://localhost:5083 --login <user> --password <pass>
   dotnet run --project ProjectBeacon.Cli -- client --url http://localhost:5083 --token <bcd_…> --headless
   ```
   Or mint a device in Settings and paste the `bcd_` token (shown once) into the walkthrough or `--token`.
3. Create a project (`/projects/new`), pick the online device, browse its disk, optionally initialize `.gitignore`.
4. Agents: Solo/Pipeline models and MCP catalog apply on the selected device. Settings: models/history paths and winget install (git/node/docker) after Confirm. Mark a backend **Load with others** so llama-swap keeps it resident (`groups.resident`). Agents and Dashboard show CPU/RAM/GPU from the client heartbeat.

The client starts the model process (`GET /v1/devices/me/llamaswap-config`), not the Web process. `UseOwnSwapper` uses the in-client swapper; otherwise the client launches external llama-swap. Concurrent backends must use `${PORT}` in the launch command.

## Agent MCP

```
dotnet run --project ProjectBeacon.Cli -- mcp --root .
```

See `dotnet project docs/mcp-host.md`. Hosted clone, outbound WSS, HTTP MCP, and `write_handoff` are not shipped.

## Kubernetes

Blue-green for the Web host: `deploy/README.md`. Tag `v*` builds `ghcr.io/<org>/projectbeacon-web` with `BEACON_VERSION` from the tag (`v1.2.3` → `1.2.3`) and `BEACON_GIT_SHA`. The workstation client is published as self-contained release assets for Windows, Linux, and macOS. Press `D` in the client TUI, or use **Settings → Workstations → Daemon updates** in Web.
