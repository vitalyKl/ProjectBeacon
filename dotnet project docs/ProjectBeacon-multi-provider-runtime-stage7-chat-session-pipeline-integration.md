# Stage 7 — ChatSession, MAF and Pipeline integration

Status: planning artifact for TZ stage 7 (§9 «Переключение моделей в Chat и Agent Runtime»,
§10 «Pipeline и несколько ролей»). Produced by the stage-7 sub-step 7a; references the
stage-6 design doc for the engine adapter contracts. Exit criterion (TZ §18): одна история
диалога и единое управление всеми локальными запросами — one conversation history and unified
management of all local requests.

## 1. TZ requirements (summary)

- §9.1 Inter-turn switching: Qwen/llama.cpp → Qwen/Basalt → Qwen/Strata → Muse/FreeToken →
  GPT/OpenAI → Claude/Anthropic; the ChatSession history stays shared; each new turn gets the
  selected model and its connection.
- §9.2 No provider/model switch inside an already started model turn; one turn (including
  generation continuations and tool-call round trips) is pinned to one provider execution
  session. Future model handoff is a separate orchestration feature, never an accident of a
  UI selection update.
- §9.3 Persistence: `SelectedModelDefinitionId` on the ChatSession; restore the last selected
  model when the chat opens; deleted/disabled model → explicit state requiring a new choice;
  never silently swap the saved choice for the global default; a user setting «use the
  default model for new chats» must exist.
- §9.4 Normalization before sending history to a new adapter: keep system/developer/user/
  assistant semantics and tool calls/results; handle unsupported messages/attachments without
  silently dropping images/documents (clear message or explicitly configured safe
  transformation); check history size against the target context window with output reserve;
  on overflow use the existing compaction/summarization strategy with an explicit journal
  event — never arbitrarily truncate the history start.
- §9.5 Native and MAF share one provider resolution and one execution gateway; the same
  Connection/Model Definition set works in both; reasoning/tool-calling parameters follow
  model capabilities; a provider change must not reset AgentSessionStore or history;
  provider-specific errors normalize identically.
- §10 Pipeline: roles may use different Model Definitions/Connections; every local pipeline
  request goes through the workstation-level scheduler; role bindings must not launch local
  models around the shared resource admission; concurrent role starts only with confirmed
  resources and allowed concurrency; waiting for resources shows a correct waiting status
  (not a hang); cancellation cancels the request and releases leases; remote providers do not
  reserve local VRAM; pipeline history records which model/connection/protocol/runtime
  executed each stage.

## 2. Current architecture (inventory, stage-6 baseline)

### 2.1 Server side

- `ChatSession` (`Domain/Entities/Chat/ChatSession.cs`) — **no model field**; status, usage,
  parts, agent mode, external session id.
- `User.ChatModelBackendId` (`Domain/Entities/Identity/User.cs:23`, `SetChatModel:154`) —
  the user-level preferred model; `GetChatModelHandler`/`SetChatModelHandler`
  (`Application/Agents/ChatModelHandlers.cs:10-61`).
- `ChatModelSelection` (`ChatModelHandlers.cs:66-107`) — `ResolveAsync`: the requested model
  string wins; otherwise the user preference resolves through `ResolveBackendModelId`
  (`beacon-local/{name}` for local engines, `ProviderModelId` otherwise);
  `ResolveContextLimitAsync` finds the backend `ContextSize` for the resolved model id.
- `SendChatPromptRequest(SessionId, UserId, Text, Model, ReasoningEffort, TaskId)`
  (`Application/Chat/ChatCommands.cs:90`); the handler resolves model + context limit
  (`Chat/ChatHandlers.cs:324-326`) and sends the device command.
- `ChatSessionDto` (`ChatCommands.cs:9`) — the session list payload for the UI.
- Pipeline: `PipelineSession` (`Domain/Entities/Tasks/PipelineSession.cs`) records `Role`,
  `ModelBackendId`, `LaunchSpec`, `AttemptNumber`/`RetryOfSessionId`, `ActivityJson`,
  `WaitingForUser` status. `SpawnedSession(ModelBackendId, ModelName, LaunchSpec)`
  (`Application/Tasks/ISessionSpawner.cs:11`); creation sites: `PipelineActorHandlers.cs:415`,
  `PipelineActorQueueDispatcher.cs:487`, `PipelineReviewHandlers.cs:204`,
  `PipelineLifecycleHandlers.cs:191,996`.

### 2.2 Web UI

- `Chat.razor:241-250` — loads the registry and the **user preference** (`GetChatModelCommand`)
  into component state `_model`; the per-session selection is not restored. `ChatDock.razor`
  mirrors it (`:179-188`). The prompt sends `_model` (`Chat.razor:411`, `ChatDock.razor:449`).
- `ChatPane.razor` — model bar, summary, switching/ready/not-loaded status, settings dialog
  (`ChatModelSettingsDialog.razor` over `ChatModelSelection.ResolveBackendModelId`).

### 2.3 Workstation client

- `DaemonChatSession.cs` — parses `model` from the command (`:78`), swap-model preparation
  (`EnsureSwapModelAsync`, `:243-244`), `SendPromptAsync(externalId, text, model, …)` (`:286`).
- `NativeAgentRuntime.cs:122-234` and `MafAgentRuntime.cs:108-224` — near-identical turn
  scheduling: `selectedModel = model ?? session.LastModel`, `modelChanged` resets token
  counters, `session.LastModel = selectedModel`, `beacon-local/` parsing, residency mapping
  (local → `GetModelResidency`, remote → `Attached`), work priority from the harness
  authorization, then `_llamaSync.RunModelTaskAsync(...)`.
- Turn pinning: the provider execution session opens once per turn with the turn's model
  (`MafAgentRuntime.cs:352 OpenSessionAsync(model)`; Native mirrors via the provider service).
- In-turn requests: `MafChatClient.cs:207` and `NativeAgentProviderService.cs:168-176` →
  `_llamaSync.RunModelRequestAsync` — both runtimes already share the one scheduler
  (`ModelExecutionScheduler`), satisfying the §10 «единый scheduler» structurally.
- §9.4 machinery exists: `HarnessContextLimits` (compaction ratios, reserve, pass bounds),
  `HarnessContextBudget`, `HarnessRequestCompactor` (preflight/aggressive/minimal wire-level
  compaction), `NativeAgentContextBuilder` (checkpoint compaction with
  `session.RecordHarnessEvent("compaction" | "compaction-emergency" | "compaction-fallback" |
  "compaction-elide", …)` at `:113,193,206,218`), `MafChatClient` overflow-retry compaction
  with logging, `ClientLlamaSwap.ProbeContextWindowAsync` (probed n_ctx).

## 3. Design

### 3.1 Per-session model persistence (§9.3, sub-stage 7b)

- `ChatSession` gains `SelectedModelBackendId` (`Guid?`) + `SetSelectedModelBackend(Guid?)`;
  EF configuration + migration (nullable FK-free Guid column, additive).
- `ChatSessionDto` carries the selection; `SendChatPrompt` resolution order becomes:
  1. `request.Model` (explicit per-prompt choice) — and **persists it onto the session** when
     it resolves to a registry backend;
  2. the session's `SelectedModelBackendId` (restored choice);
  3. `User.ChatModelBackendId` (the default for **new** chats only — the existing setting is
     the §9.3 «use the default model for new chats» preference).
- A saved selection whose backend row is gone is **not** silently replaced: the handler
  returns an explicit «selected model is no longer available; choose a model» state (Result
  error / DTO flag) and the UI requires a new choice. The dangling Guid stays on the session
  until the user picks again (audit value).
- UI: opening a chat restores `SelectedModelBackendId` into the picker; a dangling selection
  renders the explicit unavailable state instead of the default.

### 3.2 Shared execution gateway (§9.5, sub-stage 7c)

- Extract the duplicated turn-scheduling resolution from `NativeAgentRuntime`/
  `MafAgentRuntime` into one internal Cli component (e.g. `AgentTurnScheduler` in
  `AgentHarness/`): model string → (`isLocal`, `localModelName`, residency, work priority)
  → `_llamaSync.RunModelTaskAsync` invocation. Both runtimes call it; behavior is
  byte-identical, pinned by parity tests.
- Provider resolution (credentials, protocol adapters) stays runtime-specific by necessity
  (MAF HarnessAgent vs the native provider service), but both consume the same registry rows
  and connections — already true; the gateway makes the shared part explicit and greppable.
- Provider-specific errors normalize through the existing harness error paths; 7c adds a
  parity test asserting the same error shape from both runtimes for a stubbed provider
  failure.

### 3.3 Turn pinning and inter-turn switching (§9.1/§9.2, sub-stage 7d)

- No production change expected; 7d pins the contract with tests: one turn opens exactly one
  provider execution session (a mid-turn `model` change cannot take effect — the turn's model
  is captured at `SendPromptAsync`); inter-turn switching across `beacon-local/llama`,
  `beacon-local/basalt`, `beacon-local/strata` and provider model ids keeps one shared
  message history; `modelChanged` resets the token counters but never the history.

### 3.4 Normalization gaps (§9.4, sub-stage 7e)

- Compaction with explicit journal events, the context budget with output reserve, and the
  overflow-retry ladder already satisfy §9.4's size/compaction rules — 7e pins them with
  journal-event assertions on the existing compaction tests instead of rebuilding them:
  native `compaction` / `compaction-fallback` / `context-overflow-retry`
  (`NativeAgentContextBuilder`, `NativeAgentModelStepRunner`) and MAF
  `context-overflow-retry` / `request-context-guard` (`MafAgentRuntime`), all read back
  through `ReadHarnessEventsAsync`.
- Attachment inventory result: chat prompts are text-only by design — `ChatPart` kinds are
  text/tool/question, the chat UI has no attachment input, and `DaemonChatSession`/runtimes
  carry plain text. Agent-side task attachments never enter a model turn silently: the MCP
  read path returns text inside an untrusted-data envelope, verified raster images as image
  content, and rejects other media types with an explicit message
  (`McpTaskApiTools.TaskReadAttachment`). Conclusion: there is no silent-drop path to fix;
  a future chat attachment feature must carry the §9.4 rule with it.

### 3.5 Pipeline stages (§10, sub-stage 7f)

7f inventory result — §10 is already implemented structurally; the sub-stage adds the two
missing cancellation tests and resolves Q4/Q5:

- Single scheduler: both runtimes submit every turn (and every in-turn request) through
  `DaemonLlamaSync` → `ModelExecutionScheduler` (`ModelExecutionScheduler.cs:35,56`); the
  gateway (7c) maps `HarnessAuthorization.PipelineRole` → `ModelWorkPriority.Pipeline`, and
  `RunPipelineSessionDispatchTests` pins `capturedAuthorization.PipelineRole == role` plus the
  `BEACON_PIPELINE_ROLE` MCP environment. Role bindings cannot bypass admission: the spawner
  never produces a process spec the daemon runs outside the queue.
- LaunchSpec / per-stage history (Q4 RESOLVED): `ManualSessionSpawner.SessionFrom`
  (`ISessionSpawner.cs:62-87`) emits an engine-aware spec via
  `ILlamaSwapCatalog.BuildLaunchSpec(..., BackendType.EngineKey())` for local engines
  (`SessionSpawner_LocalEngineBackend_GettsProcessLaunchSpec`, Basalt/Strata theory) and
  **no** process spec for remote providers — `SpawnedSession(null-launchSpec, "provider/model")`
  (`SessionSpawner_DoesNotCreateLlamaSwapLaunchSpec_ForRemoteProviders`). Stage history =
  `PipelineSession.Role + ModelBackendId + LaunchSpec + AttemptNumber/RetryOfSessionId`;
  connection/protocol identity travels through the registry row
  (`LocalModelBackend.ConnectionId` → `AgentProviderConnection.Protocol`,
  `AgentProviderConnection.cs:22`); the executed runtime (native/maf) is recorded in the
  `RunPipelineSession` command payload. No new columns needed.
- Remote-no-VRAM: remote turns resolve to `Attached` residency (7c gateway) → the scheduler
  runs them directly without admission or VRAM accounting (`AttachedTask_RunsDirectlyAlongsideExclusiveTask`).
- Waiting status (Q5 RESOLVED): waiting is a first-class `SessionStatus.WaitingForUser`
  (`PipelineSession.cs:81-88`) set by the workstation progress report
  (`WorkstationCommandHandlers.cs:856-909`, which also flips the actor subtask to
  `SubtaskStatus.WaitingForUser` and renews the command lease beyond the normal turn window —
  `CommandRecoveryTests.WaitingForUserLease_IsRenewedBeyondNormalPipelineTurnWindow`), while
  the form payloads live in `ActivityJson` (`PipelineActivityV1`). The UI presents it as a
  distinct warning state, never a hang (`TaskDetailState.cs:300-320`, `TaskDetail.razor:59-61`,
  `PipelineActivityPanel.razor:115-156`, `TaskPipelinePanel.razor:483`, resx keys
  `WaitingForUser`/`PipelineWaitingForUser` ×5 locales).
- Cancellation: `AbortAsync` cancels the turn CTS and awaits the active task before stopping
  managed services (`NativeAgentRuntime.cs:326-366`, MAF mirrors); the CTS token is the one
  passed to `RunModelTaskAsync`, and both queue paths release the ticket on cancellation
  (`ModelExecutionScheduler.cs:114-124` catch → `Complete`, `:49-53` `using` lease disposal).
  7f adds `CancelledTurn_ReleasesItsTicketForTheNextQueuedTask` (cancel mid-run → the next
  queued ticket is dispatched) and `CancelledQueuedTask_KeepsTheSchedulerAdmittingWork`
  (cancel while queued → the scheduler keeps admitting work). Runtime-level abort behavior
  was already covered (`AbortAsync` tests, `CancelFirstModelTaskLlamaSync` parity).

### 3.6 Cross-provider E2E (sub-stage 7g)

- Delivered as `CrossProviderE2ETests` (Cli.Tests): a loopback TCP wire server serves the real
  OpenAI-compatible SSE and Anthropic Messages SSE shapes, the control plane is stubbed with one
  OpenAI-compatible and one Anthropic connection, and a local `beacon-local/model-a` slot is
  ticked onto the same port. Both runtimes drive alternating turns local → openai → anthropic →
  (null model) through the production provider dispatch and assert: the connection row selects
  the wire adapter and its credentials (no auth locally, Bearer for OpenAI, x-api-key plus
  `anthropic-version` for Anthropic); every turn's model pins to the wire; one shared history
  survives the protocol switch (both wire shapes' assistant replies appear in later requests);
  the gateway admits the local turn as `(Exclusive, Interactive)` and the remote turns as
  `Attached` — remote never reserves local VRAM (TZ §10).
- Error normalization: HTTP 400 from either provider on either runtime ends the turn with the
  normalized `HTTP 400` provider error and no admission.
- Docs sweep closes the stage: `features.md` and `AGENTS.md` record the per-session model
  selection, the shared execution gateway, and the E2E surface.

## 4. Sub-stage plan

- **7a** Inventory + this design doc.
- **7b** `ChatSession.SelectedModelBackendId`: entity, migration, DTO, handlers, resolution
  order, dangling-selection state, UI restore + explicit state, resx ×5, tests.
- **7c** Shared execution gateway: extract `AgentTurnScheduler`, Native/MAF parity tests,
  error-normalization parity test.
- **7d** §9.1/§9.2 contract tests: turn pinning, inter-turn switching across engines,
  shared history.
- **7e** §9.4: journal-event assertions on the existing compaction tests (native + MAF);
  attachment inventory concluded — chat is text-only, MCP attachment reads are already
  explicit (§3.4), no code change.
- **7f** §10: inventory confirmed the structural implementation (single scheduler, engine-aware
  LaunchSpec, `WaitingForUser` status, abort→CTS); added the two cancellation/lease-release
  tests; Q4/Q5 resolved — no schema or field changes (§3.5).
- **7g** Cross-provider wire E2E (`CrossProviderE2ETests`, both runtimes), docs sweep,
      acceptance checklist closed.

## 5. Acceptance checklist (TZ §9/§10, §18 stage 7)

- [x] The selected model persists per ChatSession and is restored when the chat opens. (7b)
- [x] A deleted/disabled saved selection shows an explicit state and requires a new choice;
      the global default is never substituted silently. (7b, `ChatModelUnavailable`)
- [x] «Use the default model for new chats» exists as a user setting (the existing
      `User.ChatModelBackendId` preference counts, per §7 Q2). (7b)
- [x] Inter-turn switching works across llama.cpp/Basalt/Strata/FreeToken/OpenAI/Anthropic
      with one shared history. (7d `ChatModelSwitchingTests`)
- [x] A turn (including tool-call round trips) is pinned to one provider execution session.
      (7d mid-turn rejection test)
- [x] Native and MAF share one execution gateway and one provider resolution; provider
      errors normalize identically. (7c `AgentTurnScheduler` + parity tests)
- [x] Overflow uses the existing compaction strategy with an explicit journal event; the
      history start is never arbitrarily truncated. (7e journal-event assertions)
- [x] Attachments/images are never dropped silently when the target model cannot handle them.
      (7e: no silent-drop path exists — §3.4)
- [x] Every local pipeline request flows through the workstation scheduler; role bindings
      cannot bypass resource admission. (7c gateway + §3.5 inventory)
- [x] Waiting for resources presents a waiting status, not a hang; cancellation releases
      leases; remote roles reserve no local VRAM. (7f tests + §3.5)
- [x] Pipeline history records the model (and, on a confirmed gap, connection/protocol/
      runtime) per stage. (Q4 resolved: registry row carries connection/protocol; runtime is
      in the command payload — §3.5)
- [x] Cross-provider E2E passes. (7g `CrossProviderE2ETests`: real OpenAI/Anthropic wire
      shapes, both runtimes, one shared history, normalized errors, admission semantics)

## 6. Non-goals

- Mid-turn model handoff between providers (TZ §9.2: a future orchestration feature).
- Server-side transcript rewriting; normalization lives in the workstation harness.
- New UI kits or chrome beyond the existing chat pane/dialog patterns.
- Hosted provider execution; the workstation client stays the only local executor.

## 7. Open questions (fail-closed until confirmed)

- **Q1 Persistence shape:** `SelectedModelBackendId` stores the registry Guid (TZ
  «SelectedModelDefinitionId»). Arbitrary provider model strings that do not resolve to a
  registry row stay transient per prompt — a Guid cannot point at nothing. Revisit only if
  the UI needs to persist provider-side picks.
- **Q2 «Default for new chats» setting:** the existing `User.ChatModelBackendId` preference
  already acts as the default; 7b documents it as that setting. A separate boolean toggle is
  deferred until a user need is confirmed.
- **Q3 Attachment normalization depth:** RESOLVED by the 7e inventory — chat is text-only
  (no attachment path exists to normalize) and agent attachment reads are already explicit
  (§3.4). No code change; the rule travels with any future chat attachment feature.
- **Q4 LaunchSpec contents:** RESOLVED by the 7f inventory — the spawner already emits an
  engine-aware spec for local engines and no process spec for remote providers; connection/
  protocol identity travels through `LocalModelBackend.ConnectionId` →
  `AgentProviderConnection.Protocol`, and the executed runtime is in the `RunPipelineSession`
  command payload. No new LaunchSpec fields (§3.5).
- **Q5 Waiting-status surface:** RESOLVED by the 7f inventory — waiting belongs to and already
  lives in both surfaces: `SessionStatus.WaitingForUser` (distinguished from a dead session,
  lease renewed beyond the turn window) and `ActivityJson` form payloads; the UI renders a
  distinct warning state (§3.5).