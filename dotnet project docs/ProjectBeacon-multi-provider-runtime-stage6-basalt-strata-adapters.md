# Stage 6 — Basalt and Strata runtime adapters

Status: design artifact for the stage-6 implementation commits (TZ §7.4, §7.5, §7.7, §8, §18).
Source engines: `jesdga95/basalt` (MIT), `Niko1221/Strata` (MIT). Contracts below were confirmed
from those repositories' public docs (README, docs/api.md, docs/running.md, docs/metrics.md,
AGENTS.md); neither engine is installed on the development machine, so every adapter behavior
that the docs do not confirm stays fail-closed and is listed in §7.

## 1. Confirmed engine contracts

### 1.1 Basalt

- Binary: `basalt` / `basalt.exe` (release archives ship `bin/basalt` plus a Python serve layer).
  `basalt --version`, `basalt doctor`, `basalt config check <file>`.
- Start: `basalt serve --config <file>` (documented path). Flags confirmed in docs:
  `--port`, `--host`, `--api-key`, `--health-loading 503`, `--web-port`, `--web-host`,
  `--max-context`, `--max-running N`, `--kv-pool`, `--vision`, `--idle-sleep`,
  `--conversation-cache-mib`, `--vram-reserve-mib`, `--ram-reserve-mib`, `--resident-budget-gib`.
- Config file (version 2):
  `{"version":2,"models":[{"model":"<pack path>","alias":"<name>","gpu":0,"kv":"int8","max-context":8192}],"server":{"port":8080}}`.
  Relative paths resolve from the config file's directory.
- Readiness: `/health` (and `/api/health`) answers while weights load; `"loaded": true` means
  ready. With `--health-loading 503` it answers 503 with `progress`, `message`, `Retry-After`
  during a load. A refused start-up config exits with code 78; a failed start-up load ends the
  server; later load failures retry after 15 s.
- Inference: OpenAI (`/v1/chat/completions`, `/v1/completions`, `/v1/responses`, `/v1/models`)
  and Anthropic (`/v1/messages`) APIs, plus llama.cpp/KoboldCpp compatibility routes.
- Model control routes (confirmed): `/v1/load`, `/v1/unload`, `/load`, `/unload`, `/sleep`,
  `/wake`, `/pause` (body `{"unload":true}` releases GPU; `/wake` resumes), `/v1/vram`,
  `/v1/cache/clear`, `/v1/trace`. Control routes refuse with `409 busy`, `501 unsupported`,
  `503 no ram|not loaded`, `404` unknown model.
- Metrics: `/metrics` — JSON, or Prometheus text with `?format=prometheus` / `Accept`.
  Confirmed series: `basalt_gpu_memory_used_bytes{gpu,name}`, `basalt_gpu_memory_total_bytes`,
  `basalt_requests_running`, `basalt_requests_waiting`, `basalt_kv_cache_used_tokens`,
  `basalt_kv_cache_capacity_tokens`, `basalt_ram_experts_bytes`,
  `basalt_expert_lookups_total{tier}`, high-water marks (`*_peak`). Also `/props`, `/slots`,
  `/status`, `/v1/status`.
- No documented HTTP shutdown route: process stop is terminate-with-timeout then force
  (the `LlamaServerBackend` pattern). VRAM release without stopping the process uses
  `POST /pause {"unload":true}` / `POST /v1/unload`.
- API key: `--api-key` guards both ports (`Authorization: Bearer` / `x-api-key`).

### 1.2 Strata

- Terminal CLI: the `strata` command (`strata.py`, `strata_cli/`, `strata_control/`). Agents use
  this part; the desktop app is for humans. App 0.2.44 / engine 0.1.96 at the time of writing.
- Start (non-interactive, confirmed): `strata launch --family <f> --model <m> --yes --no-tui
  --port <n> --output json` — downloads engine and model if needed, starts the server, prints
  the addresses and returns; the server keeps running detached from the CLI.
- Dry run: `strata launch --plan --family qwen --model q2_0` changes nothing.
- Lifecycle: `strata launch --status` (what is serving), `strata launch --stop` (stop),
  `strata launch --show-key` (API key). All flags: `strata launch --help`.
- Confirmed flags: `--family`, `--model-path` (files the user already has), `--data-dir`,
  `--context 32k|64k|128k`, `--vision off|on|gpu|cpu`, `--parallel N`, `--gpu 0,1`,
  `--access local|lan|cloudflare|tailscale`, `--port`, `--api-key-env NAME`, `--new-key`,
  `--save-preset NAME`, `--output json`, `--no-tui`, `--yes`, `--plan`, `--status`, `--stop`,
  `--show-key`, `--no-api-key`.
- Inference: Python serve layer with an OpenAI- and Anthropic-compatible API plus a web page.
- MCP server: `docs/MCP_SERVER.md` offers the same steps as tools (not used by Beacon adapters).
- The server process is detached: Beacon manages through the CLI (`--yes --no-tui`, `--stop`),
  it does not hold a process handle. This is still ManagedLocal in TZ terms — the CLI is the
  engine's official management contract.

## 2. Current architecture (stage-4 baseline)

- `IModelBackend` (Cli/Client/ModelSwapping): Name, Endpoint, State, Error, WorkingSetMb,
  ActualVramMb, EstimatedVramMb, VramFootprintMb, StartAsync(spec), StopAsync, HealthCheckAsync.
- `LlamaServerBackend` is the only implementation: FSM, crash supervision (max 5 restarts,
  1–16 s backoff), port-busy probe, VRAM via `ReadProcessVramMb`/nvidia-smi, `VramEstimate`
  from the gguf file size (or context/1024 fallback).
- `RuntimeModelSpec`: Name, LaunchCommand, ContextSize, TtlSeconds, ExtraFlags, Residency
  (Exclusive/Resident/OnDemand/Attached — TZ §8.2 already implemented), MaxConcurrentRequests.
  No engine discriminator today.
- Factory: `ClientLlamaSwap.Own.cs:220` constructs `LlamaServerBackend` unconditionally.
- Wire: `LlamaSwapConfigModelWire` {Name, LaunchCommand, ContextSize, Ttl, ExtraFlags,
  Concurrent}; `DaemonLlamaSync.ToRuntimeSpecs` maps through `RuntimeModelSpec.FromLegacy`.
- Control plane: `GetLlamaSwapConfigHandler` filters `BackendType == LlamaCpp` only;
  `ISessionSpawner.SessionFrom` sends non-LlamaCpp backends to provider/model refs (no process);
  `LlamaSwapConfigGenerator.BuildCommand` is llama.cpp-specific (`--ctx-size`, `--jinja`).
- Scheduler: `ModelExecutionScheduler` treats Attached like Resident for lock contention
  (lines 42/75/84); `ClientLlamaSwap.Own.TickCoreAsync` starts only Resident and the one
  Exclusive swap model — Attached specs are routed but never process-managed (TZ §7.7).
- `ModelBackendType` {FreeToken, LlamaCpp, OpenAiCompatible}; `ExecutionLocation`
  {ManagedLocal, AttachedLocal, Remote} (provider connections).

## 3. Design

### 3.1 Engine discriminator on the wire and in the spec

- `ModelBackendType` gains `Basalt` and `Strata` (Domain enum; additive, no migration needed —
  stored as int, existing rows keep their values).
- `DeviceModelConfigDto` / `LlamaSwapConfigModelWire` gain `Engine` (string:
  `llama.cpp` | `basalt` | `strata`; default `llama.cpp` so pre-stage-6 clients and the legacy
  YAML path are unaffected — additive wire rule from stage-5 inventory §2).
- `RuntimeModelSpec` gains `Engine` (Cli-local enum `RuntimeEngine` mapped from the wire
  string; unknown strings fall back to `LlamaCpp` — fail-closed for old control planes).
- `DaemonLlamaSync.ToRuntimeSpecs` maps the wire `Engine` onto the spec.

### 3.2 Control plane

- `GetLlamaSwapConfigHandler` includes `Basalt` and `Strata` rows in `models` (filter becomes
  `LlamaCpp or Basalt or Strata`); the legacy YAML field keeps carrying LlamaCpp rows only
  (llama-swap shape is meaningless for the other engines).
- `ISessionSpawner.SessionFrom`: Basalt/Strata become process models like LlamaCpp (spawn a
  spec, not a provider ref). The llama-specific `--no-reasoning-preserve` suffix stays
  LlamaCpp-only.
- `ILlamaSwapCatalog.BuildLaunchSpec` dispatches by engine:
  - LlamaCpp: unchanged (`BuildCommand`).
  - Basalt: the entity `LaunchCommand` names the binary (`basalt` or a full path); the adapter
    receives `Name`, `ContextSize`, pack path (from ExtraFlags entry `--model <path>` or a
    dedicated convention — see §7 Q1) and generates the config file client-side. The server
    side emits `basalt serve --config ${BEACON_CONFIG} --port ${PORT}` style template only if
    §7 Q1 resolves; otherwise the raw LaunchCommand passes through with `${PORT}` substitution.
  - Strata: the entity `LaunchCommand` holds the `strata launch` invocation template
    (`strata launch --family qwen --model q2_0 ${PORT_FLAG}`); the adapter appends
    `--yes --no-tui --output json --port <port>` and runs it to completion.
- UI (`BackendDialog.razor`): new backend types with per-engine hint text; resx keys in all
  five locales (parity rule).

### 3.3 Client adapters

- `BasaltBackend : IModelBackend` (Cli/Client/ModelSwapping):
  - Start: write `basalt_config.json` (version 2; models[0] = {model: pack, alias: Name,
    max-context: ContextSize}; server.port = assigned port) into a per-model cache dir under
    the workstation data dir; launch `basalt serve --config <file>` via the same process
    plumbing as `LlamaServerBackend` (CommandLineSplit, port-busy probe, SkipRealProcess test
    seam, FakeHealthyProcess seam).
  - Readiness: poll `/health` until `loaded: true` (or 503-with-progress mode); timeout fault.
  - Stop: terminate with graceful timeout then force (no documented HTTP shutdown route);
    optionally `POST /v1/unload` first when the caller only wants VRAM back.
  - Metrics: `/metrics?format=prometheus` → `basalt_gpu_memory_used_bytes` sum → ActualVramMb;
    `VramFootprintMb` = actual when > 0 else estimate (existing "est " convention).
  - Supervision: same FSM/restart/backoff pattern as `LlamaServerBackend`; exit code 78
    (refused config) is a permanent fault, not a restart candidate.
- `StrataBackend : IModelBackend`:
  - Start: run the CLI to completion (`--yes --no-tui --output json --port <port>`); parse the
    JSON result leniently (log raw output on parse failure); then poll the endpoint.
  - Readiness: `strata launch --status` + endpoint probe (OpenAI `/v1/models` or the address
    the CLI printed). Exact health route unconfirmed — §7 Q3.
  - Stop: `strata launch --stop` (engine's official contract); never kill a detached process
    Beacon does not own.
  - Metrics: `--status` output + estimate; no Prometheus confirmed — §7 Q3.
- Factory dispatch in `ClientLlamaSwap.Own.TickCoreAsync` by `spec.Engine`:
  LlamaCpp → `LlamaServerBackend`, Basalt → `BasaltBackend`, Strata → `StrataBackend`.
  Port assignment (`AssignPort`, `${PORT}`) and the resident/swap group rules are unchanged —
  both engines join the same shared queue and VRAM admission (TZ §18 exit criterion).

### 3.4 AttachedLocal (TZ §7.7)

- An Attached spec is never started, stopped, or restarted by Beacon (already true: TickCore
  ignores Attached for process management).
- Endpoint check: Beacon probes the model endpoint and records capabilities (health state in
  the status wire) without owning the process.
- Concurrency: `MaxConcurrentRequests` limits requests through the Beacon local queue; the
  scheduler already lets Attached/Resident through without the exclusive lock.
- Resources: consumption is observable, never promised free (`VramFootprintMb` stays 0 for
  Attached; status reports "attached" state).
- UI: the workstation model list shows `Attached / unmanaged` for Attached rows (explicit
  TZ requirement).
- Wiring an attached endpoint today goes through an `AgentProviderConnection` with
  `ExecutionLocation.AttachedLocal` (OpenAI-compatible routing already works); stage 6 adds
  the engine-flavored probe (Basalt `/health` `loaded`, Strata `--status`) when the wire
  carries an endpoint for attached models — §7 Q4.

### 3.5 Resource estimates (TZ §8.3)

- `VramEstimate.FromSpec` becomes engine-aware: Basalt — pack file size (`.basalt`) when the
  path resolves, else context-based; Strata — context-based (pack sizes are published but not
  locally resolvable); actual metrics win whenever reported (existing actual-vs-est rule).
- Admission keeps using `TryAdmitAsync(ReservedExcept(name) + cost)`; the estimate is a
  forecast, never presented as a measurement (TZ §8.3).

## 4. Sub-stage plan

- **6b** Domain + control plane: enum values, wire `Engine` field, config handler filter,
  `ISessionSpawner`, catalog dispatch, UI dialog + resx ×5, handler tests.
- **6c** Client adapters: `RuntimeEngine`, spec field, factory dispatch, `BasaltBackend`,
  `StrataBackend`, port/`${PORT}` handling, supervision seams, adapter tests (fake HTTP +
  CLI stub seams mirroring `SkipRealProcess`).
- **6d** AttachedLocal: probe, concurrency limit verification, status/UI labeling, tests.
- **6e** Metrics + estimates: Basalt `/metrics` parsing, Strata status parsing, engine-aware
  `VramEstimate`, admission tests.
- **6f** Docs + acceptance: AGENTS.md pitfalls/commands, living docs where they describe the
  runtime, TZ §18 checklist verification, full test sweep.

## 5. Acceptance checklist (TZ §17/§18 stage 6)

- [ ] Basalt adapter starts/stops/health-checks through the confirmed contract (§1.1).
- [ ] Strata adapter starts/stops/health-checks through the confirmed CLI contract (§1.2).
- [ ] ManagedLocal and AttachedLocal both supported; Attached never process-managed (§7.7).
- [ ] Engine-specific configuration parameters applied (Basalt config file; Strata launch
      flags; ExtraFlags pass-through for the rest).
- [ ] Metrics and resource estimates reported; actual-vs-estimate labeling preserved.
- [ ] Both engines participate in the shared queue and VRAM admission (TZ §18 exit).
- [ ] Additive wire: pre-stage-6 clients unaffected (`Engine` defaults, legacy YAML unchanged).
- [ ] No user-machine paths hardcoded (TZ §7.5); no invented lifecycle commands (§7 Q-list).
- [ ] UI shows `Attached / unmanaged` for attached models.

## 6. Non-goals

- FreeToken classification (§7.6) — separate concern, not stage 6.
- ChatSession/MAF/Pipeline execution gateway integration — stage 7.
- Cross-provider E2E — stage 7.
- Installing or benchmarking the engines on the development machine (no Blackwell GPU here);
  adapter correctness is verified through contract-shaped fakes and unit tests, and the
  report says what was not run against real engines.

## 7. Open questions (fail-closed until confirmed against an installed version)

- **Q1 Basalt pack path:** where the `.basalt` pack path lives on the entity (ExtraFlags
  `--model` convention vs a dedicated field). Decision: parse a `--model <path>` ExtraFlag /
  LaunchCommand token client-side; no schema change until the UI needs it.
- **Q2 Basalt config generation location:** server-side template vs client-side file write.
  Decision: client-side write (paths are workstation-local; TZ §7.5 forbids machine-specific
  paths in code/migrations/defaults).
- **Q3 Strata health/metrics endpoints:** the OpenAI/Anthropic API is confirmed; a dedicated
  `/health`-style route and any metrics endpoint are not. Decision: probe the printed address
  (`/v1/models`) + `strata launch --status`; no Prometheus parsing until confirmed.
- **Q4 Attached endpoint wire field:** whether attached local endpoints travel on the model
  wire or stay on provider connections. Decision for 6d: keep provider connections as the
  attached routing path; the model wire gains `Endpoint` only if 6d needs engine-flavored
  probing of attached models.
- **Q5 Strata `--output json` result shape:** field names unconfirmed. Decision: lenient
  parse (address/key by common names), log raw output on failure, never crash the adapter.
- **Q6 Strata PLE / expert profile / expert cache / prefill flags (TZ §7.5):** exact flag
  names not confirmed in the docs read. Decision: pass through via ExtraFlags without
  interpretation; document that these ride the generic pass-through until verified on the
  installed version.