# Stage 8 — UI/observability и hardening

Status: planning artifact for TZ stage 8 (§18 «UI/observability и hardening», §19 «Метрики и
SLO», §20 «Ограничения первой версии»). Produced by the stage-8 sub-step 8a; builds on the
stage-7 design doc for the chat/pipeline integration baseline. Exit criterion (TZ §18):
эксплуатационно готовая система — an operationally ready system.

## 1. TZ requirements (summary)

- §18 stage 8: runtime dashboard; switch and queue diagnostics (диагностика переключений
  и очередей); resource and latency metrics; security review of SSRF, secrets, process
  execution and tenant isolation; load tests and fault injection.
- §19 minimum metric set: `model_switch_duration_ms`, `runtime_start_duration_ms`,
  `runtime_stop_duration_ms`, `runtime_model_ready_duration_ms`, `scheduler_queue_wait_ms`,
  `runtime_active_requests`, `runtime_resident_models`, `runtime_vram_used_bytes` and
  `runtime_ram_used_bytes` (when a source exists), `runtime_resource_admission_rejected_total`,
  `runtime_start_failures_total`, `runtime_recovery_total`, `provider_request_failures_total`
  by normalized categories, `provider_first_token_latency_ms`. No arbitrary universal SLOs
  before measurements on supported hardware; per-workstation expected thresholds and
  warnings are allowed.
- §20 first-version limits: the hardening review must not promise KV-cache transfer between
  engines, stop/start of unmanaged endpoints, exact VRAM/RAM accounting for Attached
  endpoints, uniform OpenAI-compatible capabilities, mid-turn provider switching, silent
  cross-provider context sending, unloading an active model with in-flight work, or removal
  of llama-swap before migration parity (already delivered by stages 5–7).

## 2. Current architecture (inventory)

### 2.1 Heartbeat pipeline (client → server)

- `DaemonHeartbeatLoop.cs:86` — POSTs `WorkstationHeartbeatRequest(DeviceId, ProbeJson,
  WorkstationJson, InstanceId)` (`DeviceCommands.cs:96`) every
  `DaemonTiming.HeartbeatInterval` (5 s, `DaemonTiming.cs:17`).
- `WorkstationProbe.cs:12-36` — `ProbeJson(llamaSwapStatus, hostLoad, agentRuntimeStatus)`
  assembles tool paths, os/machine, `capabilities`, `clientVersion`, and the three optional
  sections. Additive JSON sections are the established extension point.
- `HostLoadSampler.cs:7` — CPU/memory/GPU (nvidia-smi when present) samples feed `hostLoad`.
- Server: `DeviceLifecycleHandlers.cs:160-181` — `device.Heartbeat(...)`, `RecordHostSample`
  (:201-214) parses the probe via `DeviceLlamaSwapProxy.ParseProbe` (:128-148) into
  `HostLoadDto` → `DeviceHostSample.Create`; pruning keeps the latest 60 samples per device
  (:171-180).
- Wire DTOs: `LlamaSwapStatusDto(Available, Healthy, LoadedModel, Memory, LastSwap, Error,
  LoadedModels[], Host, DeviceName)`, `HostLoadDto`, `GpuLoadDto`, `LoadedModelStatus`
  (`Application/Runtime/LlamaSwapPorts.cs:4-31`); `DeviceHostSampleDto` + `ListHostSamples`
  (`DeviceCommands.cs:228-246`, `ProjectRuntimeHandlers.cs:418-440`).
- Entity/EF: `DeviceHostSample : Entity` (`Domain/Entities/Devices/DeviceHostSample.cs:8`);
  configuration (`Infrastructure/Data/Configurations/DeviceHostSampleConfiguration.cs`) —
  index `(DeviceId, SampledAt)`, FK to `DaemonDevice` cascade, no tenant scope (device rows
  are user-owned through the device, per the AGENTS.md pitfall).
- Web: `Dashboard.razor:24,275,314,563` — `ListHostSamplesHandler` → `LatestFor(deviceId)` →
  the Overview CPU/RAM/GPU cards.

### 2.2 Existing timing/telemetry machinery (client)

- `NativeAgentProviderMetricsCollector` (`NativeAgentRuntimeModels.cs:177-244`) — per-session
  request durations, first-output latency (TTFT), usage; `MarkFirstOutput`/`RunRequestAsync`.
- `MafChatClient.cs:102-113,422,598-600` — first-output latency, per-request duration, turn
  elapsed; `NativeAgentModelStepRunner`/`NativeAgentTurnCoordinator` mirror the turn timing.
- Backend start/stop stopwatches: `LlamaServerBackend.cs:99`, `BasaltBackend.cs:100`,
  `StrataBackend.cs:98` — measured but only logged/faulted, never reported.
- `NativeServiceManager.cs:564` — managed-service `DurationMs`.
- `ModelExecutionScheduler.cs:102-124` — `ModelTaskQueue.AcquireAsync` enqueue→dispatch wait
  is not measured; active ticket/request counts are not exposed; `ClientLlamaSwap.Own.cs:74-93`
  `TryAdmitAsync` VRAM rejections are not counted.
- `ChatProviderException` normalization (`OpenAiCompatProvider.cs:340-343`,
  `AnthropicProvider.cs:78-84,231-246`) — `StatusCode`, `ProviderErrorType`,
  `RetryAfterSeconds`, context-length detection: the normalized failure categories already
  exist; aggregation into counters does not.
- Crash recovery and restart limits exist (`LlamaServerBackendCrashRecoveryTests`,
  `Supervision_RestartLimit_TransitionsToFaulted`) but are not counted.

### 2.3 Security surfaces (current state)

- Secrets: provider-connection and backend API keys are sealed through `ISecretProtector`
  (v2 AES-GCM) at write (`AgentProviderConnectionHandlers.cs:111-143`,
  `ModelBackendHandlers.cs:118-120,248-252`); DTOs expose only `HasApiKey`
  (`AgentProviderConnectionHandlers.cs:12-20,101`); ciphers are opened only for the
  authenticated device context (`DeviceProviderConnectionsHandler`, :259-283).
- SSRF: user-configured base URLs are probed only from the operator's own enrolled
  workstation (`WorkstationModelDiscovery.cs:58-62,113-142`,
  `WorkstationReadinessProbe.cs:55-59,134-150`); providers reject non-HTTP(S) schemes
  (`OpenAiCompatProvider.cs:299-301`, `AnthropicProvider.cs:250-252`). The server never
  fetches user URLs (hosted clone and GitHub sync stay flagged off).
- Process execution: launch commands are operator-configured and run only on the enrolled
  device; engine adapters strip their owned control flags (`StrataBackend` TryBuild/
  StripControlArgs); agent-originated commands pass `CommandExecutionPolicy` and
  `NativeAgentToolPolicy`.
- Tenant isolation: RLS is fail-closed; device rows (and their samples) are user-owned via
  `DaemonDevice.UserId`, not tenant-filtered; heartbeats authenticate with the device token.

### 2.4 Gap map (§19 metric → today)

| §19 metric | Today | Collection point (proposed) |
|---|---|---|
| `model_switch_duration_ms` | missing | swap activation: `EnsureSwapModelAsync`/`TickCoreAsync` load→ready |
| `runtime_start_duration_ms` | measured, not reported | backend `StartAsync` stopwatches |
| `runtime_stop_duration_ms` | measured, not reported | backend `StopAsync` |
| `runtime_model_ready_duration_ms` | missing | backend Ready transition (health probe) |
| `scheduler_queue_wait_ms` | missing | `AcquireAsync` enqueue→dispatch |
| `runtime_active_requests` | missing | scheduler active tickets/requests gauge |
| `runtime_resident_models` | derivable | tick specs/residency state |
| `runtime_vram_used_bytes` / `runtime_ram_used_bytes` | host level ✓ heartbeat; model-level footprint exists (`ClientLlamaSwap.Own.cs:95-99`) | model footprints sum + host sample |
| `runtime_resource_admission_rejected_total` | missing | `TryAdmitAsync` false + swap-group wait rejections |
| `runtime_start_failures_total` | missing | Faulted transitions |
| `runtime_recovery_total` | missing | crash-recovery restarts |
| `provider_request_failures_total` (normalized categories) | missing | `ChatProviderException` StatusCode/ProviderErrorType at the provider boundary |
| `provider_first_token_latency_ms` | collected per session, not reported | metrics collectors' TTFT |

## 3. Design

### 3.1 Client collection (sub-stage 8b)

- One `RuntimeMetricsCollector` (Cli, beside `ModelExecutionScheduler` in `ModelSwapping/` —
  no new cross-cutting folder): cumulative counters (process-lifetime, documented as reset
  on daemon restart), latest-value gauges, and a bounded recent-switch event ring (~20
  entries: model, from→to, duration ms, outcome, timestamp).
- Sources: scheduler queue wait/active counts/admission rejections; swap activation and
  backend start/stop/ready durations (reuse the existing stopwatches); fault/recovery
  transitions; provider failure categories and TTFT aggregation from the existing per-session
  collectors. Every measurement is non-blocking and failure-isolated (a metrics fault never
  breaks a turn).
- Unit tests pin each counter's increment point with the existing stub patterns.

### 3.2 Transport (sub-stage 8b)

- New additive probe section `runtimeMetrics` in `WorkstationProbe.ProbeJson` (fourth
  optional section beside `llamaSwapStatus`/`hostLoad`/`agentRuntime`). Old servers ignore
  unknown sections (`ParseProbe` is tolerant); absence means "not reported" — no new
  capability flag is required for an observability-only section (§7 Q5).
- Wire record shape mirrors §19 names so the dashboard, storage, and TZ stay greppable.

### 3.3 Server ingestion and storage (sub-stage 8c)

- Heartbeat handler parses `runtimeMetrics` beside `RecordHostSample` and persists a new
  `DeviceRuntimeMetricSample` time series: scalar gauge/counter columns with the §19 names,
  `SampledAt`, plus the bounded recent-switch ring as one JSON column (decision in §7 Q2).
- EF: one configuration file per convention (`Infrastructure/Data/Configurations/
  DeviceRuntimeMetricSampleConfiguration.cs`), index `(DeviceId, SampledAt)`, FK to
  `DaemonDevice` cascade, no `ToTable`, DbSet on `IBeaconDb`/`BeaconDbContext`; migration
  regenerated with dotnet-ef (snapshot included). Ownership/RLS follows the `DeviceHostSample`
  pattern (user-owned via device, fail-closed queries).
- Pruning mirrors host samples (latest N per device, N=60 default, §7 Q1).
- Query handlers mirror `ListHostSamples` (user-scoped, optional deviceId).

### 3.4 Web dashboard and diagnostics (sub-stage 8d)

- Extend the existing Overview/Workstations surfaces (no new page, no new UI kit): a runtime
  metrics card — resident models, active requests, VRAM/RAM used, queue wait (latest),
  switch duration (latest), start/stop/ready durations, and the failure/recovery/
  admission-rejected counters; a switch/queue diagnostics list — recent switch events with
  model, from→to, duration, outcome, time (StatusChip for outcome, resx ×5 for every new
  string, `DesignTokens` for any styling).
- «Источник недоступен» markers where a source does not exist (§20.3: no exact VRAM/RAM
  promises for Attached endpoints).

### 3.5 Security review (sub-stage 8e)

Checklist audit with file:line evidence; every finding is fixed or recorded as residual:

- SSRF: confirm probes/discovery run only on the enrolled device against operator-configured
  URLs; scheme validation (http/https) on both protocol adapters; confirm no server-side
  fetch path for user URLs exists while hosted clone/GitHub sync stay off.
- Secrets: confirm keys are sealed (v2 cipher) at every write site, exposed only as
  `HasApiKey`, never present in probeJson, heartbeat logs, status DTOs, or error messages;
  cipher opening stays behind device-token authentication.
- Process execution: launch commands execute only on the enrolled device; engine adapters
  strip owned flags; agent-originated commands pass policy; no shell interpolation of
  untrusted content.
- Tenant isolation: the new metrics table follows the device-owned pattern; heartbeat and
  query handlers stay fail-closed; RLS unaffected.

**8e audit (evidence):**

- SSRF — verified. Both protocol adapters resolve the endpoint in the field initializer and
  reject every non-HTTP(S) scheme (`OpenAiCompatProvider.cs:297-308`,
  `AnthropicProvider.cs:16,248-261`); connection save validates the base URL server-side
  (`AgentProviderConnectionHandlers.cs:130-132`, `ProviderConnectionDefaults.IsValidBaseUrl`).
  No server-side fetch path for user URLs exists: hosted clone and GitHub sync stay flagged
  off, and the 8b–8d metrics surface is passive JSON parsing only. Test gap fixed: the
  Anthropic scheme rejection is now pinned by `AnthropicProviderTests`
  (`InvalidBaseUrl_IsRejectedAtConstruction`, parity with `OpenAiCompatProviderTests.cs:177`).
- Secrets — verified. Keys are sealed at every write site (`AgentProviderConnectionHandlers.cs:141-143`,
  `ModelBackendHandlers.cs:248-252`), exposed only as `HasApiKey` (`AgentProviderConnectionHandlers.cs:100-102`,
  `ModelBackendHandlers.cs:86`), and opened only through the device-scoped secret DTO behind
  device-token authentication (`AgentProviderConnectionHandlers.cs:267-291`; a broken cipher
  degrades to null, never to an error payload). Provider error normalization drops response
  text (`AnthropicProvider.cs:240-245`), so the metrics categories carry identifiers and
  status classes only — no key material or request payloads reach probeJson, heartbeat logs,
  status DTOs, or error messages.
- Process execution — verified. All three engine adapters launch with `UseShellExecute = false`
  and `ArgumentList` (no shell): `LlamaServerBackend.cs:140-149`, `BasaltBackend.cs:137-148`,
  `StrataBackend.cs:127-137,226-236`; `CommandLineSplit` quotes without a shell. Owned-flag
  stripping: Strata removes `--yes/--no-tui/--output/--port` and control verbs then re-adds
  its own port (`StrataBackend.cs:351-387`); Basalt strips `--model/--config/--port`
  (`BasaltBackend.cs:618,654-657`). Llama-server keeps the user template but the port is
  Beacon-assigned through the `${PORT}` substitution (`ClientLlamaSwap.Own.cs:163-166`) and a
  foreign port owner fails closed before launch (`LlamaServerBackend.cs:126-135`, TZ §8.5).
  Agent-originated commands stay behind `CommandExecutionPolicy` (existing tests, including
  `file://` traversal pins in `CommandExecutionPolicyTests.cs:165-174`).
- Tenant isolation — verified. `DeviceRuntimeMetricSamples` is device-owned (FK cascade to
  `DaemonDevices`, no tenant columns), RLS-allowlisted like `DeviceHostSamples`
  (`RlsRuntimeRoleTests.cs:1217-1218`); `ListRuntimeMetricSamplesHandler` scopes through
  `DaemonDevices.UserId` + `RevokedAt == null` and returns an empty list for an empty device
  set (fail-closed); the heartbeat ingestion runs behind the existing device-token route and
  prunes to the latest 60 samples per device.

Residuals (recorded, no change): `DeviceProviderConnectionsHandler` trusts the route-level
device authentication for `command.DeviceId` (existing pattern shared by all `/v1/devices/me/*`
routes); llama-server launch arguments are not flag-stripped by design (operator-owned template
on the enrolled device, `${PORT}`-managed port).

### 3.6 Load tests and fault injection (sub-stage 8f)

- Scheduler soak: high-concurrency mixed-priority/exclusive/resident/attached tasks within a
  bounded time; assert no deadlock, no ticket leak, admission order preserved.
- Fault injection: backend fault→recovery increments `runtime_recovery_total` /
  `runtime_start_failures_total`; VRAM-pressure admission rejections increment the rejected
  counter; provider HTTP failures land in the normalized category counters (extends the 7g
  wire-stub patterns); switch events recorded for success and failure paths.
- Docs sweep (AGENTS.md, features.md) and acceptance checklist closure.

## 4. Sub-stage plan

- **8a** Inventory + this design doc.
- **8b** — done. `RuntimeMetricsCollector` (`Cli/Client/ModelSwapping/`) + wiring: scheduler
  queue wait and active-request gauge, swap activation durations and the bounded switch ring,
  admission rejections, recovery/start-failure counters, resident-model and VRAM gauges,
  provider-boundary failure categories and first-token latency, `runtimeMetrics` heartbeat
  probe section. Client tests: `RuntimeMetricsCollectorTests` (12).
- **8c** — done. Server ingestion: the heartbeat handler parses the `runtimeMetrics` probe
  section into a new `DeviceRuntimeMetricSample` time series (entity + EF configuration +
  migration `20261227233122_AddDeviceRuntimeMetricSamples`, pruning keeps the latest 60 per
  device like host samples), `ListRuntimeMetricSamples` query handler parses the failure
  categories and switch ring, DI registration, RLS allowlist entry, and Sqlite handler tests
  (`DeviceRuntimeMetricSampleTests`, 6).
- **8d** — done. `RuntimeMetricsView` component (gauges, durations, counters, provider
  failure categories, recent-switch table, "source unavailable" marker) rendered in the
  Dashboard SystemLoad panel; `ListRuntimeMetricSamplesHandler` wired into `RefreshHost`
  (best-effort, latest sample wins); 18 resx keys × 5 locales; BUnit tests (3) incl. the
  dashboard integration.
- **8e** — done. SSRF, secrets, process execution and tenant isolation audited with
  file:line evidence (recorded below the §3.5 checklist); one test gap fixed (the Anthropic
  scheme validation is now pinned like the OpenAI adapter's); residuals recorded.
- **8f** — done. Fault injection: the faulted swap-slot model now records a `failed` switch
  event (`ClientLlamaSwap.Own.cs`), `ClientLlamaSwap.BackendFactory` is the adapter test seam;
  tests cover fault→start-failure+failed-switch, fault→recovery (both outcomes, recovery
  counter), and a 120-task mixed-residency/priority scheduler soak (no deadlock, no ticket
  leak, zero active requests after completion). Docs sweep: features.md + AGENTS.md.
  Acceptance checklist closed below.

## 5. Acceptance checklist (TZ §18 stage 8, §19)

- [x] Every §19 minimum metric is collected on the workstation (8b), transported via the
      heartbeat `runtimeMetrics` section (8b), persisted in `DeviceRuntimeMetricSamples`
      (8c), and displayed by `RuntimeMetricsView` (8d) — or marked «источник недоступен»
      per §20.3 (the unavailable marker; Attached endpoints report only what the engine
      provides, Q4).
- [x] The runtime dashboard shows resident models, active requests, and resource usage
      (VRAM gauge; 8d).
- [x] Switch and queue diagnostics are visible: the recent-switch table carries model,
      from→to, duration, outcome and time; queue wait latency is a gauge (8d).
- [x] The security review is complete with file:line evidence (§3.5 audit block, 8e); the
      single finding (unpinned Anthropic scheme validation) is fixed and residuals are
      recorded.
- [x] Load and fault-injection tests pass: 120-task mixed-residency/priority soak,
      fault→recovery with both switch outcomes, admission rejection, and provider failure
      categories (8b/8f tests in `RuntimeMetricsCollectorTests`).
- [x] No arbitrary universal SLO is set (§19); per-workstation thresholds stay optional
      (§6/§7 Q3 — deferred, nothing shipped).
- [x] §20 limits are respected: the 8e audit confirmed no server-side fetch path, no
      Attached VRAM precision promises, no mid-turn provider switching, and sanitized
      provider error text (no silent cross-provider context sending).

## 6. Non-goals

- Universal SLOs before measurement data exists (§19); per-workstation threshold configuration
  is deferred until a user need is confirmed.
- Server-side model execution or metrics inference — metrics are device-reported only.
- New UI pages, routes, or kits; the stage extends existing Dashboard/Workstations surfaces.
- Changes to the §20 promises; the review verifies they hold, it does not relax them.

## 7. Open questions (fail-closed until confirmed)

- **Q1 Sample retention:** mirror the host-sample pattern (latest 60 per device) vs a time
  window. Default: latest 60, adjusted in 8c if the metrics payload shape demands it.
- **Q2 Switch-event storage:** JSON ring column on the latest sample row vs a separate
  bounded table. Default: JSON column on the sample row (one migration, one pruning rule);
  revisit in 8c if queries need event-level filtering.
- **Q3 Per-workstation thresholds/warnings:** deferred (§19 allows them only after
  measurements); not part of 8b–8f.
- **Q4 Attached-endpoint resources:** report only what the engine provides; exact VRAM/RAM
  accounting is promised nowhere (§20.3) — missing sources render «источник недоступен».
- **Q5 Capability flag for `runtimeMetrics`:** default none — an additive observability
  section needs no gating; absence already means «not reported». Add a flag only if the
  server must distinguish old clients from metrics-silent new ones.