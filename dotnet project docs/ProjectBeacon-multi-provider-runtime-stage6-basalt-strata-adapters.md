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
- `ILlamaSwapCatalog.BuildLaunchSpec` dispatches by engine (the `engine` parameter defaults to
  `"llama.cpp"`, so every existing call keeps its behavior):
  - LlamaCpp: unchanged (`BuildCommand`).
  - Basalt: the entity `LaunchCommand` names the binary plus optional serve flags; the pack
    path rides the `--model <path>` / `--model=<path>` convention token in the launch command
    or the extra flags. The command passes through trimmed; the client adapter owns the rest.
  - Strata: the entity `LaunchCommand` holds the `strata launch` invocation template
    (`strata launch --family qwen --model q2_0`); model-selection flags pass through, the
    adapter re-adds the control form.
- UI (`BackendDialog.razor`): new backend types with per-engine hint text; resx keys in all
  five locales (parity rule).

### 3.3 Client adapters

- `BasaltBackend : IModelBackend` (Cli/Client/ModelSwapping) — implemented in 6c:
  - Plan (`BasaltLaunchPlan.TryBuild`): split the launch command, collect the extra flags,
    resolve the pack path from the `--model` convention token (extra flags scanned after
    command args), strip `--model`, `--config`/`--config=`, `--port`/`--port=` from the serve
    arguments (Beacon owns the config file and the API port), keep everything else.
  - Start: write `{ModelsRoot}/<sanitized name>/basalt_config.json` (version 2; models[0] =
    {model: pack, alias: Name, max-context: ContextSize when > 0}; server.port = assigned
    port) under `WorkstationSettings.DefaultModelsRoot` (`%LOCALAPPDATA%/ProjectBeacon/models`), then
    launch `<exe> <kept args> --config <file>` via `ProcessRunner.TryStart` with the
    `SkipRealProcess` and `PortHolderProbe` seams. A missing pack path is a fail-closed fault
    — Beacon never invents one (TZ §7.5).
  - Readiness: poll `/health` until the JSON body reports `"loaded": true` (503 or an
    unparsable body is not ready); `HealthPollDelay` 1 s, `HealthTimeout` 5 min (weights load
    behind a live page), both injectable for tests.
  - Stop: `ProcessControl.KillAsync` (no documented HTTP shutdown route); the footprint and
    the permanent-fault flag reset.
  - Exit code 78 (refused config) is a permanent fault: no supervision restart, and the next
    start is refused until an explicit stop resets it.
  - Supervision: the `LlamaServerBackend` FSM/restart/backoff pattern (max 5, 1–16 s), minus
    the port-busy branch, plus the 78 rule.
  - Metrics: 6e — `/metrics?format=prometheus` → `basalt_gpu_memory_used_bytes` sum →
    ActualVramMb; until then the footprint is the estimate (existing "est " convention).
- `StrataBackend : IModelBackend` — implemented in 6c:
  - Plan (`StrataLaunchPlan.TryBuild`): split the launch command, strip the control verbs and
    value flags Beacon must own (`--yes`, `--no-tui`, `--output[=]`, `--port[=]`, `--plan`,
    `--status`, `--stop`, `--show-key`), keep the model-selection flags, append
    `--yes --no-tui --output json --port <Port>`.
  - Start: run the CLI to completion via `ProcessRunner.RunAsync` (`LaunchTimeout` 60 min —
    the first launch downloads the engine and pack); non-zero exit or timeout is a fault with
    a stderr excerpt; the launch JSON is logged leniently (first address-like property or a
    raw excerpt, never a failure — §7 Q5). Readiness: poll `http://127.0.0.1:<Port>/v1/models`
    (`HealthPollDelay` 1 s, `HealthTimeout` 2 min).
  - Ready but not answering: fault, and the next configuration tick relaunches through the
    CLI. No process handle is held, so there is no supervision loop.
  - Stop: `strata launch --stop`, best effort (a server that already died answers non-zero);
    never kill a detached process Beacon does not own.
  - Metrics: 6e — `--status` output + estimate; no Prometheus confirmed — §7 Q3.
- Factory dispatch in `ClientLlamaSwap.Own.TickCoreAsync` by `spec.Engine`:
  LlamaCpp → `LlamaServerBackend`, Basalt → `BasaltBackend`, Strata → `StrataBackend`.
  Port assignment (`AssignPort`, `${PORT}`) and the resident/swap group rules are unchanged —
  both engines join the same shared queue and VRAM admission (TZ §18 exit criterion).

### 3.4 AttachedLocal (TZ §7.7)

- An Attached spec is never started, stopped, or restarted by Beacon (already true: TickCore
  ignores Attached for process management). **6d:** regression test
  `TickAsync_AttachedSpec_IsRoutedButNeverProcessManaged` pins it.
- Endpoint check: Beacon probes the model endpoint and records capabilities (health state in
  the status wire) without owning the process. Deferred with §7 Q4: attached endpoints travel
  as provider connections, and the connection routing path already exercises the endpoint on
  every request; an engine-flavored probe needs a wire field 6d must not add.
- Concurrency: local models already enforce the spec's explicit counts through the scheduler —
  an Exclusive row maps to one in-flight request (the swap write lock is held across the
  request), Resident maps to no explicit limit. Attached/remote rows have no limit source
  today (connections carry no concurrency field); TZ §7.7 marks the limit as permitted
  ("можно"), so 6d adds no new mechanism and no invented field.
- Resources: consumption is observable, never promised free (`VramFootprintMb` stays 0 for
  Attached; status reports "attached" state).
- UI: **6d** — the connection list and the edit dialog label the `AttachedLocal` location
  `Attached / unmanaged (workstation)` in all five locales (explicit TZ requirement).
- Wiring an attached endpoint today goes through an `AgentProviderConnection` with
  `ExecutionLocation.AttachedLocal` (OpenAI-compatible routing already works).

### 3.5 Resource estimates (TZ §8.3)

- `VramEstimate.FromSpec` is engine-aware (6e): the model file resolves from the launch
  command for every engine, and for Basalt also from the extra flags (the `--model` pack
  convention); Strata stays context-based (pack sizes are published but not locally
  resolvable); actual metrics win whenever reported (existing actual-vs-est rule).
- Basalt metrics (6e): `BasaltBackend` reads `/metrics?format=prometheus`, sums the exact
  `basalt_gpu_memory_used_bytes` samples (the `*_peak` variants are excluded), and refreshes
  `ActualVramMb`/`VramFootprintMb` on every health pass. Strata has no confirmed metrics
  source (§7 Q3): its actual measurement stays 0 and the estimate stays in charge.
- Admission keeps using `TryAdmitAsync(ReservedExcept(name) + cost)`; the estimate is a
  forecast, never presented as a measurement (TZ §8.3).

## 4. Sub-stage plan

- **6b** Domain + control plane: enum values, wire `Engine` field, config handler filter,
  `ISessionSpawner`, catalog dispatch, UI dialog + resx ×5, handler tests.
- **6c** Client adapters: `RuntimeEngine`, spec field, factory dispatch, `BasaltBackend`,
  `StrataBackend`, port/`${PORT}` handling, supervision seams, adapter tests (fake HTTP +
  CLI stub seams mirroring `SkipRealProcess`).
- **6d** AttachedLocal: never-process-managed regression test, concurrency verification
  (existing scheduler behavior, no new mechanism — §3.4), status/UI labeling, tests.
- **6e** Metrics + estimates: Basalt `/metrics` parsing, engine-aware `VramEstimate` (Basalt
  pack from the extra flags), actual-vs-estimate footprint rule, tests. Strata metrics stay
  fail-closed until a source is confirmed (§7 Q3).
- **6f** Docs + acceptance: AGENTS.md pitfalls/commands, living docs where they describe the
  runtime, TZ §18 checklist verification, full test sweep.

## 5. Acceptance checklist (TZ §17/§18 stage 6)

- [x] Basalt adapter starts/stops/health-checks through the confirmed contract (§1.1) —
      code + unit tests (6c); on-engine verification stays pending until an installed version
      exists (TZ §7.5).
- [x] Strata adapter starts/stops/health-checks through the confirmed CLI contract (§1.2) —
      code + unit tests (6c); on-engine verification stays pending until an installed version
      exists (TZ §7.5).
- [x] ManagedLocal and AttachedLocal both supported; Attached never process-managed (§7.7).
- [x] Engine-specific configuration parameters applied (Basalt config file; Strata launch
      flags; ExtraFlags pass-through for the rest — PLE/expert flags ride the pass-through
      until verified, §7 Q6).
- [x] Metrics and resource estimates reported; actual-vs-estimate labeling preserved (6e —
      Basalt `/metrics`; Strata estimate-only until §7 Q3 confirms a source).
- [x] Both engines participate in the shared queue and VRAM admission (TZ §18 exit) — both
      engines flow through the same tick/desired set, swap lock, and admission cost as
      llama.cpp (6c/6e tests).
- [x] Additive wire: pre-stage-6 clients unaffected (`Engine` defaults, legacy YAML unchanged).
- [x] No user-machine paths hardcoded (TZ §7.5; config root comes from workstation settings);
      no invented lifecycle commands (§7 Q-list; Strata stop uses the engine's own contract).
- [x] UI shows `Attached / unmanaged` for attached models.

## 6. Non-goals

- FreeToken classification (§7.6) — separate concern, not stage 6.
- ChatSession/MAF/Pipeline execution gateway integration — stage 7.
- Cross-provider E2E — stage 7.
- Installing or benchmarking the engines on the development machine (no Blackwell GPU here);
  adapter correctness is verified through contract-shaped fakes and unit tests, and the
  report says what was not run against real engines.

## 7. Open questions (fail-closed until confirmed against an installed version)

- **Q1 Basalt pack path — RESOLVED (6c):** the `--model <path>` / `--model=<path>` convention
  token in the launch command or the extra flags carries the pack path; `BasaltLaunchPlan`
  resolves it and strips it from the serve arguments. No schema change until the UI needs a
  dedicated field. A missing pack path faults the backend (never invented).
- **Q2 Basalt config generation location — RESOLVED (6c):** client-side write into
  `{ClientStore.DefaultModelsRoot}/<sanitized name>/basalt_config.json` (paths are
  workstation-local; TZ §7.5 forbids machine-specific paths in code/migrations/defaults).
- **Q3 Strata health/metrics endpoints — PARTIALLY RESOLVED (6c):** readiness probes the
  confirmed OpenAI-compatible `/v1/models`; `strata launch --status` stays the lifecycle
  surface. Metrics remain unconfirmed — 6e uses the estimate until a route is verified on an
  installed version.
- **Q4 Attached endpoint wire field:** whether attached local endpoints travel on the model
  wire or stay on provider connections. Decision for 6d: keep provider connections as the
  attached routing path; the model wire gains `Endpoint` only if 6d needs engine-flavored
  probing of attached models.
- **Q5 Strata `--output json` result shape — RESOLVED (6c, lenient):** the adapter logs the
  first address-like property (`url`, `address`, `baseUrl`, `base_url`, `endpoint`) or a raw
  excerpt and never fails on the shape.
- **Q6 Strata PLE / expert profile / expert cache / prefill flags (TZ §7.5):** exact flag
  names not confirmed in the docs read. Decision: pass through via ExtraFlags without
  interpretation; document that these ride the generic pass-through until verified on the
  installed version.
- **Q7 Strata `--stop` with several servers:** `strata launch --stop` semantics when several
  Strata backends run on different ports are unconfirmed. Decision (6c): best effort with the
  exit code logged; no cross-backend coordination until confirmed on an installed version.