# Экспериментальный MAF runtime для ProjectBeacon

Статус: экспериментальный workstation runtime. Выбор Native/MAF и базовая настройка рабочего места уже находятся в `main` (PR #402). Эта ветка (PR #406) закрывает интеграцию MAF в task pipeline, GitSync и runtime-pinned EvalPair. Native остаётся runtime по умолчанию; MAF — opt-in. Изменения не затрагивают SaaS и Control Plane.

## Назначение

Проверить Microsoft Agent Framework (MAF) `1.28.0` как альтернативный workstation runtime за существующим `IAgentRuntime`.

MAF отвечает за agent loop, streaming и внутреннее управление function calls. Beacon по-прежнему отвечает за:

- идентификаторы сессий и рабочее состояние диалога;
- provider connections, ключи и локальный model swap;
- выдачу/проверку Harness authorization;
- состав MCP-инструментов и project/task/subtask scope;
- Plan/Act и Planner/Actor/Review ограничения;
- argv command policy, approvals и формы подтверждения;
- изоляцию worktree, Git lifecycle и terminal pipeline tools;
- журнал tool execution, остановку сервисов, abort и восстановление.

MAF не получает прямой доступ к файловой системе, shell, Git или MCP executors. Ему показывается одна функция `beacon_execute_tool_batch`; внутренние вызовы проходят через текущие `NativeAgentToolCoordinator` и `NativeAgentToolExecutor`.

## Как включить

По умолчанию остаётся Native Runtime. Выбор доступен в **Настройки → Рабочие станции → Рабочая станция → Среда выполнения агента**. Настройка сохраняется сервером в desired workstation config и локально в `workstation.json`; значение по умолчанию — `native`, единственное альтернативное значение — `maf`.

В этом же разделе доступны параметры task workspace: `Branch` (постоянная локальная ветка/worktree на задачу) или `Snapshot` (временная изолированная копия), абсолютный корневой каталог worktrees и срок хранения объединённых worktrees. Значение срока `0` исключает worktrees из очистки. Истёкший срок не удаляет файлы автоматически: CLI показывает только чистые, неактивные worktrees с подтверждённым landing и требует отдельного подтверждения перед очисткой.

Политика landing/merge настраивается на уровне проекта в **Настройки проекта → Доставка**: уровень автономности, поведение при грязном checkout и автоматический revert после неудачной post-merge проверки. Она не смешивается с выбором workstation runtime.

Переключение runtime применяется при следующем запуске workstation daemon. После сохранения настройки перезапустите `beacon client`. На вкладке диагностики отображается фактически активный runtime и его версия; если выбранный runtime отличается от активного, UI показывает предупреждение о необходимости перезапуска.

Неизвестные/устаревшие значения (включая старый selector `opencode`) нормализуются в `native`. MAF остаётся экспериментальным и не меняет SaaS, Control Plane или pipeline lifecycle.

Выбор `agentRuntime` применяется к chat, pipeline и EvalPair. Обе стороны EvalPair закрепляют runtime в EvalRun и команде; daemon отказывается выполнять Eval, если runtime payload не совпадает с фактически активным runtime. Eval Harness token остаётся read-only (ContextRead + TaskRead), без pipeline lifecycle и внешних MCP grants. Transcript reference сохраняет префикс выбранного runtime (`native:session/...` или `maf:session/...`).

## Как устроен адаптер

```text
WorkstationDaemon
  └─ IBeaconAgentRuntime
       ├─ NativeAgentRuntime (default)
       └─ MafAgentRuntime (selected in workstation settings)
             ├─ NativeAgentProviderService / NativeAgentProviderSession
             │    └─ MafChatClient : IChatClient
             │         └─ existing IChatProvider
             │              ├─ OpenAI-compatible provider
             │              └─ Anthropic provider
             ├─ HarnessAgent
             │    └─ beacon_execute_tool_batch
             │         └─ NativeAgentToolCoordinator
             │              └─ NativeAgentToolExecutor
             ├─ NativeAgentSessionStore
             └─ MafSessionPersistence sidecar
```

MAF не вводит отдельную реализацию pipeline lifecycle: существующие `PipelineLifecycleHandlers`, `ManualSessionSpawner` и queue dispatcher остаются авторитетными. Planner/Actor/Review запускаются тем же `RunPipelineSession` command path. Workstation preflight, закрепление task-worktree и GitSync принимают оба локальных runtime (`native` и `maf`); Native остаётся предпочтением по умолчанию при автоматическом выборе станции.

## Tool execution и безопасность

- `MafBeaconToolBatchFunction` проверяет имена и форму аргументов относительно turn-specific tool catalog.
- Повторные state-changing calls в одном batch отклоняются.
- Native coordinator сохраняет порядок write/Git операций и параллельность безопасных read-only операций.
- MCP calls остаются в scope, который выдал Beacon для текущей команды.
- Command execution остаётся argv-only, с текущей workstation policy и формой approval.
- Approval/deny не делегируются MAF. MAF tool approval middleware и автоодобрение отключены; решает Beacon.
- Plan mode, pipeline role policy, terminal actions и worktree authorization остаются на стороне Beacon.
- MAF web search, file memory, agent skills, TODO provider и agent mode provider отключены: эти возможности либо не нужны этому эксперименту, либо имеют собственные Beacon-owned аналоги.

## Телеметрия и приватность

MAF Harness OpenTelemetry instrumentation отключена по умолчанию (`DisableOpenTelemetry = true`). HarnessAgent иначе добавляет instrumentation как для agent, так и для chat client; базовые spans содержат metadata, а специальная настройка захвата message content может добавлять prompts, responses, function arguments и tool results. Beacon не должен неявно отправлять такие сведения через process-wide exporters.

Для диагностики по умолчанию используются Beacon transcript, durable tool journal, локальные usage counters и workstation logs. Включение Harness telemetry должно быть отдельным осознанным opt-in с проверенными exporter endpoint, доступом и сроком хранения. Этот флаг отключает обе Harness-added instrumentation layers; он не отключает независимую instrumentation, которую приложение или сторонний SDK могут включить отдельно.
## Сессии и восстановление

MAF `AgentSession` сериализуется в отдельный локальный файл рядом с Beacon transcript (`*.maf-session.json`). Файл содержит историю и framework session state, не содержит provider credentials или Harness token.

Сохраняются только завершённые MAF runs. Если workstation останавливается посреди tool batch или model turn — в том числе из-за аварийного завершения процесса или отключения питания — последняя незавершённая MAF session не фиксируется и не воспроизводится после рестарта. Persisted `TurnStatus` с `Ended=false` считается прерванным, когда новый запрос запускается после восстановления runtime; активный in-memory turn до построения recovery prompt блокирует отправку второго запроса. При следующем запросе MAF получает recovery notice, текст прерванного пользовательского запроса из Beacon transcript (ограничен 12 000 символами) и компактную сводку durable tool journal только для прерванного turn. Сводка перечисляет имена инструментов и записанный execution status; raw arguments и result bodies не включаются, чтобы не повторно передавать чувствительные payload. Предыдущий turn мог оставить side effects, поэтому сначала требуется сверить эти записи с текущим состоянием проекта/worktree и только затем решать, что продолжать. Новый запрос пользователя передаётся отдельным блоком после recovery context. Beacon transcript/tool journal остаётся источником durable execution evidence; незавершённые side effects не запускаются автоматически повторно.

Сериализованный MAF session версионируется отдельно (`CurrentVersion`). Неизвестная версия или несовпадающий session ID приводят к явной ошибке, а не к молчаливому восстановлению пустой сессии.

## Ограничения PoC

- MAF tool execution проходит через одну batch-функцию. Это сохраняет Beacon security contract, но пока не использует MAF-native approval UX для каждого отдельного инструмента.
- После терминального Pipeline tool Native завершает turn сразу после результата Beacon coordinator. Harness MAF продолжает стандартный function-calling цикл ещё одним provider request после возврата batch-функции; сама batch-функция уже запрещает следующие tool calls. Это потенциальная дополнительная latency/модельная стоимость, которую benchmark должен считать отдельно. Не включаем `FunctionInvocationContext.Terminate` как shortcut: в текущей Harness persistence-цепочке раннее завершение может оставить сериализованную tool history без соответствующего function result. Пересматривать это можно только вместе с отдельной проверкой восстановления сессии.
- MAF compaction включается только когда Beacon передаёт `ContextLimit` и output reserve. В EvalPair необязательный `contextLimit` проходит через API и одинаково попадает в обе workstation-команды; CLI переносит его в `AgentPromptControls.ContextLimit`. Неположительное или некорректное значение, если параметр передан, отклоняется на границе API/CLI, а не приводит к тихому отключению compaction. При отсутствии параметра сохраняется прежнее поведение без compaction. Для Pipeline/Eval `PipelineTaskPreservingCompactionStrategy` защищает **все user-сообщения** (исходную задачу, recovery prompt и последующие запросы) во время MAF tool-result eviction и truncation. Первоначальный запрос восстанавливается из Beacon-owned transcript, если sidecar его уже потерял; user-сообщения остаются в исходном порядке и на исходных местах. Они не дублируются и не повышаются до system prompt. Старые tool results и промежуточные ответы по-прежнему могут быть уплотнены/удалены. Стратегия повторяет две стадии и пороги `ContextWindowCompactionStrategy`, но динамически увеличивает защищённый хвост до числа user-сообщений. API контекстной compaction в Harness отмечен Microsoft как experimental; Native продолжает использовать собственный checkpoint-based compaction.
- При provider finish reason `length` MAF, как и Native, запрашивает bounded continuation: максимум три дополнительных ответа. Если лимит снова исчерпан, turn завершается с явной ошибкой неполного ответа, а не с успешным статусом.
- `reasoning_effort=medium` для Qwen4 нормализуется в `high`, так как локальный Qwen4 chat template принимает `low`, `high`, `xhigh`.
- MAF и Native используют одни provider adapters; MAF не ускоряет саму генерацию токенов. Измерять нужно число model round-trips, суммарные токены и полную длительность задачи.
- Переключение runtime между уже существующими сессиями не является поддержанным сценарием сравнения: MAF использует свой versioned session sidecar.

## Протокол измерения производительности

Сравнение должно быть парным: Native и MAF запускаются на одном workstation и одном backend с одинаковой моделью, quantization, llama.cpp build, GPU layers, context size, temperature, sampling, output limit и разрешениями инструментов. Для Qwen4 в обоих вариантах нужно явно задавать одинаковый поддерживаемый reasoning level (например, `high`), а не сравнивать разные нормализации `medium`.

Для каждого замера:

1. Создать одинаковый чистый project snapshot/worktree и выполнить ту же задачу с тем же prompt и tool catalog.
2. Прогреть модель и runtime; один warm-up на каждый runtime не включать в статистику.
3. Запускать по очереди Native и MAF, меняя порядок между парами (Native→MAF, затем MAF→Native), чтобы уменьшить влияние прогрева и температуры GPU.
4. Выполнить не менее 10 измеряемых повторов на сценарий, без параллельных задач и без смены модели между повторами.
5. Сохранить сырые результаты каждого запуска, включая неуспешные попытки и повторы. Не удалять неудачные runs из отчёта.

Минимальный набор сценариев: обычный ответ без инструментов; несколько read-only calls; смешанный read/write batch; Actor, который изменяет файл и вызывает `subtask_report_result`; длинный контекст с одинаковыми лимитами и включённой для обоих runtime compaction. Для каждого сценария отдельно проверяются ожидаемый результат и фактический diff — скорость не компенсирует неправильное выполнение.

Каждый Native и MAF turn пишет privacy-safe строку метрик. `native metrics` и `maf metrics` имеют одинаковый набор полей: число provider requests, TTFT от запуска первого provider request до первого text/reasoning/tool-call события, длительность каждого provider request, input/output tokens и `turn_elapsed_ms` (время внутри runtime turn после получения model-task lease, включая финализацию). Native collector включает context-summary requests и transient retries. Токены summary requests отдельно накапливаются в `summary_input_tokens`/`summary_output_tokens` и входят в общие `input_tokens`/`output_tokens`, не изменяя durable session usage counters. Для Eval каждый runtime получает `MetricsCorrelationId`, равный `EvalRun.Id`; лог выводит его как `metrics_id`, чтобы сопоставить метрики с конкретной EvalRun без записи session ID. Обычные Chat/Pipeline calls не задают этот идентификатор, и `metrics_id` в них отсутствует. Строки не содержат prompt, tool arguments, tool results, session IDs или credentials. Полное время от отправки Pipeline-команды до завершения и process/host metrics собираются отдельно benchmark harness.

Собирать следующие значения:

- полное время от отправки pipeline-команды до её завершения;
- TTFT и длительность каждого provider request;
- количество model requests/round-trips, суммарные input/output tokens и фактический output tokens/sec;
- время исполнения инструментов отдельно от времени модели;
- число compaction/retry, ошибки и долю успешных runs;
- peak CPU, RAM/private working set и VRAM.

В отчёте сравнивать медиану и p95 по каждому сценарию, а также успешность и корректность diff. Отдельно показывать полное wall-clock и сумму времени provider requests: их разница приближённо показывает orchestration/прочие накладные расходы. Не смешивать cold-start и steady-state результаты. Порог приемлемой регрессии нужно зафиксировать до запуска замеров, а не выбирать после просмотра результатов.

Таблица результатов должна содержать commit SHA, model file/hash, llama.cpp build, workstation settings и по каждой паре Native/MAF — workload, wall-clock p50/p95, TTFT, model request count, tokens in/out, CPU/RAM/VRAM, success и diff-check. До проведения этих замеров никаких выводов об ускорении или преимуществе по производительности делать нельзя.

## Проверки перед решением о дальнейшем внедрении

1. Chat: streaming text/reasoning, usage, model switching, abort и восстановление после рестарта.
2. Инструменты: несколько read-only calls, смешанный read/write batch, cache и запрет повторного mutating call.
3. Human-in-the-loop: `run_command` и `service_start`, `once`/`always`/`deny`, pause/resume `IModelTaskLease`.
4. Pipeline: Planner, Actor, Reviewer; subtask-scoped MCP; terminal success/fail; timeout и stop services.
5. Local models: llama.cpp, Qwen4 reasoning levels, context compaction на длинной сессии.
6. Сравнение MAF и Native на одинаковой модели/задаче: wall-clock, TTFT, число model requests, input/output tokens, CPU/RAM и orchestration overhead.

Pipeline Planner/Actor/Review и `RunEvalTurn`/EvalPair закрепляют runtime на уровне каждой команды. `LaunchSessionHandler` сверяет желаемый runtime из `WorkstationJson` с фактически загруженным runtime из heartbeat `ProbeJson.agentRuntime.runtime` до перевода сессии в Active и постановки команды в очередь. Если heartbeat явно сообщает `available=false` или `healthy=false`, сервер также отказывает до очереди; повторная проверка выполняется перед выдачей Harness token. Старые Native-only heartbeat без вложенного runtime status (и Native status без readiness flags) остаются совместимы. Текущий MAF runtime должен отправлять ровно по одному boolean-флагу `available=true` и `healthy=true`; отсутствующие, дублирующиеся, неверно типизированные или false-флаги отклоняются. При несовпадении (например, пользователь выбрал MAF, но daemon ещё работает на Native) сервер возвращает Conflict с restart guidance; worktree и команда не создаются. Новый `RunPipelineSession` payload содержит `runtime` (`native` или `maf`); для старых payload без поля сохранена совместимость с Native-only по умолчанию. Выдача Harness token повторно сравнивает payload pin, конфигурацию и активный runtime, а daemon сверяет pin с локальным `IBeaconAgentRuntime.RuntimeId` до подготовки worktree и обращения за токеном. Это не позволяет выполнить устаревшую MAF-команду на Native или наоборот.

EvalPair выполняет аналогичную проверку до создания обеих EvalRun и команд; token issuance и daemon повторяют проверку перед dispatch. Runtime записывается в обе EvalRun и их payload. Eval token остаётся read-only (`ContextRead` + `TaskRead`), без pipeline lifecycle и external MCP grants; runtime-specific transcript reference позволяет различать `native:session/...` и `maf:session/...`. Daemon останавливает managed services до удаления временного Eval worktree; после abort повторная остановка не выполняется, поскольку `AbortAsync` уже подтверждает shutdown. CI покрывает runtime pinning, MAF EvalPair, read-only token, transcript identity и отказ при stale runtime. Live acceptance с локальной моделью, реальными MCP grants, approval/deny, отменой и restart recovery всё ещё обязателен перед решением о production.

MAF можно считать кандидатом на production только после зелёного CI и выполнения этих acceptance checks. До этого Native остаётся единственным default runtime.
