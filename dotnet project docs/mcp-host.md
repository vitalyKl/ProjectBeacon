# Beacon MCP host (stdio)

Local agents talk to Beacon file tools over stdio. HTTP MCP is not shipped.

```
dotnet run --project ProjectBeacon.Cli -- mcp --root <project-root>
```

Or after publish, `beacon mcp --root <project-root>`.

llama-swap is started by `beacon client` on the device, not by the Web host. The client pulls `GET /v1/devices/me/llamaswap-config` and reports proxy status in heartbeat `probeJson.llamaSwapStatus` plus `probeJson.hostLoad` (CPU/RAM/GPU). Backends with `Concurrent` emit a llama-swap `groups.resident` block (`swap: false`, `persistent: true`) so they can stay loaded together; unmarked backends stay in the default swap group. Launch commands for concurrent models must use `${PORT}`.

Local workstation client (outbound HTTPS to the control plane; no inbound port, no WSS file tunnel). In a terminal, `beacon client` with no token opens a Spectre.Console first-run walkthrough and a live dashboard. `--headless` keeps the old stderr loop.

```
dotnet run --project ProjectBeacon.Cli -- client
dotnet run --project ProjectBeacon.Cli -- client --url <api> --token <bcd_…> --headless
dotnet run --project ProjectBeacon.Cli -- client enroll --url <api> --login <user> --password <pass>
```

`BEACON_PROJECT_ROOT` overrides the working directory when `--root` is omitted.

## Tools

- `read_file` `{ path }`
- `write_file` `{ path, content }`
- `apply_patch` `{ path, oldText, newText }` — one exact occurrence; otherwise error, no partial write
- `get_tree` `{ path?, maxEntries? }` — re-scans the working tree; skips `node_modules`, `.git`, `bin`, `obj`, etc.
- `search_code` `{ query, path?, maxMatches? }` — literal substring search over text files, case-insensitive
- `get_changed_scope` `{ path?, maxFiles? }` — changed files from `git status`; the root must be a git repository
- `get_signatures` `{ path?, maxFiles? }` — symbol signatures (classes, methods, functions) from changed files, or from the given path prefixes
- `get_callers` `{ path, symbolName, line }` — single-hop incoming references for a symbol at that file and line
- `hash_range` `{ path, startLine, endLine }` — SHA-256 of an inclusive 1-based line range, as a bare lowercase hex string

## Pipeline and model tools

These tools talk to the database and require Beacon environment:

- `model_bind` `{ role, modelBackendId }` — bind a pipeline role (`planner`, `actor`, `review`) to a model backend
- `model_status` `{}` — list model backends, role bindings and the llama-swap proxy status
- `task_create_subtask` `{ instructions, allowedMcpTools?, allowedPaths? }` — create a subtask on the session task
- `subtask_report_result` `{ subtaskId?, diffRef, summary }` — report the result of an in-progress subtask; Actor sessions default to their assigned subtask ID
- `task_review_verdict` `{ verdict, note, subtaskId? }` — record a review verdict (`approve`, `reopen_subtask`)
- `task_pipeline_status` `{}` — show the pipeline state (subtasks, sessions, verdicts) of the session task

`allowedMcpTools` and `allowedPaths` are comma-separated lists.

All six model/pipeline tools (`model_bind`, `model_status`, `task_create_subtask`, `subtask_report_result`, `task_review_verdict`, `task_pipeline_status`) use the authenticated `/v1` API exclusively. Both `BEACON_API_URL` and `BEACON_API_TOKEN` are required; if exactly one is set, the tool returns a specific configuration error. The MCP process has no direct-database fallback. A failed pipeline read denies the tool instead of skipping the subtask allowlist.

## Trust boundary

The MCP process never opens the application database. Control-plane tools fail closed when API credentials are missing, while local file/index tools remain available. This keeps ProjectBeacon authorization, project scoping, actor capabilities, rate limits and audit behavior on the same API path used by other clients.

All control-plane requests go through the control plane. File tools stay inside `--root` and remain usable without API credentials.

## Actor and capabilities

On the control-plane path the caller is the authenticated principal.

- A user JWT acts as that user.
- A project token (`bcn_`) is limited to its project. Capabilities are `TaskRead`, `TaskWrite`, `SessionDrive`, `ContextRead`, and `Admin` (`ApiTokenCapability`).
- Handlers build `ActorContext` as `(UserId, IsAdmin, IsApiToken)` from that principal. A body user id is not the caller. `finish_work` and force-close copy that principal's user id into the handler's `ActorId`. The HTTP body has no `actorId` field.
- `BEACON_ACTOR_ID` is not enforced. On the local-database path it does not grant API capabilities.

`pipeline_force_close` needs an Admin token when called through the API. `BEACON_WORKER_TOKEN` is only an actor id for finish-work and force-close. It is not a project-admin bearer.

## What MCP is not

`beacon mcp` is not `IAgentRuntime`. The workstation-local runtime implements `IAgentRuntime`: `NativeAgentRuntime` is the default, while `MafAgentRuntime` is an opt-in experimental alternative selected in Workstation settings. Chat prompts and Pipeline role sessions execute through the daemon's selected runtime. Pipeline role sessions are prepared server-side by `ManualSessionSpawner` and delivered as workstation commands. An MCP tool call does not spawn a separate agent turn.

Subtask ID, `AllowedMcpTools` and `AllowedPaths` are stored on the subtask and copied into the actor prompt (`SessionPrompts`). Actor lifecycle tools (`subtask_report_result` and `pipeline_fail_subtask`) accept an omitted `subtaskId`; the stdio server fills it from the session-bound `BEACON_SUBTASK_ID`. An explicitly supplied different ID is rejected. In API-backed MCP mode, `SubtaskScopeGuard` also enforces these lists at the stdio tool boundary: restricted in-progress subtasks limit tool names and requested relative paths, and non-Actor sessions with multiple restricted in-progress subtasks require an explicit `subtaskId`. Empty lists mean unrestricted for that dimension. The pipeline scope is loaded from the API and must be readable before a restricted tool call is allowed.

## Workstation and chat boundary

Device commands run only inside `beacon client` (section below). The Web host does not read the user tree and does not start the model process. Chat prompts execute on the enrolled device. File tools never leave `--root`. The ProjectBeacon MCP server exposes no shell tool, and no HTTP MCP server is included. The native workstation harness has a separate client-side `run_command` tool; it is omitted unless the local `AllowedCommandPrefixes` setting is non-empty. It launches an allowlisted executable directly with argv (never through a shell), uses the selected project directory as its working directory, rejects absolute and parent-traversal path arguments, enforces a timeout and output cap, and starts with a reduced environment.

`beacon client` owns the agent loop on the enrolled workstation. `NativeAgentRuntime` is the default implementation; it composes Beacon's persistent session store, turn coordinator, context builder, model-step runner, provider service, tool catalog, tool coordinator and tool executor. The opt-in experimental `MafAgentRuntime` runs Microsoft Agent Framework Harness over Beacon's existing provider and tool-execution boundary; it delegates nested tool calls through the same Beacon coordinator and executor rather than granting MAF direct filesystem, shell, Git or MCP-executor access. Both runtime paths use the configured Anthropic and OpenAI-compatible provider adapters, plus local models served through the workstation's llama-swap implementation. MAF context compaction remains experimental and separate from the Native retry path. The harness executes locally: the Web/API/Worker processes do not host the agent loop or run project code. There is no `opencode serve` dependency or OpenCode 1.x/2.x compatibility runtime.

## Control-plane tools

These tools call the same `/v1` routes the Web host serves. They need `BEACON_API_URL` (for example `http://127.0.0.1:5083`) and `BEACON_API_TOKEN` (project token `bcn_…` or a user JWT). `BEACON_PROJECT_ID` is the default project. `BEACON_TASK_ID` is the default task for `claim_task`, `context_compile`, `finish_work`, and the `pipeline_*` tools. A missing URL or token returns MCP `isError`; file tools keep working. There is no HTTP MCP server.

Board, backlog, and task detail:

- `list_tasks` `{ projectId?, status? }` — status `Todo`, `InProgress`, `Done`
- `get_task` `{ taskId?, projectId? }`
- `create_task` `{ title, description?, priority?, type?, labelId?, milestoneId?, path?, projectId? }`
- `update_task` `{ taskId, title?, description?, priority?, type?, labelId?, milestoneId?, projectId? }`
- `set_task_status` `{ taskId, status, projectId? }`
- `set_task_substage` `{ taskId, subStage }`
- `claim_task` `{ taskId?, projectId? }`
- `add_task_comment` `{ taskId, content }`
- `set_task_dependencies` `{ taskId, dependentTaskIds }`
- `add_review_notes` `{ taskId, reviewNotes }`
- `list_task_steps` `{ taskId }` / `add_task_step` `{ taskId, title }` / `toggle_task_step` `{ stepId, done }` / `delete_task_step` `{ stepId }`
- `finish_work` `{ taskId?, result, output?, reviewTranscriptRef?, reviewRunId?, review? }` — `result` is `done`, `failed`, `skipped`, or `partial`. `done` requires `reviewRunId` of a completed check-proof review run, plus review notes or output. Optional `review` is `{ reviewerRun, regressionsFound, regressionsFixed }`. The actor is the authenticated principal.

Context, decisions, roadmap, labels, reports:

- `context_compile` `{ taskId?, path?, repoId?, budgetTokens?, includeChangedScope?, includeTreeCapsule?, projectId? }`

`context_compile` forwards these arguments to the API. `path` is repository-relative and requires `repoId`. In Planner/Actor/Review sessions, `taskId` must match the pinned `BEACON_TASK_ID`; it cannot switch tasks. Tree/changed-scope capsules default to the local CodeIndex when the selected RepoId is the MCP workspace project (or no RepoId is supplied); set both flags to false for a different RepoId because the local index cannot be verified against that repository. Handoff capsules are not currently supported.
- `list_context_nodes` / `get_context_node` `{ nodeId }` / `upsert_context_node` / `delete_context_node` `{ nodeId }` / `export_agents_md`

For non-human ContextRead tokens (Planner/Actor/Review), `list_context_nodes` and `get_context_node` expose only `Reviewed` sections; a `NeedsReview` draft is not readable until a Human approves it. Human callers can still inspect pending drafts in the review inbox. Context compile and AGENTS.md export also include only `Reviewed` sections.
- `list_constraints` / `create_constraint` `{ body, kind }` / `activate_constraint` / `reject_constraint`
- `list_decisions` / `record_decision` `{ title, body, context?, consequences? }` / `accept_decision` / `deprecate_decision` / `supersede_decision` `{ decisionId, replacementId }`
- `list_milestones` / `get_milestone` / `create_milestone` / `update_milestone` / `delete_milestone` / `close_milestone` / `reopen_milestone`
- `list_labels` / `match_label` `{ path }` / `add_label_path` `{ labelId, path }`
- `list_reports` / `get_report` `{ reportId }` / `generate_report`

Pipeline actions that the task page has and the six database tools do not:

- `pipeline_start` `{ taskId? }`
- `pipeline_start_actor` `{ subtaskId, taskId? }` — the dispatcher normally starts actors automatically; this manual recovery action is rejected for Actor sessions and subtask-scoped callers
- `pipeline_launch_session` `{ sessionId }`
- `pipeline_fail_subtask` `{ subtaskId?, reason, taskId? }` — Actor sessions default to their assigned subtask ID
- `pipeline_start_review` `{ taskId? }`
- `pipeline_approve` `{ note?, taskId? }` — requires a verified human session; pipeline agent tokens (Planner/Actor/Review) are rejected. Reviewers record `task_review_verdict` and the landing request; a human approves and closes
- `pipeline_force_close` `{ reason?, taskId? }` — API token needs Admin. The actor is the authenticated principal.

Agents page writes that are not `model_bind` / `model_status`:

- `model_upsert` `{ name, backendType, launchCommand, contextSize, ttl, id?, extraFlags?, concurrent? }`
- `model_delete` `{ modelBackendId }`
- `model_unbind` `{ role }`
- `proxy_reload` / `proxy_unload`

Enum values on the wire match the API (`Todo`, `Planner`, `Must`, `Native`). Do not send `write_handoff`. Chat, settings, auth, and device commands stay off this tool list: chat needs a user session, and device commands stay on `beacon client`.

### Environment

| Variable | Required for | Meaning |
| --- | --- | --- |
| `BEACON_API_URL` | control-plane tools, and the API path of the six pipeline/model tools | Base URL of the Web or API host, such as `http://127.0.0.1:5083` |
| `BEACON_API_TOKEN` | same as `BEACON_API_URL` | Bearer token: project `bcn_…` or a user JWT. Not printed |
| `BEACON_PROJECT_ID` | pipeline, model, and project-scoped control-plane tools | GUID of the project this MCP session belongs to |
| `BEACON_TASK_ID` | the four `task_*` / `subtask_*` tools, and the default task for `claim_task`, `context_compile`, `finish_work`, `pipeline_*` | GUID of the session task |
| `BEACON_ACTOR_ID` | none | not enforced; do not use it as actor identity |

Without `BEACON_PROJECT_ID` (or without the connection configuration) the tools return an MCP `isError` result; the server keeps running, and the file tools stay available. The database provider is created lazily on the first database tool call. The llama-swap proxy is only available while a workstation client reports it in heartbeat (`probeJson.llamaSwapStatus`); otherwise `model_status` reports the proxy as unavailable.

For `search_code`, `get_changed_scope`, and `get_signatures`, `path` is a comma-separated list of path prefixes; an empty or omitted value means the whole tree.

Paths are resolved inside the project root. `../` and other escapes are rejected. The native client-side `run_command` is independent of the MCP server and remains disabled by default.

## Workstation client commands

`beacon client` long-polls `GET /v1/devices/me/commands` (device token `bcd_`). Web never executes these on the server.

Kind values are the `WorkstationCommandKind` names. JSON uses those names (`JsonStringEnumConverter` with no naming policy), not snake_case.

| Kind | Current responsibility |
|---|---|
| `Probe` | Read workstation connectivity, installed tools and runtime diagnostics. |
| `ListDir` | List a directory inside the selected project workspace. |
| `Install` | Install only supported workstation tools (Git, Node.js or Docker) through the allowlisted installer. |
| `InitProject` | Create/prepare the selected project directory, optionally initialize Git and merge Beacon ignore rules. It does not write OpenCode configuration. |
| `RetiredAgentConfigApply` | Disabled legacy external-agent configuration command. The daemon rejects it; use current native agent settings. |
| `ScanGguf` | Discover local GGUF model files under the configured models root. |
| `ReloadProxy` / `UnloadProxy` / `SwapModel` | Control the workstation's local model proxy and model residency. |
| `SaveWorkstation` | Persist the workstation's current paths, local model runtime and execution-policy settings. |
| `ChatEnsureSession` / `ChatPrompt` | Ensure a session and execute a prompt through the selected workstation runtime (Native by default; experimental MAF is opt-in). |
| `ChatAbort` / `ChatSwitchAgent` / `ChatReplyForm` | Abort a running turn, switch its Plan/Act agent mode, or answer a pending interactive form through the control lane. |
| `CancelRunningCommand` | Stop one exact in-flight `RunPipelineSession` generation through the control lane. Ordinary `ChatPrompt` cancellation continues to use the existing `ChatAbort` control command. Delivered only to daemons advertising `pipeline-stop-ack-v1`; the original Running command becomes Cancelled only after the matching completion acknowledgement. |
| `RetiredProviderSync` | Disabled legacy external-agent provider synchronization command. The daemon rejects it. |
| `RunEvalTurn` | Execute one evaluation turn through the selected Native or opt-in experimental MAF runtime. EvalPair pins the runtime to both runs and commands, rejects a configured/active heartbeat mismatch before creating runs or queueing commands, and keeps Eval Harness tokens read-only (no pipeline lifecycle or external MCP grants). |
| `ReconcileDesired` | Reconcile the current desired workstation configuration and model-proxy state. |
| `RunReviewCheck` | Run the trusted project review check for the specified review run. The server supplies the trusted command; the caller cannot override it with an arbitrary payload command. |
| `RunPipelineSession` | Execute one Planner, Actor or Review session through the selected workstation runtime (Native by default; experimental MAF is opt-in). Created only by trusted Pipeline lifecycle handlers; the generic user-facing device-command enqueue endpoint rejects this kind. |
| `CheckClientUpdate` / `UpdateClient` | Check and install a signed-off workstation client release. |
| `GitSync` | Inspect or fast-forward the configured project repository under project Git policy. |
| `ApplyProposalPatch` | Apply an approved documentation-only proposal patch under the server-authorized path/hash policy. |
| `GitLand` | Execute the server-authorized Preview, Execute or Revert stage for a verified task-branch landing. |
| `ReleasePrepare` | Prepare or verify a release candidate and its configured version projections. It does not create the publication tag. |
| `PublishRelease` | Create the explicitly approved immutable release tag, observe the matching workflow and verify the configured production version/SHA endpoint. |

The persisted enum is exhaustively classified by `WorkstationCommandCatalog`. The two retired legacy commands remain represented for compatibility but have `Enabled = false` and are rejected by the daemon.

The heartbeat capability `pipeline-stop-ack-v1` is required before the server may enqueue the new `CancelRunningCommand` enum. This prevents older clients from claiming a control row they cannot deserialize. The generic user-facing device-command enqueue endpoint rejects this control kind; only trusted server cancellation workflows create it. The completion endpoint accepts `Cancelled=true` only for a Running `RunPipelineSession` with a matching server-issued stop row bound to the same project, device, command id and generation; the stop row may be Pending, Running or Succeeded so a late acknowledgement remains valid if the idempotent control request was requeued. The daemon sends that acknowledgement only after the agent turn exits and managed-service shutdown is confirmed. If any managed service reports `stop-failed`, the daemon does not acknowledge cancellation; the original row remains Running for at-most-once recovery. When a running command is bound to an older daemon, Beacon revokes its command-bound Harness token and leaves the original command Running with an explicit unconfirmed-stop diagnostic; it does not claim that the local process stopped or advance the FIFO Planner/Review/Actor queue. The at-most-once recovery path eventually fails that stale generation and then retries normal queue dispatch. The queue dispatcher itself checks for Running commands by pipeline role, so human Actor result/failure and Review reopen handlers cannot bypass the wait. Manual `LaunchSession` and `RetryPipelineSession` also reject new sessions while any previous Pipeline command for the task remains Running; `RestartPipeline` is blocked until those commands are acknowledged or recovered.

`RunReviewCheck` is not currently a stop/ack participant because its executor runs in the main daemon lane. Pipeline cancellation cancels Pending check commands and fails their ReviewRun; a Running check remains Running with an explicit diagnostic until normal completion or at-most-once Recovery. Do not treat its server-side cancellation request as local process termination.

Delivery semantics per kind (idempotent vs at-most-once vs reconcile-backed) are fixed in [command-delivery-semantics.md](command-delivery-semantics.md), with the code source of truth in `CommandDelivery` (`ProjectBeacon.Application/Devices`).

Do not add an inbound listen port on the device. Do not use the flagged-off WSS sidecar tunnel.

## External agent clients with Beacon MCP

When an external agent client exposes its own file tools, disable those tools for a Beacon-managed project session and use the Beacon MCP workspace tools as the controlled file surface. Client-specific configuration varies; do not copy an external-client policy into Beacon's Native or MAF runtime, which has its own workstation-local tool catalog and execution policy.

Grok (`~/.grok/config.toml`), stdio only:

```toml
[mcp_servers.beacon]
command = "dotnet"
args = ["run", "--project", "ProjectBeacon.Cli", "--", "mcp", "--root", "."]
enabled = true
```

Do not add an HTTP/SSE Beacon MCP server.
