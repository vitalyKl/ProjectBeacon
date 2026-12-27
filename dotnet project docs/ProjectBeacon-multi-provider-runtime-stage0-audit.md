# Stage 0 audit: Multi-Provider Runtime & Swapper (TZ baseline)

**Date:** 2026-12-27 · **Source:** `ProjectBeacon_MultiProvider_Runtime_Swapper_TZ.md` (stage 0) · **Branch state:** `main` @ `5ece9770` (v0.8.0.5) plus uncommitted stage-1 WIP.

This document is the stage-0 deliverable: verified current-state map, defect confirmation,
integration inventory, DB/API migration plan, and the Protocol-vs-Runtime adapter ADR.
It supersedes the navigation list in TZ §22 with confirmed `file:line` evidence.

---

## 1. Verified current state

### 1.1 Entities and request path

- `AgentProviderConnection` (`ProjectBeacon.Domain/Entities/Agents/AgentProviderConnection.cs`) —
  user-owned row: `UserId`, `ProviderId`, `ModelId`, `BaseUrl`, `ApiKeyCipher`. Uniqueness in
  practice is `(UserId, ProviderId)` because `SaveAgentProviderConnectionHandler` matches on that
  pair — one connection per provider per user. No `Protocol`, no `ExecutionLocation`, no
  `WorkstationId`, no `RuntimeAdapterId`.
- `LocalModelBackend` (model registry row) — `Name`, `BackendType` (`LlamaCpp` / `FreeToken` /
  `OpenAiCompatible`), `LaunchCommand`, `ContextSize`, `Ttl`, `ExtraFlags`, `Concurrent`,
  `ProviderModelId`. No `ConnectionId` link.
- Chat resolution: `ChatModelSelection.ResolveBackendModelId`
  (`ProjectBeacon.Application/Agents/ChatModelHandlers.cs:82`) maps `LlamaCpp` →
  `beacon-local/{Name}`, everything else → raw `ProviderModelId`.
- Pipeline resolution: `ManualSessionSpawner` (`ProjectBeacon.Application/Tasks/ISessionSpawner.cs`)
  — `LlamaCpp` gets a llama-swap-format launch spec via `ILlamaSwapCatalog.BuildLaunchSpec`;
  non-`LlamaCpp` gets `ModelName = backend.Name` (display name!) and `LaunchSpec = null`.
  The daemon extracts the model name with `DaemonPayload.ExtractSwapName`
  (`ProjectBeacon.Cli/Client/DaemonPayload.cs:11`) by splitting on the first `/`.
- Runtime resolution: `NativeAgentProviderService.ResolveAsync`
  (`ProjectBeacon.Cli/Client/AgentHarness/NativeAgentProviderService.cs:34`) — splits
  `provider/model` on the first `/`; `beacon-local` → in-process llama endpoint on the client
  port; everything else → device fetch of `/v1/devices/me/provider-connections`, match by
  `providerId`, build `AnthropicProvider` (providerId == "anthropic") or
  `OpenAiCompatProvider` via `_providerFactory`.
- Both `NativeAgentRuntime` (`:216`) and `MafAgentRuntime` (`:204`) check the
  `beacon-local/` prefix to decide local-model scheduling.

### 1.2 llama-swap / local lifecycle today

- Control plane generates the desired YAML: `GetLlamaSwapConfigHandler`
  (`ProjectBeacon.Application/Devices/ProjectRuntimeHandlers.cs:373`) →
  `LlamaSwapCatalog.Desired` → `LlamaSwapConfigGenerator.Generate`
  (`ProjectBeacon.Infrastructure/LlamaSwap/`). Endpoint:
  `GET /v1/devices/me/llamaswap-config` (`ProjectBeacon.API/Endpoints/DeviceEndpoints.cs:47`).
- Workstation client pulls and applies it: `DaemonLlamaSync`
  (`ProjectBeacon.Cli/Client/DaemonLlamaSync.cs:56`), `ClientEnrollment` (`:38`).
- `ClientLlamaSwap` (`ProjectBeacon.Cli/Client/ClientLlamaSwap.cs`) has two modes selected by
  `WorkstationSettings.UseOwnSwapper` (`ClientStore.cs:120`, set in `WorkstationSetup.cs:92`):
  - external: launches the `llama-swap` binary, supervises it (`/health`, `/running`,
    `/api/models/unload` at `ClientLlamaSwap.cs:208`), rewrites config on catalog change;
  - own swapper (`ClientLlamaSwap.Own.cs`): parses the same generated YAML into
    `LlamaSwapModelSpec` and drives `ModelExecutionScheduler` + `LlamaServerBackend`
    (direct `llama-server` processes) — `IModelBackend` still takes `LlamaSwapModelSpec`.
- `LlamaSwapSupervisor` (`ProjectBeacon.Infrastructure/LlamaSwap/LlamaSwapSupervisor.cs`) is a
  Web-host `BackgroundService`; per AGENTS.md it remains for unit tests only.
- Proxy status surfaces: `ILlamaSwapProxy` / `LlamaSwapStatusDto`
  (`ProjectBeacon.Application/Runtime/LlamaSwapPorts.cs`), `DeviceLlamaSwapProxy` reads the
  heartbeat `probeJson.llamaSwapStatus`, `UnavailableLlamaSwapProxy` is the non-device default;
  `GetProxyStatusHandler` / `ReloadProxyHandler` / `UnloadProxyHandler`
  (`ProjectBeacon.Application/Agents/ModelBackendHandlers.cs:464+`) back the reload/unload
  endpoints; Web renders via `Theme/RuntimeHealth.cs`.
- Deploy: no `llama` references found under `deploy/` (compose/k8s are Postgres-only);
  env knobs live in `LlamaSwapOptions` (`BEACON_LLAMASWAP_BIN/PORT/CONFIG`).

### 1.3 Reuse targets (TZ §3.3) — confirmed present

`ModelExecutionScheduler`, `SwapGroupCoordinator`, `ModelBackendFsm`, `BackendState`,
`IModelBackend`, `LlamaServerBackend` (readiness via `/health` + `/v1/models`,
`LlamaServerBackend.cs:400`), `VramEstimate`, `NvidiaSmiVramChecker`, `CommandLineSplit`,
`ClientLlamaSwap(.Own)`, `NativeAgentProviderService`, `OpenAiCompatProvider`,
`AnthropicProvider` (protocol-correct endpoint resolution at `AnthropicProvider.cs:223`,
`OpenAiCompatProvider.cs:281`).

---

## 2. Defect confirmation (TZ §3.2)

| # | Defect | Status at audit | Evidence |
|---|--------|-----------------|----------|
| 1 | Preset connections had empty Base URL; runtime required non-empty | **Confirmed → fixed in stage-1 WIP**: `ProviderConnectionDefaults` + runtime fallback | `ProjectBeacon.Application/Agents/ProviderConnectionDefaults.cs`, `NativeAgentProviderService.cs:77` |
| 2 | Model ID validation = "contains `/`" only | **Confirmed** | `BackendDialog.razor` (`_providerModelId.Contains('/')`), `AgentProviderConnections.razor` `Save()`, handler checks |
| 3 | No reliable model→connection link | **Confirmed** | `LocalModelBackend` has no `ConnectionId`; stage-1 WIP auto-upserts a connection by provider on remote-backend save (`ModelBackendHandlers.cs` `UpsertProviderConnectionAsync`); full fix is stage 2 |
| 4 | Readiness treated API key as mandatory; universal Bearer `/models` probe | **Confirmed** | `ReadinessEvaluator.EvaluateProvider` (`ReadinessHandlers.cs:90`), `WorkstationReadinessProbe.cs:49-50` (Bearer for every protocol, incl. Anthropic) |
| 5 | `ModelBackendType` conflates protocol and execution | **Confirmed** | `FreeToken`/`OpenAiCompatible` both route through provider/model strings; no protocol/execution split |
| 6 | Locality too narrow (`beacon-local` only) | **Confirmed** | `NativeAgentProviderService.cs:43`, `NativeAgentRuntime.cs:216`, `MafAgentRuntime.cs:204`; LAN endpoints classified remote |
| 7 | TTL/concurrency/extra-flags shown for inapplicable models | **Confirmed (UI)** | `AgentModelTable.razor` renders Ttl/LoadWithOthers for all rows |
| 8 | OpenAI-compatible request shaping not capability-aware | **Confirmed** | `OpenAiCompatProvider` sends a fixed parameter set; no capability profile exists |
| 9 | Chat model choice lives only in UI state | **Partially confirmed** | User-level `User.ChatModelBackendId` persists a choice (`ChatModelHandlers.cs`), but not per `ChatSession`; per-session choice is stage 7 |
| 10 | Local scheduler tied to llama.cpp / `LlamaSwapModelSpec` | **Confirmed** | `IModelBackend.StartAsync(LlamaSwapModelSpec, …)` (`IModelBackend.cs:25`), YAML parse in `ClientLlamaSwap.Own.cs:167` |
| 11 | Local HTTP endpoint calls bypass the resource scheduler | **Confirmed** | `NativeAgentProviderService.CreateProvider` for non-local uses raw `_http`; local path goes through `_llama` lease only when `UseOwnSwapper`; Basalt/Strata-style engines have no admission at all |

Additional observation (not in TZ §3.2): `ManualSessionSpawner` passes `backend.Name`
(display name) as `ModelName` for remote backends, while the daemon/runtime expects a
`provider/model` string — a latent mismatch that stage 2 (ConnectionId + explicit model
identity) must resolve.

---

## 3. Integration inventory (TZ §14.2 step 1)

### 3.1 `provider/model` string parsing

| Location | Behavior |
|---|---|
| `ProjectBeacon.Cli/Client/AgentHarness/NativeAgentProviderService.cs:37` | split on first `/`; `beacon-local` special case |
| `ProjectBeacon.Cli/Client/DaemonPayload.cs:11` | `ExtractSwapName`: everything after first `/` |
| `ProjectBeacon.Cli/Client/AgentHarness/NativeAgentRuntime.cs:216` | `beacon-local/` prefix → local scheduling |
| `ProjectBeacon.Cli/Client/AgentHarness/MafAgentRuntime.cs:204` | same prefix check |
| `ProjectBeacon.Application/Agents/ChatModelHandlers.cs:83` | builds `beacon-local/{Name}` for LlamaCpp |
| `ProjectBeacon.Application/Agents/ModelBackendHandlers.cs` | validation + connection auto-upsert (stage-1 WIP) |
| `ProjectBeacon.Web/Features/Settings/AgentProviderConnections.razor` | manual split in `Save()` |
| `ProjectBeacon.Web/Features/Agents/BackendDialog.razor` | `Contains('/')` check only |

### 3.2 `ModelBackendType` usage (production)

`ChatModelHandlers.cs:82`, `ModelBackendHandlers.cs:92,127,130,141,158,377`,
`ProjectRuntimeHandlers.cs:389` (llamaswap-config filters `LlamaCpp`),
`ISessionSpawner.cs:66,74`, Web UI (`BackendDialog.razor`, `AgentModelTable.razor`).
The enum currently encodes protocol+execution in one value — the conflation TZ §2.1 targets.

### 3.3 `LlamaSwapModelSpec` usage

`Infrastructure/LlamaSwap/` (Generator, Parser, Catalog, Supervisor),
`Cli/Client/ModelSwapping/` (`IModelBackend`, `LlamaServerBackend`, `VramEstimate`),
`Cli/Client/ClientLlamaSwap.Own.cs`, plus tests. Stage 4 replaces the spec with the internal
`RuntimeModelSpec`; the YAML shape must not leak into the new contract.

### 3.4 External `llama-swap` touchpoints (functional matrix)

| Function | Current owner | Stage that replaces it |
|---|---|---|
| YAML config generation | `LlamaSwapConfigGenerator` via `GetLlamaSwapConfigHandler` | 4/5 (internal `RuntimeModelSpec`) |
| Config sync to device | `DaemonLlamaSync`, `ClientEnrollment` | 5 |
| Process supervision (external) | `ClientLlamaSwap` external path | 5 |
| Process supervision (in-client) | `ClientLlamaSwap.Own` + `ModelExecutionScheduler` | 4 (generalize, keep) |
| Health/readiness probes | `ClientLlamaSwap` `/health`,`/running`; `LlamaServerBackend` `/health`,`/v1/models` | 4 |
| Model naming/aliases | `beacon-local/` prefix, `ExtractSwapName` | 2/4 |
| Unload/swap requests | `ClientLlamaSwap` `/api/models/unload`; `UnloadProxyHandler` | 4/5 |
| Proxy status | `ILlamaSwapProxy`, `DeviceLlamaSwapProxy`, heartbeat `probeJson` | 4 (runtime state machine) |
| Settings/deployment | `UseOwnSwapper`, `LlamaSwapOptions` env | 5 (remove after parity) |
| Recovery/fallback | `CommandRecovery` (probe commands), crash-recovery in `LlamaServerBackend` | 4 (keep semantics) |

No `llama-swap` references exist in `deploy/` — removal is code/config-level only.

---

## 4. DB migration plan (stage 2, for the record)

1. `AgentProviderConnections`: add `Name`, `Protocol` (default `OpenAiCompatible`),
   `ExecutionLocation` (default `Remote` for existing rows), `WorkstationId` (nullable),
   `RuntimeAdapterId` (nullable), `Enabled`, timeouts/metadata. Existing
   `(UserId, ProviderId)` rows become the first connection of their provider; uniqueness moves
   to `ConnectionId` (row `Id`).
2. `LocalModelBackends`: add `ConnectionId` (nullable FK first, backfill, then required);
   keep `ProviderModelId`; store the original `provider/model` string for diagnostics/rollback.
3. Backfill: `beacon-local/*` → ManagedLocal LlamaCpp connection; `127.0.0.1`/LAN endpoints →
   AttachedLocal; parse failures → flagged for manual resolution (never guessed).
4. Migration must be idempotent with a dry-run/report mode; historical
   `*.Designer.cs` files are never bulk-edited; regenerate via `dotnet ef` and check
   `has-pending-model-changes` first (AGENTS.md pitfalls).

## 5. API compatibility

- `/v1/devices/me/provider-connections` keeps its JSON shape during the transition
  (`providerId`, `modelId`, `baseUrl`, `apiKey`) — the CLI consumes it; stage 2 adds
  `connectionId` additively.
- `UpsertLocalModelBackendRequest`/`LocalModelBackendDto` grow additively
  (`BaseUrl`, `HasApiKey` in stage-1 WIP; `ConnectionId` in stage 2).
- Legacy `provider/model` remains acceptable input everywhere until stage 5 removes it.

---

## 6. ADR: Protocol Adapter vs Runtime Adapter separation

**Status:** accepted (stage 0) · **Deciders:** TZ §2.1, §6, §7

**Context.** Today `ModelBackendType` (`LlamaCpp`/`FreeToken`/`OpenAiCompatible`) and the
`provider/model` string conflate four independent concerns: what the model is, which endpoint
serves it, which wire protocol it speaks, and who owns the process lifecycle. Anthropic speaks
a different protocol than OpenAI-compatible endpoints, yet both may be remote; Basalt and
Strata may speak OpenAI-compatible wire format yet need distinct lifecycle adapters; a local
endpoint behind another supervisor must not be "managed".

**Decision.**

1. **Protocol Adapter** (`IChatProvider` today: `OpenAiCompatProvider`, `AnthropicProvider`)
   owns request/response shaping, auth headers, streaming, tool-call mapping, usage parsing,
   error normalization. It never starts or stops processes. Capabilities are per
   connection/model profile, not inferred from provider names.
2. **Runtime Adapter** (future `IModelRuntimeAdapter`, stage 4) owns the lifecycle of a local
   process or attached endpoint: validate/start/stop/suspend/resume/health/metrics. It never
   shapes inference requests. `LlamaCpp` becomes the first adapter over the existing
   `LlamaServerBackend`; the `LlamaSwapModelSpec` YAML shape does not leak into the contract.
3. **Execution location** (`ManagedLocal` / `AttachedLocal` / `Remote`) is an explicit
   connection field, never derived from URL heuristics or `ProviderId`. `Remote` bypasses the
   workstation scheduler; `AttachedLocal` is probed and concurrency-limited but never stopped
   by Beacon; `ManagedLocal` requires a registered runtime adapter.
4. One workstation-level **Runtime Manager + scheduler** is the single owner of local resource
   decisions (leases, admission, eviction, TTL). Chat, Native, MAF and Pipeline request model
   use through one gateway; no component may bypass admission.
5. Exactly one supervisor may control a given local process. External `llama-swap` and the
   Beacon Runtime Manager must never both manage the same engine (TZ §2.2, §14.3).

**Consequences.** Protocol selection moves from `providerId == "anthropic"` string checks to
the connection's `Protocol` field (stage 2/3). `ModelBackendType` becomes a display/legacy
classification, not a routing decision. The CLI's mirrored default-URL table is replaced by
the shared `ProviderConnectionDefaults` (stage 1). Runtime state replaces
`LlamaSwapStatusDto` incrementally behind the existing proxy-status surfaces (stage 4/5).

---

## 7. Stage-1 scope decision (this change set)

Stage 1 stabilizes what exists without changing the runtime model:

- Shared `ProviderConnectionDefaults` (public): default base URLs for `openai`/`xai`/`anthropic`,
  strengthened `provider/model` validation shared by handlers, Web UI and CLI.
- Connection save/edit: defaults applied on create; empty Base URL never overwrites an existing
  value on update; custom providers require an explicit URL; explicit credential
  keep/replace/clear semantics.
- Remote model-backend upsert auto-maintains its provider connection in the same transaction
  (model editing never rewrites an unrelated connection's model).
- Readiness: credential required only for providers that mandate it; base-URL defaults resolved
  for legacy rows; workstation probe is protocol-aware (Anthropic `x-api-key` + `/v1/models`,
  no universal Bearer) and supports anonymous local endpoints.
- Tests for all of the above; UI adjusted minimally (connections page validation + key
  management). `BackendDialog`/`AgentModelTable` full rework stays stage 2.