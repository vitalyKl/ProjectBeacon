# Stage 5 — llama-swap removal inventory

Status: planning artifact for TZ stage 5 ("Миграция llama.cpp и удаление внешнего llama-swap") and the §17 "Удаление llama-swap" checklist. Produced by the stage-5 sub-step 5a; supersedes nothing, referenced by later stage-5 commits.

Two paths exist today inside the workstation client (`ClientLlamaSwap`):

- **External path** — launches the `llama-swap` binary with a generated YAML config (`UseOwnSwapper=false`): writes `config.yaml`, finds the binary on PATH, restarts it on config hash/port/bin changes (max 5 crashes), polls `/health`, `/running`, `/props`; unload POSTs `/api/models/unload`.
- **Internal path (own swapper)** — `UseOwnSwapper=true`: parses the same YAML into `LlamaSwapModelSpec`, then stage 4's unified runtime (`RuntimeModelSpec`, `ModelExecutionScheduler`, `LlamaServerBackend`, VRAM admission, port-busy guard) drives `llama-server` processes directly.

Stage 5 goal: the internal path becomes the only path; all external generation/sync/supervision is removed; parity of every needed function is preserved; scenarios (daemon restart, workstation reboot, server outage) are verified.

## 1. Inventory of external integrations

### 1.1 ProjectBeacon.Cli (device)

| Surface | File / symbol | Role | Decision |
|---|---|---|---|
| Tick dispatch | `ClientLlamaSwap.TickAsync(yaml, port, binPath, ct)` | external vs own branch | remove external branch; own path becomes unconditional |
| Config file | `ClientLlamaSwap.ConfigPath`, `ConfigFile`, YAML write in `TickAsync` | `%LocalAppData%/ProjectBeacon/llama-swap/config.yaml` for the external binary | remove (internal path keeps `_ownLastYaml` in memory only) |
| Binary discovery | `WorkstationProbe.Which("llama-swap"/".exe")` in `TickAsync` | external binary lookup | remove; keep `llamaServer` probe field (internal backend binary) |
| External supervision | `ShouldRestart`, `_externalCrashes`, `MaxExternalCrashes`, `KillProcessAsync` (external `_process`), `EnsureProcess` | crash counting + binary launch + port-busy status | remove; internal equivalents already exist (backend FSM, restart backoff, port-busy guard — stage 4) |
| External polling | `PollAsync` (`/health`, `/running`, `/props` against the swap port) | external status | remove; internal status comes from `BuildOwnStatus` |
| External unload | `UnloadAsync` POST `/api/models/unload` | external control | remove external branch; internal `UnloadAsync` (stop backends) stays |
| Reload control | `ReloadAsync` external branch (kill + relaunch) | external control | remove external branch; internal reload (stop + re-tick) stays — `ReloadProxy`/`UnloadProxy` device commands keep working |
| Setting flags | `ClientStore.UseOwnSwapper`, `.LlamaSwapBin` | settings | remove `UseOwnSwapper` + `LlamaSwapBin`; keep `LlamaSwapPort` and `ConcurrentPortBase` (internal port allocation; rename candidate, not required by TZ) |
| Setup prompts | `WorkstationSetup` (bin, port, own-swapper), `ClientTui` (bin prompt, R/U keys, status row) | onboarding UI | remove bin/own-swapper prompts; keep port prompt, R/U keys (now internal-only), status row |
| Sync source | `DaemonLlamaSync.SyncCoreAsync` → `GET /v1/devices/me/llamaswap-config` → `WorkstationDaemon.LlamaSwapConfigWire{Yaml, Port}` | config fetch | extend wire with structured `models` (see §2); internal path consumes models, YAML becomes legacy fallback |
| Enrollment fetch | `ClientEnrollment` (`/v1/devices/me/llamaswap-config`) | initial config bootstrap | same structured wire |
| Heartbeat | `DaemonHeartbeatLoop` (sync tick + "llama-swap sync deferred" log), `WorkstationProbe.ProbeJson` (`llamaSwap` tool path, `llamaSwapStatus`, `hostLoad`, `agentRuntime`), `ClientLlamaSwap.StatusWire()` | status channel to server/UI | keep status channel; remove `llamaSwap` tool-path field (binary no longer relevant); log text updated |
| Command handling | `DaemonCommandExecutor` `ReloadProxy`/`UnloadProxy` → `_llamaSync`/`_llama` | runtime control commands | keep (internal semantics); kinds stay in `WorkstationCommandKind` |
| MCP tools | `McpModelApiTools` (`proxy_reload`, `proxy_unload` descriptions), `McpSessionTools` (`model_status` description) | agent-facing tools | keep tools; update descriptions ("llama-swap" → local runtime) |
| Direct endpoints | `NativeAgentProviderService` (`_llama.Port`, `UseOwnSwapper` check), `DaemonChatSession:243` (`UseOwnSwapper` check), `ClientLlamaSwap.Own` (`GetModelResidency`/`GetOwnModelBaseUrl` fallback to `ConfigFile` YAML) | request routing | drop `UseOwnSwapper` conditions; file fallback for residency reads removed (config comes from sync only) |
| Comments | `ProcessJob.cs:8`, `ModelSwapping/*` doc comments, `IModelBackend` doc | wording | update references to the external binary |

### 1.2 ProjectBeacon.Infrastructure

| Surface | File / symbol | Role | Decision |
|---|---|---|---|
| Spec + YAML tools | `LlamaSwapModelSpec`, `LlamaSwapConfigGenerator` (`BuildCommand`, `Generate`, `IsLlamaServerCommand`, `HasJinjaEnabled`), `LlamaSwapConfigParser` | launch-command building (jinja enforcement, `${PORT}`) + YAML round-trip | **keep for now**: generator powers `ManualSessionSpawner.BuildLaunchSpec` and the legacy YAML wire field; parser powers the transitional fallback. Full removal is a tracked follow-up after the client fleet upgrades (see §2) |
| Catalog | `LlamaSwapCatalog` / `ILlamaSwapCatalog` | port + command/YAML building for handlers and spawner | keep (rename candidate later; TZ does not require it) |
| Supervisor | `LlamaSwapSupervisor`, `LlamaSwapOptions` (`BEACON_LLAMASWAP_BIN/PORT/CONFIG/PROJECT_ID`) | in-process external supervision | **remove** (hosts never register it; tests construct it — delete with its tests) |
| DI | `DependencyInjection.cs` `ILlamaSwapCatalog` registration | catalog DI | keep |

### 1.3 ProjectBeacon.Application

| Surface | File / symbol | Role | Decision |
|---|---|---|---|
| Status/ports contracts | `Runtime/LlamaSwapPorts.cs`: `LlamaSwapStatusDto`, `LoadedModelStatus`, `ILlamaSwapProxy`, `UnavailableLlamaSwapProxy`, `LlamaSwapModelBinding`, `ILlamaSwapCatalog` | status + control + catalog contracts | keep (status DTO is the internal runtime status channel now; rename deferred to UI stage 8) |
| Config wire | `Devices/DeviceCommands.cs`: `LlamaSwapConfigDto{Yaml, Port}`, `GetLlamaSwapConfigRequest/Command` | device config fetch | extend additively with structured models (§2) |
| Config handler | `Devices/ProjectRuntimeHandlers.cs`: `GetLlamaSwapConfigHandler` (backends → specs → `GenerateYaml`) | YAML generation | extend to emit structured models; YAML field remains while legacy clients exist |
| Proxy control | `Devices/DeviceLlamaSwapProxy.cs` (probe status parse, `ReloadProxy`/`UnloadProxy` dispatch), `Devices/DeviceLifecycleHandlers.cs:203` (`ParseProbe(...).Host`) | runtime status + control via device commands | keep (controls the internal runtime); `IgnoreQueryFilters` allowlist entry stays valid |
| Proxy handlers | `Agents/ModelBackendCommands.cs` + `ModelBackendHandlers.cs`: `GetProxyStatusCommand`, `ReloadProxyCommand`, `UnloadProxyCommand` + handlers; `Agents/ModelWake.cs` (wake reload on online devices); `DependencyInjection.cs` registrations | human-facing runtime control | keep; wording only |
| Spawner | `Tasks/ISessionSpawner.cs`: `ManualSessionSpawner` (catalog `Port`, `BuildLaunchSpec` for `LlamaCpp`) | pipeline role model resolution | keep (parity function: launch command + jinja + `${PORT}`) |

### 1.4 ProjectBeacon.API

| Surface | Decision |
|---|---|
| `GET /v1/devices/me/llamaswap-config` (`DeviceEndpoints.cs:47,309`) | keep route (device compatibility), extend response (§2) |
| `POST /v1/models/proxy/reload`, `/proxy/unload` (`ModelEndpoints.cs:27-28,113-129`) | keep (internal runtime control) |

### 1.5 ProjectBeacon.Web

| Surface | Decision |
|---|---|
| `ServiceCollectionExtensions.cs:247` (`ILlamaSwapProxy` → `DeviceLlamaSwapProxy`) | keep |
| `Theme/RuntimeHealth.cs`, `Features/Agents/Agents.razor` (runtime diagnostics + reload/unload), `HostLoadView.razor`, `Dashboard.razor`, `Chat.razor` (proxy status) | keep (status channel is internal-runtime status now) |
| `Features/Settings/Workstations.razor` `ProbeLlamaSwap` row (`llamaSwap` probe field) | remove row with the probe field |
| resx ×5: `LlamaSwapBin`, `ProbeLlamaSwap` | remove keys in all locales (parity test) |
| resx ×5 wording: "Managed local (llama-swap)", Concurrent help "(llama-swap group, swap: false)...", apply-to-device message "llama-swap picks up the registry..." | reword to internal runtime / residency semantics (keep `${PORT}` requirement note if launch-command rules persist) |
| `BackendDialog.razor:84` comment | update wording |

### 1.6 Domain

| Surface | Decision |
|---|---|
| `WorkstationCommandKind.ReloadProxy/UnloadProxy` | keep (kinds are runtime control, not external-binary control) |
| `McpToolCatalog.ProxyReload/ProxyUnload`, `PipelineToolPolicy` list | keep; MCP descriptions updated in Cli |

### 1.7 Tests

- `ProjectBeacon.Cli.Tests` (17 files): `UseOwnSwapper=false` constructions and `UseOwnSwapper_False_FallsBackToExternalPath` — remove/rewrite; own-swapper tests stay (they become the only path); external-path tests (binary not found, restart limit, config file write) — remove.
- `ProjectBeacon.Infrastructure.Tests` (3 files): `LlamaSwapSupervisor` tests — remove; parser/generator/catalog tests — keep while those types live.
- `ProjectBeacon.Application.Tests` (4 files): proxy handler/catalog/delivery tests — keep (control plane unchanged); wire-shape tests — extend for structured models.

### 1.8 Root, deploy, docs

- `.env.example:68-73` (`BEACON_LLAMASWAP_BIN/PORT/CONFIG` "Optional leftover") — remove the block.
- `README.md:42,50,52` — update: R/U keys now reload/unload the local runtime; "Load with others" wording; `UseOwnSwapper` sentence removed; config endpoint description updated.
- `deploy/` — no llama-swap references (verified).
- `docs/Import/*`, `docs/product-functionality-audit-journal.md`, `docs/ui/UIUX-AUDIT-*.md` — historical/reference; not edited per repo rules.
- `AGENTS.md` pitfalls ("The model process runs on the workstation client (`ClientLlamaSwap`)... otherwise the client starts external llama-swap") — update when the external path is gone (Context brief is the living source; AGENTS.md is an export).

## 2. Wire contract migration (additive, per repo device-payload rules)

`GET /v1/devices/me/llamaswap-config` response gains a structured `models` array:

```json
{
  "yaml": "models:\n  ...",            // legacy field, kept while old clients exist
  "port": 8080,
  "models": [
    { "name": "qwen", "launchCommand": "llama-server ...", "contextSize": 4096,
      "ttl": 300, "extraFlags": [], "concurrent": false }
  ]
}
```

- New clients: consume `models` → `RuntimeModelSpec.FromLegacy` (stage-4 bridge) directly; no YAML parsing on the device hot path. `yaml` ignored.
- Old clients (already enrolled, older binaries): keep parsing `yaml`; the server keeps generating it. **Full removal of `LlamaSwapConfigGenerator.Generate`/`LlamaSwapConfigParser` is a tracked follow-up after the client fleet upgrades** — until then "внешняя генерация" survives only as a legacy wire shim that never feeds a llama-swap binary.
- The launch-command building inside the generator (`BuildCommand`: jinja enforcement) and `ManualSessionSpawner.BuildLaunchSpec` remain the parity source for command construction; they are not llama-swap-binary features.

## 3. Parity checklist (functions that must survive removal)

1. Launch command construction: `${PORT}` substitution, jinja enforcement (`IsLlamaServerCommand`/`HasJinjaEnabled`/`BuildCommand`).
2. Residency semantics: concurrent/resident group vs swap-exclusive, port allocation (`ConcurrentPortBase`), desired-swap-model preference.
3. VRAM admission + footprint accounting (`VramEstimate`, measured via `NvidiaSmiVramChecker`).
4. Crash recovery + restart backoff + restart limit (backend supervision).
5. Occupied-port diagnostics (stage-4 guard).
6. Context window probe (`/props` `n_ctx`) and its cache invalidation on swap.
7. Status channel: heartbeat `llamaSwapStatus` → `DeviceLlamaSwapProxy.ParseProbe` → Web (Agents/Dashboard/Chat) + MCP `model_status` + TUI.
8. Reload/unload control: `ModelWake`, `ReloadProxy`/`UnloadProxy` commands, MCP `proxy_reload`/`proxy_unload`, Web buttons, TUI R/U.
9. Sync deferral while generations are active (`DaemonHeartbeatLoop`, maintenance gate).
10. Enrollment + heartbeat config bootstrap (`ClientEnrollment`, `SyncCoreAsync`).

## 4. Restart / reboot / outage scenarios (stage-5 verification targets)

- **Daemon restart**: config re-fetched on next sync; backends are in-memory so a clean slate; orphaned `llama-server` from the previous run holds the port → stage-4 port-busy guard faults with a pid diagnostic instead of a crash loop; tick re-probes and recovers when the port frees. (Orphan *killing* remains out of scope — Beacon does not kill processes it does not own, per TZ §7.7 spirit.)
- **Workstation reboot**: same as daemon restart; settings (`LlamaSwapPort`, `ConcurrentPortBase`) persist in `ClientStore`; no YAML file dependency remains on disk.
- **Server outage**: device keeps its last synced config (`_ownLastYaml`/structured models in memory) and keeps serving; sync failures are logged, status unchanged; no dependency on the server for running local inference.

## 5. Explicit non-goals for stage 5

- Renaming `LlamaSwapStatusDto`/`ILlamaSwapProxy`/catalog types (cosmetic; UI/observability stage 8).
- Killing orphan processes the client does not own.
- Removing the legacy `yaml` wire field before the client fleet upgrades (tracked follow-up).
- Basalt/Strata adapters (stage 6).