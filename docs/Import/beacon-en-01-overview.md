# ProjectBeacon — overview

## What it is

ProjectBeacon is a project operating system for mixed human + agent development. It keeps tasks, a living project brief (Context), decisions and constraints, a task pipeline (planning → execution → review), chat with an agent, and local-model management. Agents use it through a stable MCP + OpenAPI surface.

Repository: `vitalyKl/ProjectBeacon`, branch `main`. Version 0.7.5.2 (8 Nov 2026).

## Product model

- A **hosted, multi-tenant SaaS** run by a single service operator, who provisions and supports customer organizations.
- Customer self-hosted deployments, self-host licensing, offline activation and per-installation billing are out of scope.
- The first external release is an **operator-managed alpha**: public self-service registration is disabled; a customer gets an organization invitation from the operator and creates the first user through it. The same organization later becomes a paying production customer (it is never recreated).
- Main customer profile: a solo developer or a small team.

## What it does not do

- The server, API, Web and Worker do not execute user project code and do not host coding agents.
- The local `beacon client` may run the native agent harness, only on the enrolled workstation owner's machine.
- Not shipped: hosted clone, outbound WSS tunnel, HTTP MCP, `write_handoff` (use `finish_work`), two-way GitHub sync (import-only), embeddings/RAG as the primary code retrieval path, bidirectional watch-sync of `AGENTS.md`.
- Context does not list what to do next; the board and roadmap are the queue.

## Stack

- .NET 9 (SDK 10 pinned in `global.json`), Blazor Server + MudBlazor (no new UI kit), thin minimal API `/v1`, EF Core + Npgsql (stays on the 9.0.x line) + PostgreSQL 16.
- CLI `beacon` (`ProjectBeacon.Cli`): stdio MCP (`beacon mcp`) and workstation client (`beacon client`).
- `ProjectBeacon.Worker`: background jobs.
- Localization: en (first), ru, de, ja, zh via `IStringLocalizer<Web>`.
- Deployment: Kubernetes blue/green for the Web host (`deploy/README.md`); the schema migration runs as a Job (`BEACON_MIGRATE_ON_START=false` in production pods). The workstation client ships as self-contained release assets for Windows, Linux and macOS.
- Projects: Domain, Application, Infrastructure, API, Web, Worker, Cli, each with its own xUnit test project.

## Web navigation (drawer)

Operate (Overview, Tasks, Pipeline while a task runs) · Intelligence (Agents at `/settings/agents`, Workstations, Context, Chat) · Govern (Projects at `/project/settings`, Settings). Backlog and Roadmap stay reachable from the command palette and direct routes. Anonymous `/` is the product landing page. Theme: Dark, Light or System.

## Glossary

| Term | Meaning |
|---|---|
| Org | Tenancy unit: contains projects and members. An organization's lifecycle, entitlement and subscription are separate concerns |
| Project | Project inside an Org; the main isolation boundary |
| Task / Subtask | Work item; subtask is executed by an Actor session |
| Pipeline stages | None, Planning, Executing, Reviewing, Approved, ReopenedForRevision, Closed, Cancelled |
| Session roles | Planner, Actor, Review |
| Session statuses | Ready, Active, WaitingForUser, Closed, Failed |
| TaskKind | Task type with phases; built-in `Default`: understand → do → check |
| Task workspace | Per-task sections (reports, notes) written by agents, the server and humans; read through `workspace_*` MCP tools |
| Agent profile | Named behaviour preset for a subtask (instruction, mode, tools, path policy, command policy); built-in set plus per-user overrides |
| Decision / Constraint | Project decision (ADR) / rule agents must follow |
| Device (workstation) | Machine running `beacon client`; owns the working tree, harness, provider credentials in memory and the model process |
| Command | Job queued for a device (`WorkstationCommandKind`), for example `ChatPrompt`, `RunPipelineSession` |
| NativeAgentRuntime | The only supported agent runtime: the agent loop lives in `beacon client` |
| llama-swap | Local model swapper; `UseOwnSwapper` selects the in-client implementation |
| `beacon mcp` | stdio MCP server used by agents; talks to the control plane through `/v1` |
| Tokens | `bcn_` project/org API, `bcd_` device, `bci_` invitation, `bcr_` password reset; all stored as SHA-256 hashes |
| Capability | API-token right: ContextRead, TaskRead, TaskWrite, SessionDrive (declared, not enforced anywhere), Admin |
| RLS | PostgreSQL row-level security, the second layer of tenant isolation |
| Operator | The service owner administering the SaaS; `AdminActor` is the verified operator identity |
| Entitlement | What product capabilities and limits an organization currently has (source: AlphaProgram, Subscription, Complimentary, OperatorOverride) |
| Audit event | Row in the append-only `AuditEvents` journal |
