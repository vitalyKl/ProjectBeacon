# ProjectBeacon — аудит функциональности и план реорганизации

Дата исходного аудита: 4 декабря 2026  
Последнее обновление продуктовых решений: 5 декабря 2026  
Последняя сверка реализации и статусов: 15 декабря 2026  
Проверенный `main`: `0d8a3c3053c005756bd8b0733e970cf27a87e5a3`  
Базовая ветка: main  
Базовый commit: e3dc3ff0f5e3aab800ee1ba144cf2a9c2a674701  
Версия: 0.7.6.0  
Рабочая ветка: audit/product-model-decisions-2026-12-05  
Статус: аудит находится в исполнении. Продуктовые решения 5 декабря приняты и задокументированы; реализация ведётся отдельными проверяемыми workstream/PR. Статусы сверены с `main` на 15 декабря 2026.

## 1. Резюме

Проект уже содержит большую часть базовых механизмов системы совместной работы человека и локальных AI-агентов: управление задачами, pipeline Planner/Actor/Review, локальное исполнение на workstation, модели и профили, MCP, проектные знания, предложения на изменение, Git delivery, roadmap/releases и операторский SaaS-контур.

Основная проблема не в отсутствии базовых механизмов, а в том, что пользовательские сценарии распределены между несколькими экранами и настройками, а некоторые внутренние механизмы представлены пользователю как самостоятельные подсистемы. Это повышает стоимость освоения и создаёт дублирование управления.

Основные выводы:

1. Не удалять существующие доменные функции только ради сокращения меню. Сокращать нужно количество конкурирующих способов выполнить одну задачу и число мест, где пользователь должен искать состояние операции.
2. Сохранить Board и Backlog как разные представления одной системы задач.
3. Сохранить Task Detail как центральный рабочий контекст, но удерживать его секции и действия в понятной иерархии. Не переносить task pipeline в отдельную несвязанную систему.
4. Ограничить ChatDock ролью быстрого доступа. Полный сценарий работы с диалогами должен оставаться в /chat.
5. Развести понятия Agent configuration, workstation runtime и project configuration.
6. Сгруппировать Context, Decisions, Constraints и Proposal review как одну область проектных знаний, не сливая разные типы данных и правила их утверждения.
7. Связать Roadmap, Releases, Version Policy и Git delivery в общий пользовательский сценарий доставки, сохранив текущие доменные границы.
8. Добавить клиентский организационный контекст: сейчас Control Plane управляет организацией, а клиентские приглашения и участники представлены преимущественно на уровне проекта.
9. Добавить поиск по содержимому проекта и единый центр событий/уведомлений. Текущая Command Palette — навигация, а не поиск по данным.
10. Не сводить продукт к B2B: наряду с Team/Organization workspace поддержать Personal workspace для solo-разработчика и self-service оплату личной картой. Коммерческая реализация (checkout, подписки, webhooks, возвраты, сверка платежей) остаётся отдельным workstream и не смешивается с UI-консолидацией.

Этот документ задаёт целевую модель и порядок изменений. Он не является разрешением на массовый rewrite или удаление существующих контрактов.

## 2. Основание и методика

Проверен текущий main на указанном commit:

- инвентаризировано дерево репозитория (1 472 файла);
- проверены все customer-facing Razor-страницы и основные shared-компоненты;
- проверены task UI-компоненты и текущий контракт Pipeline;
- проверены MainLayout, CommandPalette и ControlLayout;
- сопоставлены README, feature index, design document, UI/UX roadmap, MCP host contract, SaaS operator foundation, task pipeline contract, task attachments contract и UI implementation journal;
- проверена фактическая версия в Directory.Build.props.

Статический аудит не подтверждает визуальную корректность на всех разрешениях и не заменяет браузерную проверку. Последний UI implementation journal фиксирует успешный CI, но отмечает, что браузерная визуальная регрессия и проверка указанных ширин ещё не выполнены.

### Приоритеты достоверности

При конфликте источников использовать следующий порядок:

1. Текущий код и исполняемые тесты на целевом commit.
2. Актуальные контракты backend/API/MCP и security-тесты.
3. Актуальный пользовательский UI и его сценарии.
4. Документация с явно подтверждённой датой проверки.
5. Старые roadmap, импортированные заметки и архивные планы — только как исторический контекст.

Нельзя считать функцию реализованной только потому, что она описана в roadmap или существует интерфейс/DTO. Нужны handler/API/CLI implementation, authorization, persistence, tests и пользовательская точка входа там, где она необходима.

## 3. Продуктовые инварианты, которые нельзя нарушить

- ProjectBeacon остаётся hosted multi-tenant SaaS. B2B не является единственной коммерческой моделью: Personal workspace и покупка индивидуальной подписки своей картой входят в целевой hosted-продукт. Customer self-hosted deployment и self-host licensing не становятся целями этого workstream.
- Control Plane остаётся отдельным операторским контуром на отдельном host. Его маршруты, аутентификация и авторизация не смешиваются с клиентским приложением.
- Веб-хост не читает пользовательский диск и не запускает пользовательские модели. Локальные файлы, процессы, модели и рабочие деревья принадлежат enrolled workstation и beacon client.
- NativeAgentRuntime — текущий runtime для локального agent execution. Старые упоминания OpenCode как поддерживаемого runtime не должны влиять на новую структуру интерфейса или документацию.
- User-level agent configuration не копируется в каждый проект. Проектная конфигурация и применение настроек к конкретной workstation остаются отдельным scope.
- Project и Organization — разные границы доступа. Проектное членство не является заменой организационного членства. **Реализация подтверждена в merged PR #396 (8 декабря 2026):** прямое Project invitation создаёт только `ProjectMember`, не создаёт `OrgMember` и не принимает/истекает отдельное Org invitation. Тот же контракт соблюдается при регистрации через Project invitation. Обе границы членства остаются независимыми.
- Project membership, workstation ownership и runtime binding независимы. Участник проекта не обязан владеть компьютером; владелец устройства отдельно соглашается подключить его к проекту, после чего авторизованные участники могут использовать этот общий runtime в пределах task/pipeline policy.
- Solo-разработчик является полноценным целевым пользователем наряду с командами. Целевая модель содержит Personal и Team workspaces; текущая таблица `Orgs` остаётся внутренним tenant-контейнером до отдельной миграции модели.
- Task pipeline сохраняет серверную оркестрацию, сериализацию Actor-очереди для одной задачи, review verdicts, retry, cancellation и GitLand authorization.
- Git merge/landing не превращается в локальную кнопку, обходящую server policy, pinned review evidence или workstation boundary.
- Предложения и legacy review records нельзя удалять без миграции всех существующих review сценариев и сохранения истории.
- Внутренние диагностические сведения и секреты не должны становиться доступными пользователям или агентам через новые агрегирующие экраны.

## 4. Целевая информационная архитектура

Предлагается пять пользовательских областей. Это уровни навигации и ответственности, а не требование создать пять монолитных страниц.

### 4.1 Workspace

Ежедневная работа над проектом.

- Overview — оперативная сводка, активные задачи и проблемы, состояние workstation.
- Work — Board и Backlog как два представления общего набора задач.
- Task Detail — центральный контекст конкретной задачи, её работа, pipeline, контекст, discussion, workspace и артефакты.
- Chat — основное рабочее пространство диалогов с агентом.

Pipeline показывается в контексте задачи и в оперативной сводке, когда есть активная работа. Самостоятельная верхнеуровневая страница Pipeline не вводится без доказанной необходимости.

### 4.2 Project Knowledge

Знания, решения и изменение проектных правил.

- Context — разделы проектного контекста, описание проекта, история, restore, export.
- Decisions — принятые и устаревшие решения, supersede и revision history.
- Constraints — правила и ограничения. Пока остаются частью экрана Context, поскольку именно там реализована текущая работа с ними; отдельный route оправдан только при росте самостоятельного workflow.
- Review Inbox — единый вход для предложений и reviewable drafts. Внутренние legacy-типы не должны создавать несколько пользовательских inbox.

Это навигационное объединение. Decision, Constraint, ContextSection и Proposal остаются разными доменными типами со своими правами и переходами.

### 4.3 Delivery

Планирование и поставка изменений.

- Roadmap — Milestones и Releases.
- Release lifecycle — подготовка кандидата, проверки, публикация, Hotfix и forward-port.
- Git / PR / CI — состояние task branch, commits, pull request, review, checks и landing.
- Reports — отчёты проекта и контекстная стоимость.

На первом этапе не требуется вводить отдельные страницы для каждого Git-действия. Нужна единая видимость состояния delivery. Version Policy и Git policies остаются настройками проекта, но должны иметь понятные ссылки из Delivery.

### 4.4 AI & Runtime

Конфигурация агента и среда исполнения.

- Agents — Agent Profiles, user-level templates, role bindings и профили поведения.
- Models — model registry и настройки провайдеров.
- Task Kinds — типы задач и их фазы.
- Workstations — устройства, их здоровье, настройки локальной среды, обновления daemon и история команд.
- Connections — provider connections и project MCP servers.
- Runtime diagnostics — состояние и диагностика конкретной workstation, а не глобальная настройка агента.

Разделение по смыслу:
- Agent configuration отвечает за то, как агент действует.
- Model/Provider configuration отвечает за модель и подключение.
- Workstation отвечает за то, где выполняется работа.
- Project binding связывает проект и локальную рабочую среду.
- MCP servers отвечает за внешние инструменты и выданные им разрешения.

### 4.5 Administration

Управление доступом и настройками.

- Project Settings — общая информация, Git policy, Version Policy, Proposal Policies, folder/runtime binding, project members, labels.
- Organization — организация, участники, приглашения, проекты, entitlement/subscription, billing и data export.
- Account & Security — пароль, TOTP, session/security settings.
- Preferences — appearance, language, timezone.
- Billing — клиентский просмотр счетов и доступных сведений о подписке.

Control Plane сюда не включается. Он остаётся отдельным приложением/host с собственной навигацией.

## 5. Инвентаризация функций и решения

Легенда:
- KEEP — сохранить текущую функцию и основной workflow.
- GROUP — изменить группировку или навигацию без изменения доменной модели.
- SPLIT — разделить перегруженный экран/контекст на самостоятельные части.
- SIMPLIFY — ограничить дублирующее или избыточное поведение.
- GAP — отсутствующая или незавершённая функция.
- VERIFY — нужна дополнительная проверка контракта/поведения до принятия решения.
- DEFER — не включать в текущую консолидацию.

### 5.1 Workspace и управление задачами

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Оперативный Dashboard | Dashboard | KEEP | Сохранить как обзор текущей работы, не возвращать туда административные формы проекта. В Recent Tasks показывать источник даты (Created/Completed); не называть его историей последней активности, пока нет полноценной истории изменений Task. |
| Kanban Board | Board | KEEP | Сохранить как основной оперативный способ менять статусы |
| Backlog | Backlog | KEEP | Сохранить как список для сортировки, фильтрации и планирования; не сливать с Board |
| Task Detail | TaskDetail | KEEP + STRUCTURE | Оставить центральной страницей задачи; сохранить primary actions, Work, Pipeline, Context, Discussion, Workspace и Agent Results & Findings; внутри Pipeline отдельно показывать safe ReviewRun evidence и immutable RemoteLandingProof, не смешивая их с пользовательскими Review Notes; вынести ожидающие agent forms в отдельную область Requests |
| Task steps | TaskDetail | KEEP | Оставить небольшими чек-листами внутри задачи |
| Dependencies | Task/Task API/MCP | KEEP | Должны быть видны в контексте задачи и учитываться при планировании; не превращать в отдельный task tracker |
| Comments / Discussion | TaskDiscussionPanel | KEEP + CLARIFY | Оставить для разговорной истории и замечаний участников. Показывать относительную подпись автора (You / Participant) и локальные дату/время; не раскрывать login/email/UserId других участников. |
| Review Notes | TaskReviewNotesPanel | KEEP + CLARIFY | Оставить как структурированные заметки ревью; визуально объяснить разницу с Discussion |
| Task Workspace | TaskDetail / Task workspace tools | KEEP | Сохранить как артефакты задачи, созданные агентами и людьми |
| Attachments | TaskAttachmentsPanel | KEEP — lifecycle gaps | PostgreSQL metadata+bytea, bounded upload/type validation/project quotas and safe download are implemented. Composite tenant FKs bind metadata to `Tasks(ProjectId, Id)` and payload to `TaskAttachments(ProjectId, Id)`; migration runs a read-only-data preflight and aborts before DDL on mismatch. Individual delete/restore, antivirus/quarantine, expiry/retention and dedup remain GAPs. |
| Task phases / Task Kinds | Agents / TaskKindEditor и TaskDetail | GROUP | Управление типами задач в AI & Runtime; назначенные фазы остаются видимы в Task Detail |
| Subtasks | Task Work panel / Pipeline | KEEP | Оставить частью Pipeline задачи; не создавать отдельный независимый backlog подзадач |
| Pipeline sessions | PipelinePanel / ActivityPanel | KEEP | Сохранить историю Planner/Actor/Review и диагностику в задаче |
| Pipeline actions | TaskDetail / PipelineDialog | SIMPLIFY PRESENTATION | Сгруппировать primary, secondary и destructive действия; не убирать retry/cancel/reopen/force-close без замены сценария. RestartPipeline отклоняется сервером для Done/Closed задач и при наличии immutable RemoteLandingProof; post-delivery work продолжается follow-up task/hotfix. Retry сохраняет каждую PipelineSession как отдельную попытку с one-based AttemptNumber и RetryOfSessionId. |
| Pipeline activity | PipelineActivityPanel / PipelinePendingFormsPanel | KEEP + SPLIT PRESENTATION | Оставить ленту активности по сессиям; интерактивные формы вынести в отдельную область Agent Requests, не теряя answer state |
| Context brief | TaskContextPanel | KEEP | Оставить предварительный просмотр собранного контекста и бюджета в задаче |
| ChatDock | MainLayout / ChatDock | SIMPLIFY | Сделать quick interaction: текущий диалог, короткий prompt, краткий статус и переход в /chat с сохранением sessionId и текущего taskId; full Chat повторно проверяет Task/Read и сохраняет контекст в последующих prompts. Убрать дублирующие полноценные controls по мере проверки parity |
| Full Chat | /chat | KEEP | Единственное полное рабочее место для истории, сессий, модели, streaming, tool calls, forms, Plan/Act, retry и abort. Новую сессию запускаем только на online workstation владельца текущего аккаунта; attachment runtime другим участником не раскрывает его private provider credentials. |
| Global command palette | CommandPalette | RENAME / CLARIFY | Называть Navigate/Commands или явно обозначить навигационное назначение. Не обещать поиск содержимого |
| Project-wide data search | `/search`; desktop navigation, Ctrl+K and mobile More | KEEP — v1 shipped, scoped to active project | Deterministic substring search covers active project metadata, Tasks (title/description/review notes), Context, Decisions, Reports and Releases when Release Management is enabled. Requires verified Human + `Project/Read`; exact ProjectId, EF filters and PostgreSQL RLS remain active; query length 2–120, result cap 1–50, bounded snippets and title-first ranking. Does not provide cross-project/Org search, RAG/embeddings, filesystem scanning or AuditEvent search. Project-wide v1 is merged in PR #411; any cross-project search remains a separate future GAP. |

Task UI прошёл отдельную компоновочную работу. PR #273 merged; Agent Requests, Agent Results & Findings, actor-aware WorkspaceIndex/WorkspaceRead и fixed-viewport/inner-scroll layout уже находятся в main. Сохраняются permission gates из #302/#305; browser verification fixed viewport и task scroll ownership остаётся обязательной.

Проверка фактических вызовов Application handlers выявила route-level регрессию: `ListProjectTasksHandler` требует `ActorContext` и проверяет `Task/Read`, но исходные вызовы в `Backlog.razor` и `Roadmap.razor` передавали только request и тем самым использовали пустой actor. В результате оба экрана могли получать Forbidden вместо списка задач, хотя `Board`, `ContextCostReport` и HTTP endpoint передают actor явно. Исправление call sites и member regression tests вынесены в отдельный PR #284.

Отдельно `DeleteTaskHandler` требует `Task/Delete`, который `AuthorizationService` относит к Project Administer. При этом Backlog и Task Detail показывали destructive Delete всем участникам. PR #284 скрывает эти affordances при отказе того же permission check и оставляет участникам разрешённые Task Read/Create/Update действия.

### 5.2 Project Knowledge

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Context sections | Context | KEEP | Оставить основным источником проектного контекста. UI поддерживает Project/Repo/Path/Task scope, фиксирует scope существующей секции при редактировании, показывает Reviewed/NeedsReview и ведёт к Inbox для проверки черновиков. Compile имеет отдельный target selector; Task scope компилируется при Task/Read, но не экспортируется в общий AGENTS.md. |
| Project description | Context / Project Settings | CLARIFY OWNERSHIP | Определить одну основную точку редактирования и показывать ссылку из другой |
| Context history / restore | Context | KEEP | Сохранить revision history и восстановление как новую ревизию |
| Export AGENTS.md | Context | KEEP | Оставить экспортом проекции контекста, не превращать файл в отдельную систему хранения |
| Constraints | Context | GROUP | Визуально отделить от обычных секций, но пока не выносить в отдельный route |
| Decisions | Decisions | GROUP | Оставить самостоятельный экран в Project Knowledge |
| Proposal Inbox | Inbox | KEEP + GROUP | Единый центр reviewable changes |
| Legacy review records | Inbox | MIGRATE GRADUALLY | Оставить до перевода всех старых сценариев. Не удалять только потому, что появился Proposal |
| Proposal diff / base revision / conflict | Inbox | KEEP | Сохранить прозрачное сравнение, конфликт revision и человеческое подтверждение |
| Bulk review | Inbox | VERIFY | Оставлять только при сохранении проверок прав и индивидуальной корректности каждой операции |
| Auto-apply policies | Project Settings | KEEP | Сохранить явную политику с разделением project permission и profile permission |
| RepoPatch | Proposal Inbox / Git policy | DEFER EXPANSION | Не расширять на произвольный код; текущие ограничения documentation-only сохраняются |

Ключевая задача — не объединить Decision, Constraint и ContextSection в общий CRUD. Нужно унифицировать точку входа, фильтры, статусную модель и review navigation, сохранив разные инварианты домена.

### 5.3 AI & Runtime

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Agent templates | Agents | KEEP | Оставить user-level |
| Agent Profiles | Agents | GROUP | Сделать явной частью Agent configuration |
| Role bindings Planner/Actor/Review | Agents | KEEP | Сохранить как настройки pipeline режима |
| Model registry | Agents / Model table | GROUP | Сгруппировать под Models |
| Model runtime / reload / unload | Agents | SPLIT PRESENTATION | Перенести к runtime status выбранной workstation; не дублировать model configuration |
| Runtime diagnostics | Agents и Workstations | CONSOLIDATE | Единый источник статуса для выбранного устройства; в Agents оставить краткую сводку и ссылку |
| Task Kinds | Agents | KEEP | Сохранить отдельно от обычных Agent Profiles, но под одной областью AI & Runtime |
| Project MCP Servers | Agents | GROUP | Показывать вместе с Connections и project-level security scope |
| Provider Connections | Connections | KEEP | Оставить отдельным пользовательским контекстом |
| Workstation enrollment | Workstations | KEEP | Сохранить отдельным onboarding action |
| Device inventory / revoke | Workstations | KEEP | Сохранить, добавить явный selected-device context |
| Workstation paths and policies | Workstations | KEEP + ADVANCED | Простые сценарии — основной вид; raw paths and executables — Advanced |
| Probe / install | Workstations | KEEP + SIMPLIFY | Показывать проверку готовности и необходимые действия, не превращать список пакетов в отдельный продукт |
| Daemon updates | Workstations | KEEP | Оставить в workstation lifecycle |
| Command history | Workstations | KEEP | Оставить для диагностики и контроля команд |
| MCP stdio tools | CLI / MCP host | KEEP | Сохранить единый API-backed tool surface |
| HTTP MCP / hosted clone / WSS tunnel | не shipped | DEFER | Не добавлять в текущий план |
| NativeAgentRuntime | beacon client | KEEP | Единственный runtime; документация должна отражать фактическую архитектуру |
| Local run_command | Native harness | VERIFY / SECURITY | Проверять по локальной allowlist и текущему trust contract; не превращать в безусловный shell tool |

Главный UX-долг: в Agents смешаны user-level настройки и действия над выбранным runtime/project. В Workstations смешаны устройство, его настройки, диагностика, обновления и история команд. Их нужно разделить навигационно и внутри экрана, не размножая одинаковые статусы и кнопки.

### 5.4 Delivery

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Milestones | Roadmap | KEEP | Сохранить |
| Releases | Roadmap | KEEP | Сохранить |
| Release preparation / publish / verification | Roadmap + CLI/server handlers | KEEP | Показывать целостный lifecycle и реальные результаты проверок |
| Hotfix / forward-port | Roadmap + TaskDetail | KEEP | Сохранить как обычные задачи со связью на исходный release |
| Version Policy | Project Settings | GROUP | Оставить настройкой проекта, дать точку входа из Delivery |
| Task version impact | TaskDetail | KEEP | Сохранять на задаче, связывать с Release candidate |
| Git sync / AutoSync | Project Settings + TaskDetail | KEEP + CLARIFY | Настройки — в Project Settings; статус и действия — в task/repository context |
| Git autonomy policy | Project Settings | KEEP | Сохранить как policy, не дублировать в отдельном UI |
| Task branch / commits / PR | CLI / MCP / task pipeline | GROUP VISIBILITY | Отображать в задаче как delivery status |
| GitHub PR status/checks | git_pr / Review | KEEP | Сохранить pinned source/base and proof checks |
| GitLand | Task pipeline | KEEP | Сохранить server-authorized preview/execute/revert flow |
| Release history | Roadmap | PARTIAL — typed immutable Candidate evidence now includes per-task ReviewRun, local landing and external GitHub merge provenance plus Candidate/tree/manifest SHAs; task/review private content remains omitted. Production CI/deployed digest timeline remains a separate GAP |
| Delivery overview | `/delivery` | IMPLEMENTED — read-only project view | Aggregates Task → branch → exact ReviewRun → LandingAttempt / RemoteLandingProof → immutable Release Candidate evidence. Requires Task/Read; no merge/execute/retry controls or second executor. |
| Reports | Reports | KEEP | Сохранить генерацию и просмотр отчётов |
| Context cost report | Reports | KEEP | Оставить специализированным аналитическим отчётом |
| Product/usage analytics | частично Dashboard/Reports | GAP | Добавлять постепенно после согласования метрик и источников |

Delivery не дублирует Task Detail. В задаче остаётся полная история конкретного изменения, в Roadmap — планирование и управление релизами, в Delivery — агрегированная read-only связь task branch/review/GitLand/GitHub merge/Candidate. Delivery не выполняет actions и не заменяет ни один из этих рабочих экранов.

### 5.5 Administration и SaaS

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Project list / project switcher | `ListMyProjectsHandler` includes direct `ProjectMember` plus Owner/Admin membership in the project's owning Org | COMPLETE — PR #285 merged | Organization Owner/Admin can discover every managed project without artificial direct membership; ordinary Org Members still require direct project membership |
| Project creation | `/projects/new` supports new-Org creation or creation in any administered active Org | COMPLETE — PR #401 merged; RLS discovery follow-up `279a05cc` passed exact-head Linux/PostgreSQL, Windows and macOS CI | The wizard enumerates active Orgs where the authenticated human is Owner/Admin through the bounded `ListAdministrableOrgs` discovery (exact UserId → Owner/Admin OrgMember ids in an explicit unscoped RLS window), defaults to the current managed Org, and `CreateProjectHandler` re-validates the selected OrgId before creating the Project. New-Org onboarding stays a separate checkbox path; ordinary Org Members still cannot enumerate or create from Org membership alone. |
| Project delete/list | Project Settings / Project Trash + `ProjectLifecycleHandlers` | COMPLETE — PR #399 merged; rebased exact-head Linux/PostgreSQL, Windows and macOS CI green | Soft-delete retains Beacon data for a fixed 30 calendar days; only the owning Organization Owner or System Admin can delete, view Trash or restore. Project/Org Admin do not inherit lifecycle authority. Restore is accepted only before the immutable purge deadline. Release history is retained; active credentials are revoked and pending Project invites expire without being reactivated on restore. PostgreSQL RLS and EF filters hide the retained Project and child data; Worker purges server-side in FK-safe order after the deadline. User-owned devices and local files/worktrees are never deleted or cleaned up. External Repo/Path Context references defer final purge until explicitly reassigned or deleted; the Worker does not silently clear their RepoId or Path. |
- **Implementation in PR #399:** replaced physical deletion with `DeletedAtUtc`/`PurgeAtUtc`, Organization Owner/System Admin-only lifecycle authorization, bounded Trash/Restore endpoints and UI, EF/RLS visibility restrictions, shared mutation gates, credential revocation/invite expiry, active Pipeline/Chat/Workstation guards, and FK-safe server-side purge that preserves `DaemonDevice` and local workstation files. The rebased head `f9724eba1eafacbd095d4c94a4be5f55d6725f94` passed Linux/PostgreSQL, Windows and macOS in workflow run [#48136710542](https://github.com/vitalyKl/ProjectBeacon/actions/runs/48136710542); PR #399 was merged as `9f7a8ed6662168993dfa8ef20290be1366a0eca4`.
| Project general settings | Project Settings | KEEP | Оставить |
| Project Git / Version / Proposal policies | Project Settings | GROUP — merged PR #300 | Вкладки This project, Git & releases, Governance, Project folder и Members используют прежний `/project/settings` route; browser verification scroll/keyboard/locales остаётся открытой |
| Project members and invites | ProjectMembersPanel; `/v1/projects/{projectId}/members` and `/v1/projects/{projectId}/members/{userId}/role` | KEEP — role management merged PR #306 | Roster, invitations, removals and Member/Admin role changes are available to authorized managers. Owner transitions require Project/Org Owner or system admin; the last active Owner cannot be demoted. |
| Project member role changes | Members panel and `PUT /v1/projects/{projectId}/members/{userId}/role` | IMPLEMENTED — PR #306 merged | Application authorization, Owner transition guard, audit trail and Member/Admin UI affordances are covered by regression tests. |
| Multi-user task collaboration / shared workstations | Project invites, ProjectMembersPanel, ProjectRuntime and Task Pipeline | PARTLY IMPLEMENTED — independent invite consent and shared seat metering merged in PR #396; exact-head Linux/PostgreSQL, Windows and macOS CI passed | **Merged 8 Dec 2026:** Project-invite acceptance/registration creates only ProjectMember and leaves any separate Org invite pending. Org and Project memberships/invites share unique workspace-seat accounting and the organization transaction lock; direct ProjectMember addition and Project invite creation/acceptance use the same cap. Workstation ownership remains separate. Multiple user-owned devices may be attached to a project; authorized members use attached runtimes only through Pipeline Execute, pinned task/session scopes and existing workstation command/MCP allowlists. First-run executor selection is implemented by merged PR #321; explicit post-pin migration remains open. |
| Project labels | ProjectLabelsPanel | KEEP | Оставить на проектном уровне |
| Organization profile / discovery | `/organization`; `/v1/orgs`, `GET/PUT /v1/orgs/{orgId}` | IMPLEMENTED — PR #301 plus narrow no-project member profile path (PR #439) | Membership discovery is a narrow unscoped read bounded by authenticated UserId and exact OrgMember rows. The page chooses only one returned OrgId and uses an operation-local Org-only scope for profile/authorization; it does not broaden the circuit/API tenant or load project collections. |
| Organization members | `/organization`; Org member list/role/remove API | IMPLEMENTED — PR #301 plus narrow no-project self-service path (PR #439) | Owner/Admin manage roster and invitations. An Org Member without ProjectMember can read only their own organization profile and self-leave; roster, invitations and management remain Owner/Admin-only. Last-active-Owner and operator-account guards remain server-enforced. |
| Organization invitations | `/organization`; `POST/GET/DELETE /v1/orgs/{orgId}/invites` | IMPLEMENTED — PR #301 merged | Owner/Admin issue/revoke invitations in the customer UI; server-side Owner-grant and redemption checks remain authoritative. |
| Organization creation | `/projects/new` → `CreateOrgHandler` or existing-active-Org path → `CreateProjectHandler` | IMPLEMENTED — deployment constraint only | New-Org creation is available only when `InviteOnly` is disabled; InviteOnly deployments reserve provisioning for the platform operator. An Org Owner/Admin can create a project inside the active Org or any other Org they administer (the PR #401 selector). |
| Theme / language / timezone | shell/settings | GROUP | Preferences |
| Default chat model | Settings → AI & Chat tab | KEEP — separated from Account & Security | User-owned default model remains a dedicated AI preference; it is no longer mixed with password/TOTP or provider credentials. |
| Organization export | Organization → Data & Export (/organization) + `GET /v1/orgs/{orgId}/export.zip` | MOVED — /organization | ZIP export is exposed only in the Organization workspace for active Org Owner/Admin; removed the duplicate from `/settings`. The endpoint keeps server-side authorization. |
| Operator organizations | Control Plane | KEEP | Отдельный операторский workflow |
| Operator roles / TOTP / recovery | Control Plane | KEEP | Сохранить отдельные привилегированные действия |
| Audit / Operations / Email | Control Plane | KEEP | Сохранить отдельные операторские контексты |
| Billing plans / manual invoices | Control Plane | KEEP | Сохранить provider-neutral/manual модель до принятия коммерческих решений |
| Self-service registration | не поддерживается в deployed mode | DEFER | Не включать публичную регистрацию без полного security/abuse/email lifecycle |
| Payment provider / checkout / verified webhooks | not implemented | DEFER | Отдельный коммерческий workstream |
| Server-generated fiscal PDF / payment reconciliation | not implemented | DEFER | Не считать browser print page готовым биллингом |
| Data erasure / retention / individual export | incomplete | GAP / SEPARATE WORKSTREAM | Отдельная product/legal policy с retention and audit contract |

### 5.6 Cross-cutting capabilities

| Функция | Состояние | Решение |
|---|---|---|
| Command Palette | Есть, выполняет навигацию по известным маршрутам | KEEP, переименовать/объяснить как навигацию и команды |
| Search across project data | `/search`, Ctrl+K, desktop navigation and mobile More | IMPLEMENTED — PR #411 merged 9 Dec 2026; exact-head Linux/PostgreSQL, Windows and macOS CI green | Deterministic project-scoped substring search covers metadata, tasks, Context, Decisions, feature-gated Releases and Reports; verified human + Project Read; exact ProjectId/EF/RLS enforced. No RAG, embedding or filesystem search. |
| Snackbar/operation notifications | Есть общий UI notification service; customer и Control Plane страницы используют единый `IUiNotificationService` | KEEP как краткая обратная связь, не заменять toast-уведомлениями все события; unexpected exceptions должны идти через diagnostic ID, а не показывать технический detail |
| Needs Attention / Inbox badge | Частичные сигналы в разных местах | GROUP в общий notification/attention read model |
| Notification center | Не обнаружен | GAP |
| Recent activity | Есть ограниченная активность на Dashboard | GAP для полноценной фильтруемой истории событий проекта |
| Localization | Есть en/ru/de/ja/zh resource infrastructure | KEEP; проверить hard-coded English на Billing/customer surfaces и длинные переводы |
| Responsive navigation | Desktop drawer, mobile More and Ctrl+K Command Palette | KEEP — five product-area groups are shared across all three surfaces; four high-frequency mobile destinations remain pinned without duplication |
| Fixed page viewport / nested scroll | MainLayout, TaskDetail and responsive shell CSS | IMPLEMENTED — PR #273 merged | Fixed `100dvh` app shell, page-level scroll owner, Agent Requests and Agent Results; browser verification remains required before declaring the cross-cutting contract visually complete. |
| Scroll ownership | Не для каждого экрана явно определено, какой контейнер владеет вертикальным/горизонтальным scroll | VERIFY | Для каждой страницы зафиксировать scroll owner и проверить вложенные панели, мобильный visual viewport и клавиатуру |
| Shared loading/empty/error states | Shared components существуют | KEEP; проверить полноту применения и единообразие |
| Accessibility | Есть отдельные keyboard/focus improvements | GAP for systematic audit |
| Project context indicator | ProjectSwitcher в shell | KEEP; проверить видимость контекста и breadcrumbs при переходах |
| First-run onboarding | Есть CLI walkthrough и создание проекта | GAP for end-to-end readiness guidance |
| Data export | Organization ZIP export v1 | KEEP; видимые границы экспорта должны быть объяснены |

## 6. Явные дубли и границы, которые необходимо устранить

### 6.1 Chat и ChatDock

Фактическое дублирование подтверждено кодом. Оба host-компонента используют общий `ChatPane`, отдельно загружают model registry и preferred model, ведут session/parts state, отправляют prompt, выполняют abort, опрашивают состояние и отображают runtime/model status.

**Parity matrix (состояние на 04.12.2026):**

| Область | `/chat` | `ChatDock` |
|---|---|---|
| Общая презентация | `ChatPane`, сообщения, tool output, forms, composer, Plan/Act, reasoning effort, usage, streaming | Та же `ChatPane` и тот же composer |
| Sessions | Список, выбор, создание, rename, archive/delete | Выпадающий список, создание и выбор |
| Prompt lifecycle | Send, abort, retry последнего user prompt | Send, abort; без retry |
| Model/runtime | Registry, preferred model, статус прокси | Независимо загружает тот же registry/preferred model и runtime status |
| Live updates | Отдельный `PollAsync` + `ChatEventSignal` | Собственный `PollAsync` + `ChatEventSignal`; polling продолжается и при закрытой панели для waiting tasks/recovery |
| Контекст | Не добавляет автоматически текущий route/task в prompt | Добавляет route label и task title в prompt; передаёт `TaskId` в запрос |
| Pipeline attention | Не показывает список ожидающих pipeline tasks | Показывает задачи, ожидающие продолжения |
| Entry point | Полноценная страница и управление историей | Глобальный FAB и компактная панель |

**Вывод:** Dock не является чистым дублем: контекст текущей страницы/задачи и waiting-pipeline attention — самостоятельные полезные сценарии. Излишним является повторное владение полным chat lifecycle: независимые model registry/session loading, send/abort/polling и большая часть model/composer controls.

Целевая модель:

- `/chat` — единственное полное рабочее место для сессий, истории, rename/archive, retry и диагностики;
- Dock остаётся быстрым contextual entry point: открыть/продолжить выбранную сессию, короткий prompt, текущий route/task context, краткий статус и waiting-task links;
- session identity, model selection, streaming state, forms и abort должны иметь один общий источник состояния и один контракт операций;
- продолжение полной сессии из Dock открывает `/chat` с той же session identity;
- нельзя удалять page/task context или waiting-task list до появления эквивалентного места в новой компоновке;
- Dock не должен запускать второй независимый poller/модельный загрузчик для той же сессии.

Рефакторинг выполнять отдельно от task pipeline и authorization: сначала parity tests и единый controller/state, затем сокращение dock UI, затем mobile/keyboard/browser verification. Не менять semantics prompt, tool calls, forms, Plan/Act, reasoning effort, abort и task context в одном неделимом изменении.

### 6.2 Project Settings

Текущая страница обслуживает разные задачи: общие сведения/labels, Git/version/release policy и sync, proposal policy, runtime folder, Members. Навигационная декомпозиция уже реализована в merged PR #300: пять tabs (This project, Git & releases, Governance, Project folder, Members) на том же `/project/settings` route. PR #275 закрыт как superseded; его более старая ветка не должна возвращать устаревшие permission affordances.

Параллельные UI-слои вынесены в отдельные PR, не меняющие backend permissions:

- Merged PR #281 aligns Save/Delete Project and member-management affordances with their Application authorization; the device-owner-aware Project folder flow remains available to permitted Members.
- Merged PR #282 gates Decision/Constraint governance actions behind `Project + Administer`, while preserving Member proposal creation, ordinary Context editing/history and read access. Exact-head CI passed; browser checks remain in Phase 7.

Следующий этап после CI и browser verification:

1. Проверить, какие внутренние блоки `ProjectManage.razor` всё ещё слишком велики и требуют extraction в самостоятельные components.
2. Сохранить существующие handlers, authorization checks и child components.
3. Не добавлять дополнительные routes только ради разбиения Razor-файла.
4. Не менять права и persistence в том же PR, где делается UI decomposition.

### 6.3 Agents и Workstations

Существующая навигация уже разделяет эти области на самостоятельные маршруты. Внутри `Agents` есть вложенные tabs по scope (user-level / contextual), а в `Workstations` — tabs по workstation settings, Probe, Daemon Updates и Commands. Поэтому добавление ещё одного уровня навигации сейчас не требуется.

Функции рядом, но их нельзя механически объединять:

- **Agents / Runtime Diagnostics** читает model runtime (LlamaSwap status), показывает загруженную модель и host load, позволяет refresh/reload/unload только для online ProjectRuntime, подключённой к активному проекту. При нескольких online workstation пользователь должен выбрать одну; автоматический выбор допустим только при единственной online runtime. Это состояние model execution, отдельно от task workstation pinning в Pipeline.
- **Workstations / Probe** показывает last probe/capabilities конкретной машины, доступность runtime/toolchain и поддерживает install prerequisites. Это состояние workstation/daemon.
- **Agents / Apply on Device** применяет пользовательскую agent-конфигурацию к выбранному project runtime device.
- **Project Settings / Project folder** привязывает конкретный проектный каталог к устройству. Это другой объект и другой scope.
- **Project MCP Servers** — project-level tool configuration. Сейчас он вложен в contextual часть Agents; в перспективе его можно связать с project connections/security, но не смешивать с user provider credentials.

Целевая граница — configuration vs machine lifecycle. Сначала сохранить текущие route/tabs и права; затем, если потребуется, выделять крупные внутренние панели в отдельные компоненты. Общие статусы должны поступать из общего read model или одного сервисного слоя, а не вычисляться независимо в двух компонентах. Не объединять model runtime diagnostics с workstation probe без явного общего контракта и тестов.

### 6.4 Access model и route visibility

Не считать `[Authorize]` полной матрицей прав. Это только требование аутентификации для customer pages; реальные разрешения проверяются в handlers/services на actor + tenant/project scope. Неизвестные сочетания ResourceType/AuthAction fail closed, а organization lifecycle проверяется даже для системного администратора и API token.

| Actor / scope | Подтверждённое поведение | UX / IA consequence |
|---|---|---|
| Customer unauthenticated | Основные customer pages помечены `[Authorize]`; публичная регистрация в deployed invite-only режиме отключена | Не показывать customer actions до авторизации; onboarding начинается с приглашения/операторского provisioning |
| Organization Owner/Admin | Управляет организацией; автоматически получает project-admin права в проектах организации | Organization scope должен быть явным; project membership не является единственным источником прав |
| Organization Member | Может читать свою организацию, но сам по себе не становится участником всех её проектов | Нельзя показывать проекты только по факту членства в организации |
| Organization Owner/Admin | Получает project-admin scope для каждого проекта своей Org даже без прямой записи ProjectMember; `CurrentProjectLookup` учитывает inherited role | Project discovery/switcher должен показывать эти проекты; не требовать искусственного добавления ProjectMember только ради навигации |
| Project Owner/Admin | Администрирует проект и project-level resources; Git/version/proposal policies и release actions требуют project Administer | Admin controls должны оставаться локальными к проекту |
| Project Member | Ограниченный allowlist операций: read project; create/update task; часть task-step/pipeline actions; Context read/create/update/execute; Constraint read/create/update; Decision read/create; Milestone/Label read; Report read/create; read/execute runtime/model/agent/MCP resources; Work/Eval actions согласно отдельным handlers | Нельзя сводить всех участников к одинаковому CRUD; редактирование/удаление и admin настройки проверяются отдельными правами |
| API token | Привязан к одному проекту; capabilities ограничивают TaskRead/TaskWrite/SessionDrive/ContextRead/Admin | Токен не должен получать доступ к соседнему проекту/организации или UI оператора |
| Workstation device actor | Только device read/update и выполнение WorkstationCommand; Worker actor запрещён в customer AuthorizationService | Машинные команды и пользовательские страницы — отдельная trust boundary |
| Platform operator | Отдельный Control Plane host/layout и `control_plane` auth context; `DatabaseAdminGate` перечитывает persisted role/DisabledAt/TOTP/permissions из БД на каждую проверку | Не добавлять операторские маршруты в customer shell и не считать customer IsAdmin эквивалентом каждого operator role |
| Operator Support / Billing / Auditor | Наборы прав раздельны: Support — org/users/entitlement/operations/container logs/audit; Billing — org/entitlement/billing; Auditor — read-only + audit export; SystemAdministrator — full current set | Control Plane навигация может группироваться по функциональным областям, но actions должны проверять конкретный permission |
| Privileged operator action | Для изменений operator roles, entitlements, invoice state, email settings и других указанных операций требуется TOTP elevation; operator-role management доступен SystemAdministrator | Elevation не заменяет базовую permission; кнопка и backend должны учитывать оба условия |

**Historical P1 finding (pre-PR #289) — project Owner invitation role mismatch, closed by PR #289:**

- `AddProjectMemberHandler` calls `CanAddMemberAsync`; the policy and tests explicitly allow Project Owner/System Admin to grant Owner but reject a Project Admin granting Owner.
- `CreateProjectInviteHandler` currently checks only `ResourceType.Project + Administer`, then stores the caller-supplied `request.Role`.
- `AcceptInviteHandler` materializes `ProjectMember` from the saved invite role without re-running the Owner-grant rule.
- The customer `ProjectMembersPanel` exposes Owner in the role selector to any actor who reaches the invite action.

At the pre-PR #289 snapshot this was an authorization-contract mismatch: a Project Admin could issue an Owner invite through the generic Project/Administer check, and acceptance did not revalidate the inviter's Owner-grant authority. This was not evidence of cross-tenant data access. **PR #289 closed the finding** by enforcing Owner grants at invite creation and redemption, rechecking pending invites after inviter demotion, hiding Owner selection from Admins, and adding direct-add/invite-create/invite-accept regression tests. Do not treat this as an open P1 or repeat the remediation.

**Historical P1 access-contract mismatch — project member roster visibility (closed by PR #289):**

- `AuthorizationService.IsProjectManagerOnly` treats every `ProjectMember` action, including `Read`, as Owner/Admin-only, but `GetProjectMembersHandler` accepts only a project id, has no `ActorContext` parameter and performs no authorization check; it returns member Login, Email and Role.
- API `GET /v1/projects/{projectId}/members` is only `RequireHuman` and calls this handler without an actor. Tenant middleware + EF/RLS correctly confine the result to the caller's own project; this is **not** a cross-tenant access path.
- The current-behavior authorization matrix explicitly documents Project membership Read as `A (RLS)`, while the authorization target matrix says only PA/OA may list. The code therefore follows one documented current behavior but conflicts with the target contract and the central `AuthorizationService` policy.
- The customer `ProjectMembersPanel` calls the same handler directly from the Blazor circuit and renders for regular Project Members. It also renders invite/revoke controls although those handlers reject non-admins.

This is not yet a confirmed security vulnerability: the repository's current-behavior matrix says roster read is allowed to any in-scope actor. It is a high-priority policy/privacy decision because the response includes member email addresses and the target policy is stricter. Decide explicitly whether every project member may view the roster. Then align the target matrix, central authorization policy, Application handler, HTTP route, Blazor panel and tests. In either case, hide invite/revoke actions from actors without Project Administer. Include direct-handler, HTTP route and Blazor component tests.

**Historical P1 authorization-contract mismatch — Owner invitation grants (closed by PR #289):**

- The target authorization matrix says only an Owner may grant/transfer Owner; Admin may invite/add only Member/Admin.
- `AddProjectMemberHandler` calls `CanAddMemberAsync`; tests confirm a Project Admin cannot directly grant Project Owner.
- `CreateProjectInviteHandler` checks only generic `Project + Administer`, then stores caller-supplied `request.Role`. `AcceptInviteHandler` later materializes the saved role without rechecking the inviter's Owner-grant authority.
- The corresponding organization flow has the same mismatch against the target matrix: `CreateOrgInviteHandler` checks generic `Org + Administer` (which includes Org Admin), stores the requested role, and acceptance adds that role. The target matrix says only Org Owner controls ownership.
**Closed by PR #289 — Project/Organization Owner grants and roster access:**

- Project and Org Admins may invite ordinary roles, but cannot grant Owner. Project Owner, Org Owner (including inherited project ownership), or system administrator may grant the relevant Owner role.
- Pending Owner invites are revalidated on logged-in acceptance and new-account registration. The inviter must still exist, be enabled, and retain the authority to grant Owner.
- The effective role calculation now considers both direct project membership and organization membership; a lower direct ProjectMember role no longer masks an Org Owner.
- Project roster reads are manager-only. The API handler and Blazor panel receive the authenticated actor; regular Project Members cannot read other members' Login/Email or see invite/revoke/remove controls.
- Application and bUnit regression coverage includes Project/Org Admin-vs-Owner grants, demotion before redemption, registration redemption, inherited role precedence and roster visibility.

**Closed by merged PR #294 — Label taxonomy write authorization:**

- Baseline Application handlers accepted no ActorContext for CreateLabel, UpdateLabel, DeleteLabel and AddLabelPath. A regular Project Member could mutate taxonomy within their own project scope; this was not cross-tenant access.
- PR #294 adds actor-aware Application checks to all four mutation handlers, passes the actor through the API AddPath endpoint, and hides create/edit/delete controls unless Project Settings has confirmed Project Administer.
- Regression tests cover Member denial, Owner success, AddPath checks, UI read/write visibility and the existing release-scope deletion conflict. Exact-head CI passed on Linux/Windows/macOS and the PR was merged.

**Historical P1 authorization defect — bespoke project access helpers treated any OrgMember as a project member (closed by PR #297):**

- `GetTaskVersionImpactHandler.CanAccessProjectAsync` was shared by Version Impact read and write handlers. After checking direct ProjectMember membership, it allowed any OrgMember regardless of role.
- `GetProjectVersionPolicyHandler` and `ReleaseAuthorization.CanReadProjectAsync` repeated the same pattern. An ordinary Organization Member without a ProjectMember record could therefore read Version Policy and Release list/detail data for projects in that organization, as well as read and modify task Version Impact.
- This contradicted the target rule: Organization Owner/Admin inherits project access; Organization Member does not automatically gain access to every project in the organization.
- PR #297 removes these bespoke checks and uses the shared `AuthorizationService`: Version Impact read/write use `Task/Read` and `Task/Update`; Version Policy read uses `Project/Read` for humans and `Task/Read` for project-bound API tokens; Release list/detail read uses `Task/Read`. Project Members and scoped TaskRead tokens retain intended read access; Org Owner/Admin inherit access; Org Members without project membership are denied.
- Regression tests cover Org Member denial on all three resource families and inherited Org Owner/Admin access without direct ProjectMember membership. PR #297 passed exact-head Linux/Windows/macOS CI and is merged into `main`.

**Closed by PR #281 and PR #289 — Project Settings and member management:**

- Save Project/Delete Project controls use the Project Administer permission already required by the Application handlers.
- ProjectMembersPanel uses the current `CanManage` and `CanGrantOwner` permissions. Roster and invitation actions are hidden from ordinary Members; remove actions are available only under the matching management permission, cannot remove the signed-in user, and retain server-side last-Owner protection.
- Project folder binding remains a separate device-owner-aware flow. Members may attach their own workstation where the handler permits it; do not blanket-hide every control in Project Settings.

**Closed by PR #282 — Decisions and Context governance affordances:**

- Accept/Deprecate/Supersede, Activate/Reject and Decision/Constraint history restore controls are now gated by Project Administer.
- Member Decision/Constraint proposal creation and ordinary Context editing remain available. Compile/export and valid ContextSection history actions are not hidden by the governance gate.
- The backend authorization checks remain unchanged; this aligns the UI with the existing policy.

**Closed by merged PR #284 — Task route contract / affordance regression:**

- `ListProjectTasksHandler` is authorization-aware and requires a human actor with `Task/Read`. In the audited `main` snapshot, `Backlog.razor` and `Roadmap.razor` omitted `ActorContext`; their calls therefore failed closed, while Board, ContextCostReport and the API route passed it. The PR supplies the already-authenticated actor to both call sites and adds Backlog/Roadmap member render coverage.
- `Task/Delete` is project-manager-only in `AuthorizationService` and `DeleteTaskHandler`, but Backlog and Task Detail displayed Delete to all project viewers. The PR gates both controls against the same `Task/Delete` policy and keeps a second guard in the Backlog/Task Detail event handlers. Project Member Edit and normal task workflow actions remain available.
- This was a UI/call-site correction only: no backend permission policy was relaxed or changed. PR #284 is merged to main after exact-head CI passed.

**Closed by merged PR #302 — Task checklist permission affordances:**

- Project Members retain Add/Read access to checklist items but no longer see interactive Toggle/Delete controls.
- Project/Organization Owner/Admin retains Toggle/Delete controls; event handlers fail closed if cached permission is absent, and Application authorization remains authoritative.
- bUnit coverage verifies Member vs Owner affordances. Author-owned edit/delete remains a separate data-model decision because TaskStep has no creator identity.

**Closed by merged PR #303 — Context and Milestone lifecycle/proposal authorization:**

- Direct ContextSection deletion now requires Project/Administer.
- Proposal submission remains available to Members, but Accept/Reject for Milestone Create/Update/Delete and ContextSection Delete requires Project/Administer.
- Ordinary ContextSection update proposals remain member-reviewable; Milestone content-history restore remains Member-allowed as established by PR #283.
- Regression tests cover Member denial, Owner success and preservation of protected content on denied actions.
- Project deletion remains a separate contract gap: current handler permits Project/Org Owner/Admin physical deletion when no Release history exists, while the target matrix describes an Org Owner/System Admin retention boundary. No behavior change was made without a retention decision.

**Проверенные route/UI implications:**

- Customer `/billing` link показывается только после `BillingInvoiceCustomerService.CanViewAsync`; сам сервис допускает только активного Organization Owner/Admin и предоставляет read-only invoices.
- Project Settings: Git Sync и repository actions имеют отдельный admin check; project Git/version/proposal policy редактируются с `ResourceType.Project + Administer`.
- Roadmap release/milestone management проверяет project `Administer`; read view и write controls различаются.
- Inbox разрешает чтение текущей review queue, а governance mutations имеют отдельную project Administer проверку.
- ProjectMembersPanel остаётся project-level. Его нельзя считать заменой org member management.
- Control Plane route list и layout принадлежат отдельному shell; наличие `[Authorize]` на operator page не отменяет обязательный `AdminGate` и host/elevation checks.

**Незакрытые проверки:** продолжить route-by-route inventory customer pages, API endpoints и Application handlers; отдельно проверить прямые вызовы handlers вне UI/API. PR #281–#306 implementation work описана в соответствующих merged entries; текущий единственный открытый UI PR — #273 (Agent Requests/Results и fixed viewport), exact-head CI выполняется. Для Task Steps Members сохраняют Add/Read, Toggle/Delete — Owner/Admin-only; author-owned editing требует отдельной authorship-модели. Для Context/Milestone Members создают proposals, но не утверждают lifecycle mutations. Для Review human verdict доступен Owner/Admin, machine verdict — только task/session-pinned Review token; persisted human reviewer assignment пока отсутствует. Browser verification Organization, Project Settings, Members, Labels, Decisions, Context, Roadmap, Task Detail и runtime binding на desktop/mobile ещё не подтверждена; проверить клавиатуру, focus, scroll ownership, overflow, dialogs, self-leave и export download.

### 6.5 Project Knowledge и legacy review

Нельзя просто удалить legacy review items из Inbox. Текущий Proposal Inbox показывает и revision-bound proposals, и отдельный legacy review блок. Решение — унифицировать пользовательский обзор и действия, оставив отдельные adapters/handlers для существующих доменных типов до завершения миграции.

### 6.6 Task communication surfaces

Discussion, Review Notes, Workspace notes/reports и Proposal rationale — разные по назначению каналы. Agent-authored Planner/Actor/Review reports и persisted review verdict notes теперь агрегируются в Agent Results & Findings; интерактивные вопросы и формы показываются отдельно в Agent Requests, а исходная лента activity остаётся диагностикой сессий. Human Discussion, Review Notes и proposal rationale не смешиваются с agent reports. Общий task activity timeline остаётся отдельной задачей после проверки retention, author identity и access rules; данные и модели не объединять на первом этапе.

### 6.7 Roadmap, Dashboard, Reports и Operations

**Roadmap milestone permissions:** create, update, close, reopen and delete handlers authorize milestone operations through `ResourceType.Milestone + AuthAction`; the current project policy classifies these mutations as Project Administer. Before the UI fix, Roadmap showed New Milestone, Edit, Close, Reopen and Delete to ordinary Members. Merged PR #295 gates these actions behind the existing Project Administer result. Milestone list, detail, task progress and content history stay readable to Members; history restore remains member-allowed under the current `RestoreContentVersionHandler`. Release-management controls remain separately feature-gated and permission-checked.

- Dashboard — текущее operational state и actionable attention.
- Reports — сохранённые/сгенерированные аналитические материалы.
- Control Plane Operations — состояние SaaS infrastructure и сервисов.
- Workstation Diagnostics — состояние пользовательской машины.

Не объединять эти источники в один перегруженный мониторинг.

## 7. Недостающие возможности и backlog

### P1 — пользовательские пробелы

1. **Organization Management для клиента — IMPLEMENTED, merged PR #301.** `/organization` использует actor-scoped profile/member/invite/export contracts, поддерживает Owner/Admin management, Member read при наличии разрешённого контекста и self-leave с серверской защитой последнего активного Owner. Customer Org provisioning в текущем invite-only Alpha остаётся operator-managed. Desktop/mobile browser verification ещё не выполнена.
2. **Project invitation и совместная работа — independent consent и shared seat accounting реализованы; PR #396 merged 8 декабря 2026, exact-head CI green.** Прямой Project invite создаёт только `ProjectMember`; он не создаёт `OrgMember` и не принимает/истекает отдельный Org invite, в том числе если тот выдаёт Org Admin/Owner. То же правило применяется к регистрации через Project invite. Project/Org memberships и pending invites используют общий подсчёт уникальных workspace seats; Project invite reservation и прямое добавление ProjectMember используют тот же `members` cap. Capacity-consuming операции сериализуются общей organization transaction lock. Проверки PR #396 на Linux/PostgreSQL, Windows и macOS прошли на точном head. Несколько пользователей могут работать с Board/Backlog/Task Detail, комментариями и workflow в пределах ProjectMember role. ProjectRuntime допускает несколько устройств одного проекта; устройство остаётся user-owned, а binding является явным согласием владельца сделать его доступным как project runtime. Любой авторизованный Project Member может запускать задачи на подключённой станции в рамках Pipeline Execute, server-pinned task/session scopes и существующих workstation command/MCP allowlists; это не выдаёт unrestricted shell или доступ к личным файлам, credentials и настройкам устройства. Первый выбор workstation при нескольких eligible devices реализован в merged PR #321; explicit post-pin migration остаётся открытой. PR #330 закрывает detach/revocation при потере последнего effective project access, сохраняя локальные файлы и worktrees.
3. **Org Member без ProjectMember — узкий Organization profile доступ реализован без расширения общего tenant scope (PR #439).** `ListOrgsHandler` открывает короткий unscoped read, который получает только distinct OrgIds из `OrgMembers` текущего authenticated UserId, и возвращает только активные организации по этим ID. `/organization` сохраняет независимость ProjectMember/OrgMember: для выбранной собственной Org использует operation-local Org-only scope, но не загружает project list/metadata, tasks, runtime, workstation credentials или billing. Обычный Org Member может прочитать профиль и самостоятельно выйти; roster, invitations и управление остаются Owner/Admin-only. Принятие Project invite по-прежнему создаёт только `ProjectMember`; автоматически создавать `OrgMember` или потреблять отдельное Org invitation нельзя (merged PR #396).
4. **Удаление проекта — COMPLETE, PR #399 merged; exact-head CI прошёл на Linux/PostgreSQL, Windows и macOS.** Проект переводится в Trash на 30 календарных дней, затем Worker выполняет серверный purge. Delete/restore/Trash разрешены только Organization Owner или System Admin; Project Owner/Admin и Org Admin не получают lifecycle override. Release history сохраняется для восстановления. При удалении отзываются project API tokens и истекают pending Project invites; восстановление не реактивирует ни токены, ни приглашения. Удаление отклоняется при Pending/Running workstation commands, Ready/Active/WaitingForUser Pipeline sessions или Streaming Chat sessions. EF query filters и PostgreSQL RLS скрывают soft-deleted Project и дочерние данные; UI/API предоставляют Trash/Restore. Ни один этап не удаляет локальные папки/worktrees и не посылает cleanup-команды; purge удаляет только Beacon-side ProjectRuntime binding, сохраняя user-owned DaemonDevice.
5. **Personal workspace и B2C self-service — P1 продуктовый gap; базовый shared seat accounting реализован в merged PR #396 (CI green).** Solo-разработчик должен иметь возможность пользоваться Beacon и оплачивать подписку своей картой без создания компании и без обращения к оператору. Предлагаемая модель: Personal и Team workspace поверх общего tenant-контейнера (в текущей БД — `Org`); subscription/entitlements принадлежат workspace, payer/payment method принадлежат пользователю, который оплачивает. Пользователь может состоять в нескольких Team workspaces и сохранять собственный Personal workspace. PR #396 применяет общий seat cap к distinct active OrgMember/ProjectMember identities и объединяет pending Org/Project invites по нормализованному email, без двойного резервирования одного человека. Оставшийся gap — сам Personal workspace lifecycle, self-service onboarding, payer/payment-method ownership и provider-backed subscription. `InviteOnly` должен управлять регистрацией/допуском аккаунтов, а не быть скрытым B2B-требованием к наличию компании. Alpha/operator onboarding остаётся текущим режимом до отдельной реализации.
6. **Project-wide search — COMPLETE, PR #411 merged 9 December 2026.** Deterministic case-insensitive substring search covers project metadata, tasks (title/description/review notes), Context sections, Decisions, Reports and Releases only when the project's `ReleaseManagementEnabled` feature is on, matching the Roadmap/API gate. The handler requires a verified human and `Project Read`, scopes every query to the exact ProjectId, and leaves EF query filters/PostgreSQL RLS active. Query length is 2–120 characters, result limits are clamped to 1–50, snippets are bounded, and title matches rank first. The Search page is exposed through Ctrl+K, desktop navigation and the mobile More menu. It does not use RAG, embeddings, filesystem scanning or cross-tenant search. Final exact head `1327540b5d25612a88dff0c60bae0411047e7ef3` passed Linux/PostgreSQL, Windows and macOS in workflow run [#48276026072](https://github.com/vitalyKl/ProjectBeacon/actions/runs/48276026072); merged as `f5bf0abbde4f578585d4fd52182b8232b1797a6d`.
7. **Unified Notifications / Attention.** Единая лента actionable событий: ожидание пользователя в Pipeline, proposal review, ошибки/сбои, изменения статуса delivery, offline workstation. Inbox остаётся местом выполнения review, а notification ведёт к нему.
8. **Readiness checklist.** Пошаговая готовность: workstation online, выбран проектный каталог, доступны provider/model, Agent Profile и role bindings, MCP permissions, первый test prompt. Не создавать обязательный wizard, блокирующий доступ к приложению.
9. **Delivery overview — IMPLEMENTED.** `/delivery` агрегирует task → deterministic branch → exact ReviewRun proof → local LandingAttempt / exact external RemoteLandingProof → immutable Release Candidate v2 task evidence. Он read-only, ограничен `Task/Read`, показывает Historical Candidate snapshot отдельно от current task evidence и не выполняет merge/execute/retry.
10. **Ясность task communication.** Различить комментарии, review notes, workspace artifacts и proposals.

**Закрытые P1, не возвращать в открытый backlog:**

- **Project hierarchy UX — PR #285 и #286:** project switcher показывает проекты, доступные через inherited Org Owner/Admin scope; wizard позволяет создать проект в текущей организации. Создание новой Org остаётся отдельным сценарием.
- **Project/Org Owner invite policy и roster access — PR #289:** Owner grants проверяются при выдаче и redemption; roster и member Login/Email доступны только Project/Org Owner/Admin.
- **Label taxonomy authorization — PR #294:** Application checks защищают Create/Update/Delete/AddPath; Members сохраняют read/match, write-контролы скрыты.
- **Project member role management — merged PR #306:** отдельный `PUT /v1/projects/{projectId}/members/{userId}/role` и role selector в Members panel; Member/Admin transitions требуют Project/Administer, переходы to/from Owner — Project/Org Owner или system admin. Последнего активного Owner нельзя понизить.
- **Task Agent Requests, Agent Results и fixed viewport — merged PR #273:** Agent Requests/Results, actor-aware workspace reads и фиксированный viewport реализованы; остаётся browser verification.

### P2 — расширение после консолидации

- Фильтруемая история активности проекта.
- Отчёты успешности Pipeline, причин failures и повторных запусков.
- Модельная аналитика: tokens, context utilization, стоимость, generation time.
- Аналитика delivery и выполнения Milestones.
- Расширенная project readiness и диагностика MCP/Provider connectivity.
- Улучшение customer billing experience после определения коммерческой модели.

### Отдельные backend/commercial workstreams

Не включать в UI IA refactor, но держать в продуктовом backlog:
- payment provider adapters, checkout/portal, verified webhooks, fund verification, refunds and reconciliation;
- server-generated invoice artifact/email delivery and jurisdiction-specific invoice requirements;
- additional product feature gates and usage counters;
- individual data-subject export, deletion/erasure, retention/purge and correction reporting;
- Kubernetes-native logs and live production operational verification;
- individual attachment delete/restore policy, antivirus/quarantine, expiry/retention and deduplication.

## 8. План реализации по этапам

Этапы независимы настолько, насколько это возможно. Каждый этап должен поставляться малыми PR, с тестами и явной фиксацией изменённых пользовательских сценариев.

### 6.9 Project creation and inherited project discovery

Current implementation has two different authorization/discovery paths:

- `CurrentProjectLookup.ForUserAsync` correctly resolves a requested project either through direct `ProjectMember` or inherited `OrgMember` Owner/Admin membership for that project's Org. It also permits organization-only scope before a managed project is selected.
- Merged PR #285 aligned `ListMyProjectsHandler` with `CurrentProjectLookup` and `ListProjectsHandler`: it includes direct ProjectMember projects plus projects in organizations where the actor is Owner/Admin, while excluding projects in unrelated organizations and keeping ordinary Org Members limited to direct membership.
- Merged PR #401 adds a bounded active-organization selector to `/projects/new`. It lists only organizations where the authenticated human is Owner/Admin (or verified System Admin), defaults to the current managed organization where possible, and lets the server revalidate the selected OrgId before creating the Project. The discovery query first reads the caller's exact administrative OrgMember ids in an explicit unscoped RLS window, then queries only those active organizations; the follow-up fix `279a05c` passed exact-head Linux/PostgreSQL, Windows and macOS CI. Ordinary Org Members still cannot enumerate projects from organization membership alone.
- `CreateOrgHandler` creates the new Org and initial Owner membership for the authenticated caller. Invite-only registration is a separate account-signup control and should not be described as disabling this authenticated Org-creation flow.

This is a user-facing hierarchy gap, not a reason to weaken membership checks. The target UX should distinguish **Create a new organization** from **Create a project in an existing organization**, list inherited managed projects only after exact Org Owner/Admin checks, and keep ordinary Org Members limited to projects where they have explicit membership. Tests must cover multiple organizations, mixed direct/inherited roles, inactive lifecycle and project switching.

PR #285 merged the read-model correction: `ListMyProjectsHandler` mirrors the existing `ListProjectsHandler` predicate (direct project membership OR exact Org Owner/Admin membership for that project's Org). PR #401 later closes the separate creation gap by allowing a manager to select any active organization they administer. Regression tests cover Org Owner/Admin discovery, exclusion of unrelated organizations, RLS behavior and an ordinary Org Member without Project membership. The RLS correction at `279a05c` passed exact-head Linux/PostgreSQL, Windows and macOS CI.

### 6.8 Account Settings

`/settings` is smaller than Project Settings and now groups account-owned settings into three separate tabs: Preferences, Account & Security and AI & Chat:

- Account/security: password change and authenticator setup/disable.
- User preferences: theme and timezone.
- AI preference: default chat model.

Keep password/TOTP in Account & Security; keep theme/timezone in Preferences; keep the default chat model in AI & Chat; keep provider credentials separate at `/settings/connections`; expose organization export only from Organization → Data & Export. Do not duplicate the separate Agents/Workstations routes.

### Phase -1 — .NET 10 LTS migration (platform prerequisite)

**Status: .NET migration implementation COMPLETE in merged PR #400 (`5dd1afd`); exact-head Linux/PostgreSQL, Windows and macOS CI is green, including all seven test modules and EF `has-pending-model-changes`.** All 16 production/test projects now target `net10.0`; SDK, framework/EF packages, Npgsql, dotnet-ef, MSBuild/Roslyn, Testcontainers and Docker runtime are aligned. ASP.NET Core 10 forwarded-header handling uses `KnownIPNetworks` with transition compatibility for the previous setting. Remaining acceptance is operational: staging smoke for Web, Control Plane, Worker and supporting services, PostgreSQL fresh/upgrade/rollback rehearsal, immutable image digest and production rollback drill. These have not been claimed complete. Current security-servicing baseline is .NET SDK `10.0.405` with .NET packages/runtime `10.0.16` (8 December 2026). The migration retargets all 16 production/test projects to `net10.0`, pins SDK `10.0.405`, aligns ASP.NET Core/EF Core/SQLite/Microsoft.Extensions packages to `10.0.16`, Npgsql EF provider to `10.0.4` and `dotnet-ef` to `10.0.16`. MSBuild 18.7.1, Roslyn 5.12.0 and Testcontainers PostgreSQL 4.17.0 are aligned; runtime MSBuild assets are excluded from application outputs. It also aligns CLI output paths, uses `sdk:10.0-noble`/`aspnet:10.0-noble`, updates ASP.NET Core 10 forwarded-header handling to `KnownIPNetworks` with a compatibility reader for `KnownNetworks`, and includes CodeIndex fixture/build updates. PR #404 is the smaller duplicate and will be closed after #400's corrected head passes. .NET 9 support ended on 10 November 2026; target **.NET 10 LTS**, not .NET 11 STS.

Scope and sequence:

- Update all 16 `.csproj` target frameworks to `net10.0` together; do not leave mixed `net9.0` runtime dependencies across API, Web, Worker, CLI, OpsAgent, DockerLogProxy and tests.
- Align ASP.NET Core, EF Core, SQLite, hosting and Npgsql EF Core packages to mutually compatible 10.x releases. Upgrade `dotnet-ef` and keep the EF design-time startup project/tooling in sync. Confirm provider compatibility before generating any migration.
- Align `global.json`, CI and release SDK setup with one supported .NET 10 SDK servicing version. Preserve the existing Microsoft.Testing.Platform/TRX behavior and verify all CLI output paths and test commands after the TFM change.
- Change the Docker runtime image to the matching .NET 10 ASP.NET image; verify all build and runtime stages, health checks, native dependencies and published artifacts.
- Search active code, workflows, scripts, Compose/Kubernetes manifests, Dockerfiles and operational docs for stale `net9.0`, `9.0` runtime and package pins. Do not rewrite historical migration/ADR/archive references.
- Run restore/build and all seven test modules on Linux/PostgreSQL, Windows and macOS. Run PostgreSQL RLS, fresh-database migration, upgrade-from-current-schema and rollback checks on a disposable production-like database. Verify EF model snapshot has no accidental model drift; a TFM-only migration must not introduce schema changes.
- Build the release image and CLI/daemon artifacts, deploy to staging, smoke-test customer Web/API, Worker and Control Plane, and rehearse rollback before production rollout.

**Exit criteria:** no active project or deployment path targets .NET 9; all 16 projects and container runtime target .NET 10; exact-head CI is green across supported OS lanes; PostgreSQL fresh/upgrade/rollback and EF no-pending-model-change checks pass; staging smoke/rollback evidence is recorded. Do not combine this platform migration with unrelated schema or product redesign work.

### Phase 0 — Baseline and contract cleanup

- [x] Сверить main и зафиксировать этот audit plan.
- [x] Завершить route-by-route сверку customer/control pages и permissions; базовая role/scope модель и representative UI/backend checks уже описаны в §6.4, но полный маршрутный inventory ещё не закрыт.
**Progress 15 Dec 2026 (browser acceptance):** закрыто direct-route приёмкой в браузере (`tests/playwright/acceptance/role-route-matrix.js`, `control-plane-matrix.js`): 20 customer routes для Org Owner/Admin/Member плюс owner suspended-организации; 8 Control Plane routes для operator-роли `SystemAdministrator`; host-boundary negatives подтверждены (customer host 404 на `/admin/*`, control host 404 на customer routes, unauthenticated `/admin/audit` → `/control/login`). По ходу приёмки найден и исправлен дефект Dashboard (отсутствующий `ActorContext` в `ListTasksByStatusCommand`), добавлен регрессионный тест. Остаток вне item: `/billing/invoices/{InvoiceId}` требует billing-фикстуру (подписка + invoice), `/agents` — compatibility redirect на `/settings/agents`.
**Progress 13 Dec 2026:** First-pass customer/Control Plane Razor route inventory is now recorded in `docs/customer-control-page-route-matrix-2026-12-13.md`: 39 page files, 40 route templates, 9 anonymous entry points, 22 authenticated customer pages and 9 Control Plane routes. The matrix records host/layout boundaries, page-level authentication, operator permission gates, customer resource-scope ownership and the role permission sets. It explicitly does not treat `[Authorize]` as resource authorization. The checklist remains open until direct Application handler entry points outside the current UI/API call graph and browser role/route acceptance are completed.
**Progress 15 Dec 2026:** The direct Application handler entry-point review outside the UI/API call graph is complete. Worker `LandingAutomationService` dispatches only through `ExecuteLandingHandler`/`RevertLandingHandler` into `EnqueueCommandHandler`, which authorizes via canonical `AuthorizationService.CanAsync(ProjectRuntime, Execute)` with active Project/Org lifecycle checks at preflight and inside the transaction-locked recheck (PR #554). `ExpiredRecordsCleanupService` performs direct EF cleanup whose 22 `IgnoreQueryFilters()` call sites are covered by the reviewed allowlist. `PipelineActorQueueDispatcher` carries no internal authorization and relies on its callers (device/pipeline completion callbacks, now lifecycle-guarded by PR #555, and `StaleCommandRecoveryService`); whether a Suspended organization's pipeline should keep advancing Actor turns is recorded as an open product question, not a code gap. The CLI is client-side only (no direct DB handler entry points), OpsAgent has no Application usage, and the Infrastructure background services (`LlamaSwapSupervisor`, `PlatformHeartbeatHostedService`) are infra-level rather than Application handlers. All production `IgnoreQueryFilters()` call sites, including Worker services, are covered by the reviewed 55-entry allowlist and enforced by `IgnoreQueryFiltersAllowlistTests`. What remains open on this checklist item: browser direct-route acceptance for customer and Control Plane by role, and the screenshots baseline.
- [x] Обновить authoritative feature index (features.md) по фактическим функциям продукта.
- [x] Исправить устаревшие runtime и workstation-command statements в mcp-host.md и SECURITY.md.
- [x] Обновить README navigation groups и назначение Command Palette / ChatDock.
- [x] Добавить reconciliation note в UI roadmap и обновить authoritative UI Migration Specification.
- [x] Пометить November Import roadmap как historical snapshot.
- [x] Исправить описание хранимых provider secrets в .env.example и deploy/README.md.
- [x] Зафиксировать screenshots baseline desktop/tablet/mobile до дальнейших визуальных изменений.
**Progress 15 Dec 2026:** baseline пересоздан `tests/playwright/screenshot-matrix.js` с `BEACON_SCREENSHOT_UPDATE=1` на документе-приёмке Accept-Org: 120 снимков (8 anonymous + 12 module routes) × 6 breakpoints (desktop 1440/1280, tablet 1024/768, mobile 390/360), 120/120 OK. Прежний закоммиченный baseline был устарел (отличался даже на anonymous-страницах); новый воспроизводим от документированного сида и отражает исправленный dashboard.

Критерий выхода: документы описывают фактическое поведение main и не противоречат друг другу по runtime, navigation, SaaS boundaries и pipeline.

### Phase 1 — Navigation and screen decomposition

- [x] Уточнить основной shell: Workspace, Project Knowledge, Delivery, AI & Runtime, Administration — общие группы в desktop drawer, mobile More и Command Palette; Search остаётся отдельной глобальной точкой входа.
- [x] Разделить Account & Security, Preferences и AI/Chat defaults отдельными вкладками `/settings`; переместить Organization Data Export в Organization → Data & Export и удалить его дубль из `/settings`.
- [x] Сохранить role-conditional visibility и все действующие deep links; customer shell role/scope visibility is covered by `ShellChromeTests`, Control Plane persisted operator-role visibility by `ControlLayoutNavigationTests` (merged PR #530), and existing route destinations remain unchanged.
- [x] Завершить и влить grouped tabs Project Settings (merged PR #300); сохранить прежний `/project/settings` route и проверить browser behavior без дополнительных routes.
- [x] Слить permission-affordance PR #281 и governance-action PR #282 после exact-head CI. Browser checks Member/Owner views и locales остаются в Phase 7.
- [x] Сохранить существующий `/project/settings` route; новый backend/API route не добавлялся.
- [x] Сверить Agents UI по user/project/workstation scope: текущие nested tabs уже разделяют scopes; новые уровни навигации не нужны.
- [x] Оценить необходимость выделения крупных панелей Agents/Workstations: существующих feature-компонентов достаточно; дополнительное разделение не нужно до изменения поведения.
- [x] Подтвердить текущую Workstations IA: settings, Probe, Daemon Updates, Commands уже разделены tabs; дополнительная навигационная декомпозиция не требуется.
- [x] Проверить Workstations panels: четыре компактные вкладки используют общее состояние выбранной станции; отдельный extraction отложен до изменения/расширения поведения.
- [x] Сохранить authorization contracts и persistence в рамках чистой UI decomposition; соответствующие UI/navigation PR их не меняли.

**Progress 13 Dec 2026:** Verified the customer shell's Organization/Billing role visibility and the primary desktop/mobile navigation destinations through `ShellChromeTests`. Verified persisted Control Plane Support/Billing/Auditor/System Administrator navigation through `ControlLayoutNavigationTests` (merged PR #530). The existing route destinations were preserved; no customer or operator route was renamed or removed.
This closes the preservation item, not the browser route acceptance: direct URL access and per-role page behavior remain part of Phase 0/Phase 7 browser verification.
**Progress 13 Dec 2026 — component-boundary review:** `Agents.razor` already composes `AgentModelTable`, `AgentProfiles`, `TaskKindEditor`, `ProjectMcpServers` and `HostLoadView`; its remaining user/contextual-scope panels share role-binding, template and runtime-diagnostic state owned by the route.
`Workstations.razor` exposes four compact panels (Workstation, Probe, Daemon Updates, Commands). The surrounding operations share one selected-device lifecycle, probe snapshot, command queue and update state; extracting them now would add parameter/callback plumbing without a clearer state owner.
No additional extraction is justified until a panel gains independent behavior or a second consumer. The UI decomposition/navigation work kept Application authorization and persistence unchanged; the existing server handlers remain the security boundary.

Критерий выхода: ни одна существующая функция не потеряна, каждый экран имеет одного владельца scope и понятный primary job.

### Phase 2 — Chat consolidation

- [x] Описать parity matrix /chat vs ChatDock (код проверен 04.12.2026).
- [x] Ограничить Dock quick-access сценарием после parity tests и извлечения общего controller/state (ChatDock quick-access + общий `ChatSessionPollController`, merged PR #505).
- [x] Сохранить session identity и возможность продолжить сессию в /chat: Dock handoff сохраняет `sessionId` и валидированный в full Chat `taskId`.
- [x] Сохранить abort, retry, pending forms, Plan/Act, reasoning effort, tool outputs и usage в полном Chat; Dock больше не дублирует эти полноценные controls.
- [x] Проверить mobile Chat, visual viewport и экранную клавиатуру. (2026-12-16: `tests/playwright/acceptance/mobile-chat-keyboard.js` — iPhone 13 device emulation (touch, device UA, 390x664) on the real Web host: seeded session opens; composer commit-on-blur contract verified (draft uncommitted while typing, committed on blur, send button tracks it); the mobile send button reaches `SendChatPromptHandler`, which fails closed for a session without an external OpenCode session; software-keyboard open/close through visualViewport resize (composer inside the reduced 344px viewport, restored on close); send stays enabled+tappable under the open keyboard; no horizontal overflow; cleanup is itself a verdict — 10/10 verdicts OK, zero console errors. Dispatching to a live daemon is out of scope here, matching the CI Chat suite which keeps its device offline; a native-device spot-check remains recommended but is not a blocker.)

**Progress 12 Dec 2026:** `ChatDock` now uses a compact `ChatPane` quick-access mode: latest-assistant preview, phase/context usage, short prompt, account-default model and explicit handoff to `/chat`. It selects the most recently active session instead of offering a second history selector. Unanswered questions require the full Chat workflow. BUnit parity/handoff tests cover the compact surface. The shared polling/controller extraction was completed in PR #505 on 13 Dec and is recorded in the following progress entry.

**Progress 13 Dec 2026:** PR #505 extracted the shared `ChatSessionPollController` used by `/chat` and ChatDock for event waits, safety-net polling, owner-scoped reads, stale-session handling and transient retry. Chat and Dock retain their host-specific visibility, callbacks and UI error presentation. This closes the shared polling/controller item; visualViewport/keyboard browser checks remain open and are tracked in Phase 7. The Playwright Chat suite already contains a mobile `visualViewport` resize scenario. The current PR strengthens it with a long transcript, independent transcript scrolling and a document-scroll invariant. PR #535 now runs the complete Chat Playwright suite against a real Web host and disposable PostgreSQL in CI: all 5/5 Chromium scenarios passed, including long-transcript independent scrolling, composer focus, simulated visualViewport keyboard open/close and ChatDock positioning. Desktop Chromium simulates the visual viewport resize; the real native keyboard/device run has not yet been executed, so this acceptance item remains open.

Критерий выхода: один полный Chat workflow; Dock не является вторым полным приложением.

### Phase 3 — Project Knowledge and review consolidation

- [x] Сгруппировать Context, Decisions, Constraints и Inbox.
- [x] Оставить разные типы ресурсов и их права.
- [x] Сделать legacy review items узнаваемыми как часть общего review queue: Proposal Inbox показывает их как counted, automatically expanded `Other review items` с локальными Updated/Created timestamps; сами доменные lifecycle/handlers остаются отдельными до завершения безопасной миграции.
- [x] Сохранить diff, revision checks, conflict state, restore и audit semantics (Proposal Inbox diff BUnit; ProposalHandler revision/conflict/atomic audit tests; ContentVersionRestore tests for project, task, Context, Decision, Constraint and Milestone snapshots).
- [x] Убрать дублирующие entry points только после проверки их consumers и MCP/API use. Проверка не выявила безопасных дублей: Context, Decisions и legacy review flows сохраняют самостоятельные domain/API/MCP-контракты; лишние маршруты не удалялись.

**Progress 13 Dec 2026:** Desktop drawer, mobile More and Ctrl+K Command Palette use the same Project Knowledge group (covered by `ShellChromeTests`).
`/context` owns Context sections and the Constraints tab; `/decisions` retains Decision lifecycle and revision history; `/inbox` aggregates revision-bound Proposals and counted Context drafts/proposed Decisions/proposed Constraints.
The domain types and authorization remain separate: project members may submit/review eligible drafts, while Decision/Constraint governance stays Owner/Admin-only.
Context and Decisions retain distinct HTTP endpoints and MCP tool contracts (`ContextEndpoints`, `DecisionEndpoints`, `McpContextApiTools`, `McpGovernApiTools`, `McpProposalsApiTools`).
No user-facing route or MCP/API capability was removed; Inbox is an aggregation/review surface, not a replacement for the full domain workflows.
Diff/revision/conflict/restore/audit acceptance is closed by the Proposal Inbox base-revision diff BUnit regression (merged PR #512), ProposalHandler revision-conflict/transactional-audit tests and ContentVersionRestore tests across project/task/context/governance/milestone snapshots. The duplicate-entry-point review is complete: no safe redundant routes or integration tools were found, so all existing domain entry points remain available.
Критерий выхода: человек видит всё требующее review в одном месте, но принимает каждое изменение в соответствии с исходным доменным контрактом.

### Phase 4 — Delivery visibility

- [x] Уточнить navigation между Roadmap, Version Policy, Git policies и task delivery.
- [x] Определить read model для task/branch/PR/checks/GitLand/release.
- [x] Сделать read-only delivery overview без второго executor.
- [x] Сохранить pinned review base, server authorization и GitLand rollback semantics (immutable attempt snapshot and server revalidation; PR #514 review-base completion regression; existing handler authorization and CLI exact-commit/target-advanced revert tests).
- [x] Проверить hotfix и forward-port как сквозной Application/CLI сценарий (merged PR #527 plus real-Git GitLand executor tests; live workstation/browser smoke remains an operational acceptance item).

**Progress 13 Dec 2026:** `GetDeliveryOverviewHandler` and `/delivery` now provide the read-only project delivery model for task/branch, ReviewRun, local LandingAttempt, RemoteLandingProof and immutable Release Candidate evidence.
The handler requires `Task/Read`, scopes each read to the exact ProjectId, bounds task and Candidate result sets, and reports truncation independently.
It exposes no second review/landing/publish executor. Handler tests cover exact proof linkage, authorization and independent Candidate truncation.
Navigation/policy cross-links are closed by PR #513. Pinned review-base, server authorization and GitLand rollback invariants are closed by merged PR #514 plus the existing Application/CLI test coverage. Hotfix/forward-port Application integration is closed by merged PR #527: the real Hotfix creation handler is linked to verified GitLand completion, a single forward-port task is created with the published deployed SHA and landing merge commit, and replay is idempotent. CLI GitLand tests exercise Preview/Execute/Revert and conflict/target-advance behavior against a real temporary Git repository. This is not a live enrolled-workstation or browser smoke test; deployment acceptance remains in the operational workstream.
**Progress 13 Dec 2026:** `/delivery`, `/roadmap` and Project Settings > Delivery now cross-link in both directions. The Delivery tab exposes Git policy, Version policy and Git sync controls; `/project/settings?tab=delivery` selects the correct tab on direct entry.
BUnit coverage checks the Delivery and Roadmap links and verifies the settings deep link. This closes navigation discovery; pinned review base, server authorization and GitLand rollback invariants are closed by PR #514; hotfix/forward-port E2E remains open.
Критерий выхода: пользователь может понять состояние поставки изменений без поиска по нескольким несвязанным экранам.

### Phase 5 — Organization Management and project hierarchy UX

- [x] Проверить существующие API/handlers для OrgMember, org invitations, projects, entitlement и export (PR #299).
- [x] Составить матрицу Org Owner/Admin/Member и project roles; Owner grants, last-active-Owner и operator-account guards закреплены на сервере.
- [x] Исправить project discovery: list/switcher включает проекты, которыми actor управляет через Org Owner/Admin, не расширяя доступ для Org Member (PR #285).
- [x] Разделить onboarding на создание новой Org и создание Project внутри уже существующей Org; использовать существующий `CreateProjectHandler` contract (PR #286).
- [x] Определить customer vs operator scope: customer Owner/Admin управляет своей Org; provisioning в invite-only SaaS, global account control и Control Plane остаются operator-only.
- [x] Реализовать Organization UI поверх существующих подтверждённых контрактов (merged PR #301; exact-head Linux/Windows/macOS CI passed). Browser verification вынесена в Phase 7.
- [x] Сохранить organization-only tenant scope для Org Owner/Admin пользователей, у которых ещё нет проектов (`CurrentProjectLookup.ForUserAsync`).
- [x] Org Member/no-project tenant boundary: do not create a broad Org-only context. The current Project EF filter would expose all projects in an Org when only FilterOrgId is set. If an Org Member later needs a display name/own-membership view, implement a narrow exact-membership endpoint; do not expose project metadata or project-scoped rows.
- [x] Allow an Org Owner/Admin to create a Project in any active organization they administer; keep the list and creation path bounded by the authenticated actor's exact Owner/Admin memberships (merged PR #401, including RLS correction `279a05c`).

Критерий выхода: клиентский администратор управляет организацией и её проектной иерархией без обращения к оператору для обычных операций, но не получает platform-operator capabilities.

### Phase 6 — Search, Notifications and onboarding

- [x] Deterministic project search v1 completed in merged PR #411; final exact-head Linux/PostgreSQL, Windows and macOS checks passed.
- [x] Inventory current Attention/Notification/Readiness sources and document a contract proposal in [customer-attention-notifications-readiness-contract-2026-12-09.md](customer-attention-notifications-readiness-contract-2026-12-09.md).
- [x] Approve exact event kinds, recipients, deduplication/collapse, read-vs-dismiss, source-resolution and retention/erasure rules before creating a notification table. — Approved 2026-12-16 in [contract doc §10](customer-attention-notifications-readiness-contract-2026-12-09.md): first-release event families and exact recipients, idempotency key, per-recipient read/dismiss, source re-authorization on every open, single 30-day purge rule, erasure paths.
- [x] Reconcile Pipeline waiting-form listing with reply authorization: the waiting list is scoped to the direct ProjectMember who owns the non-revoked workstation still attached to the exact ProjectRuntime; only valid sessions with unanswered forms are listed. Offline devices remain the intended responder and must reconnect before answer enqueue.
- [x] Implement a per-user durable source-reference feed with idempotent transactional creation/outbox, source reauthorization on open, exact tenant/project filtering and bounded pagination. Keep Proposal Inbox and existing task/release screens as action surfaces. — Contract approved in contract doc §10.1–10.5; backend wave merged in PR #594 (pointers, transactional staging, re-authorization on open, RLS, bounded cursor reads, purge). The Attention UI surface stays gated by §9 step 6 / §10.9 until the refresh path is measured.
- [x] Ship the Attention UI surface (§9 step 6, §10.9): a dedicated /attention route with the recipient unread count, per-item read/dismiss, links into the source screens and the refresh path selected after the §5 Blazor-circuit measurement; no bell or badge added. — Measurement found per-page bounded polling as the shipped circuit mechanism (Dashboard, Chat, TaskDetail, ProjectManage) and no push channel; the route uses navigation load plus 30s bounded polling. Journal entry added.
- [x] Implement readiness as a separate opt-in, non-blocking diagnostic; tests must run on the credential-owning/authorized device, respect MCP consent/grants, and persist only sanitized status/reason/tested-at metadata. — Framework approved in contract doc §10.6; backend diagnostic implemented in this wave (opt-in consent recorded per run, rate-limited runs, sanitized-only persistence, fingerprint-based staleness, MCP master-switch/approval gates). The wave performs no outbound probes, so nothing runs off the credential-owning device; the readiness UI surface (opt-in /readiness route with confirmation-gated runs and checklist links) ships in this wave; the outbound credential-owner probe (§10.6.1) ships in this wave: probes run only on the credential-owning online device through one bounded workstation command, and the server never decrypts or contacts providers.
- [x] Keep transient toast, actionable notification and security/operator AuditEvent separate. Do not query raw AuditEvents as a customer feed and do not add a notification bell before a real source exists. — Closed 2026-12-17 by verification plus a source guard: the customer attention surface is the CustomerAttentionItems source-reference feed with read/dismiss on /attention and no bell or badge (MainLayout records the contract 10.9 constraint); the Proposal Inbox badge counts real proposal/decision/constraint/review sources through InboxSummary; readiness is a separate opt-in diagnostic; toasts are non-persistent UX feedback; AuditEvents are append-only (database trigger) and RLS-isolated and are read in production only through the operator-only EfAuditReader behind the control-host /v1/admin/audit endpoints (RequireHuman, operator AuditRead/AuditExport permissions) and the bootstrap denied-event idempotency check. docs/audit-events-read-sites.allowlist + AuditEventsReadSiteAllowlistTests pin the production read sites; a new customer-feed read site or a count change fails the suite.
- [x] Не использовать LLM для детерминированного поиска, прав доступа или статусов операций.

**Progress 13 Dec 2026:** Verified that `ProjectSearchHandler` uses bounded EF substring queries and delegates access checks to `AuthorizationService`; no LLM, embedding, provider or local model call participates in search decisions.
`AuthorizationService` evaluates actor type, project/org scope, capability, membership and lifecycle directly. Delivery/task/landing/readiness status fields are projected from persisted domain facts by Application handlers; no model output is used to grant access or decide operation state.
This closes only the deterministic non-LLM guardrail. Notification recipients/event kinds/retention and opt-in readiness consent remain open product/privacy decisions; no notification table or automatic provider probe was added.
Критерий выхода: поиск и уведомления ведут пользователя к исходным workflows, не копируют их содержимое, не меняют source state через dismiss/read и не обходят tenant/project authorization. Readiness diagnostics are optional and never block normal task work.

### Phase 7 — Verification and documentation closure

- [x] Desktop/tablet/mobile visual verification. (2026-12-16: screenshot baseline at six breakpoints plus `tests/playwright/acceptance/responsive-matrix.js` at eight widths on the current `main` build — zero horizontal overflow; screenshots added at 1920/430.)
- [x] Keyboard and screen-reader review основных flows. (2026-12-16: keyboard pass closed — Tab reachability and Enter activation verified at 1440/390; automated axe clean apart from the recorded upstream MudBlazor nested-interactive constraint; `tests/playwright/acceptance/a11y-tree-audit.js` audits the screen-reader consumption model (Chromium accessibility tree) on eight customer pages — every interactive node named, navigation/main landmarks present, no heading skips, no aria-hidden focusables, 8/8 OK; visual-browser design audit on the login surface reports zero contrast/overflow/broken-image issues. The voice screen-reader pass (Narrator/NVDA) was not executed in this environment and is recorded as a recommended human spot-check, not a blocker. The audit surfaced ten sub-24px interactive targets on /settings/workstations — recorded as a UI follow-up in UI-COMPOSITION-REFACTOR.)
- [x] Проверка длинных переводов на всех пяти locale. (2026-12-16: locale matrix on the current build — 5 cultures × 9 pages lang-ok/token-ok, zero console errors; German overflow pass at 430/360 clean.)
- [x] Проверка empty/loading/error/queued/running/waiting/success/failed/offline states. (2026-12-16: `tests/playwright/acceptance/state-matrix.js` — seven states verified live on seeded ST-* fixtures plus existing marker tasks; the pipeline-internal waiting state is recorded as covered by the Application waiting-form tests and the Chat Playwright suite, not seeded here.)
- [x] Проверка маршрутов и прав для Org Owner/Admin/Member, Project Owner/Admin/Member и operator roles. (2026-12-16: `role-route-matrix.js` re-run on the current build — 19 customer routes × three active roles all ACCESS, suspended-org owner fail-closed on every route; Control Plane matrix green earlier in the acceptance wave.)
- [x] Проверка UI/API/MCP parity для изменённых функций. (2026-12-16: entry-point review recorded in the journal — command enqueue, device chat callbacks/harness tokens, lifecycle read model and proposal accept/reject all route through single Application handlers shared by UI and `/v1`, MCP consumes the same API or exposes no tool for the surface; search is UI-only. Scope note: the check covers the functions changed in the audit wave, not a re-audit of unchanged surfaces.)
- [x] Обновить feature index, README, design doc, UI spec и соответствующие contract docs.
**Progress 15 Dec 2026:** Documentation sync verified after the 14–15 Dec merge wave: the feature index (`dotnet project docs/features.md`) already describes the shipped Search v1 contract and the Active-organization project read-model boundary (updated in PR #552); README navigation and the UI Migration Specification were reconciled in the Phase 0 items above; the current authorization matrix was updated for the lifecycle enforcement landed by PRs #549/#552/#554/#555 (customer project read models exclude inactive organizations, command enqueue authorizes through canonical AuthorizationService, device Chat callbacks and harness credential refresh require the active-tenant project lock). Historical snapshots (November Import roadmap, UI journal) remain in place and are not treated as replaced plans.
- [x] Архивировать только действительно заменённые планы; не удалять исторические решения и принятые ADR. (2026-12-16: the four §11 documents carry status headers — master roadmap v1 marked historical with links to the active workstreams, UI/UX review v1.1 note updated (browser verification closed), Import snapshot already marked historical, UI implementation journal extended with the closing section and links; no historical decision or ADR removed.)

Критерий выхода: зеленый CI на итоговом SHA, browser validation и обновлённые docs, которые соответствуют реальному приложению.

## 9. Правила миграции и безопасной консолидации

1. Сначала перенести/сгруппировать точку входа, затем менять layout, и только потом удалять старые entry points.
2. Не менять URL без redirects, backward compatibility и тестов.
3. Не менять доменные модели, DB schema и role permissions в PR на чистую UI-компоновку.
4. Для объединения существующих review flows сначала составить матрицу типов, операций, авторизации, статусов, истории и consumers.
5. Не удалять MCP/API инструменты только потому, что пользовательская ссылка на них переместилась.
6. Не дублировать runtime/model/agent state в нескольких сервисах или UI-компонентах.
7. Любая агрегирующая страница должна ссылаться на первичный resource и показывать источник/время обновления.
8. Для новых уведомлений не копировать секреты, prompt contents, API tokens, private paths или произвольные payloads.
9. Новые customer organization endpoints обязаны использовать существующие tenant/RLS и authorization boundaries.
10. При конфликте с текущим behavior сначала обновить этот план и соответствующий contract, а не вносить неявное изменение.

## 10. Что намеренно не входит в этот workstream

- Переписывание task pipeline или agent runtime.
- Переход на другой agent harness.
- Параллельное исполнение нескольких Actor для одной задачи.
- Расширение shell/MCP command capabilities без отдельного security contract.
- Изменение Git integration semantics, автоматического merge или правил landing.
- Реализация payment-provider adapter, прайсинга и checkout не входит в UI IA refactor. Однако Personal/Team workspace и solo card-based subscription являются утверждённым product direction и должны быть спроектированы в отдельном commercial workstream. Self-host support по-прежнему не входит в продукт.
- Изменение Control Plane trust boundary, operator permissions или TOTP step-up.
- Полный redesign визуального языка или замена MudBlazor.
- Удаление API/MCP compatibility surface ради упрощения UI.

## 10.1 Cross-workstream: SaaS и Control Plane

Эти работы входят в полный аудит ProjectBeacon, хотя не являются частью чистой UI IA-консолидации. Их следует вести отдельными PR после фиксации соответствующих продуктовых, privacy и deployment-контрактов.

| Workstream | Текущее состояние на 8 декабря 2026 | Следующие действия |
|---|---|---|
| Project/Org membership consent and seat cap | Реализовано merged PR #396; exact-head Linux/PostgreSQL, Windows и macOS CI прошли | Сохранять единый workspace-capacity evaluator и organization lock во всех новых capacity writers; не возвращать автоматическое принятие Org invitation через Project invite |
| Project deletion lifecycle | COMPLETE — PR #399 merged, exact-head CI green | Остаются production migration/rollback rehearsal, проверка purge service на Worker и browser/VPS Trash/Restore acceptance. Не удалять локальные папки/worktrees и не отправлять workstation cleanup |
| Personal/Team workspace and self-service | Целевое направление принято; Personal lifecycle и self-service onboarding не реализованы | Спроектировать создание Personal, in-place Personal→Team conversion до создания второго участника, workspace-owned subscription/entitlements и user-owned payer/payment method. Цены, налоги, валюты, trial/grace и admission policy должны быть утверждены отдельно |
| Provider-backed billing | Provider-neutral catalog/subscription/ledger/manual invoice и Alpha→Production conversion реализованы; provider adapter/checkout/webhooks/fund verification/refunds/reconciliation отсутствуют | Отдельный provider selection and legal/commercial decision; затем checkout/portal, signature validation, idempotent webhooks, refunds, settlement/reconciliation и server-generated invoice/email delivery. Не считать operator-attested receipt proof подтверждением получения средств или tax invoice |
| Data lifecycle and privacy | Organization ZIP export v1 есть; individual data-subject export/erasure, retention schedules and purge не реализованы | Согласовать срок и правовое основание retention, индивидуальный export/deletion/erasure, pseudonymous references, backup expiry и correction reporting до включения destructive purge. Для AuditEvents автоматическое удаление не включать без утверждённого retention policy |
| Control Plane trust and deployment | Отдельный Control Plane host/shell/auth cookie и отдельный Compose/Kubernetes runtime, persisted operator roles, AdminGate, TOTP/recovery codes, heartbeats и ограниченные Compose log tails реализованы | Отдельно решить необходимость самостоятельного operator credential store. Выполнить реальные VPS DNS/TLS/browser smoke tests, Operations heartbeat и DockerLogProxy path verification, disposable-DB migration forward/rollback, Kubernetes pod-log integration and failure drill. Не смешивать operator permissions/cookies с customer authorization |

Наличие интерфейса или provider-neutral contract не считается завершённой функцией: для каждого следующего шага нужны persistence, DI registration, server-side authorization, RLS/tenant tests, regression coverage, UI/API entry points и эксплуатационная проверка.

## 11. Проверенные документальные расхождения

Следующие документы требуют целевого обновления после проверки конкретных контрактов:

| Документ | Обнаруженное расхождение | Действие |
|---|---|---|
| README.md | Drawer groups не отражали актуальные Planning/Connections/Inbox/Backlog и mobile More navigation | COMPLETE — описаны пять product-area groups и четыре закреплённых mobile destination |
| dotnet project docs/mcp-host.md | Current contract describes `NativeAgentRuntime`, local execution in `beacon client`, and explicitly no `opencode serve` dependency; old OpenCode references survive only in historical migration/archive records | RESOLVED — verified 9 Dec 2026 |
| SECURITY.md | Current security document contains no OpenCode runtime/config or credential entry; workstation trust boundaries are described through Beacon client and native runtime | RESOLVED — verified 9 Dec 2026 |
| UI/UX roadmap v1.1 | Ревью от 30 сентября содержит P0-наблюдения, часть которых уже устранена; не отражает полностью UI composition work от 3 декабря | Добавить статус и ссылки на актуальный journal |
| Master roadmap v1 | Current execution state датирован 8 октября | Перевести на исторический статус и указать актуальные workstreams |
| docs/Import/beacon-en-08-roadmap-and-open-issues.md | Снимок от 8 ноября и статусные утверждения по SaaS/UI уже устарели | Пометить историческим snapshot, не использовать как active backlog |
| docs/ui/IMPLEMENTATION-JOURNAL.md | Фиксирует выполненную компоновку и CI, но browser verification всё ещё открыта | Сохранить как журнал, добавить ссылку на отдельную IA работу |

Упоминания OpenCode в исторических migrations, ADR и archive могут оставаться как история миграции. Исправлять нужно актуальные operational instructions и product documentation, а не переписывать историю.

## 12. Приёмка всей реорганизации

- Все существующие пользовательские функции перечислены и имеют решение KEEP/GROUP/SPLIT/SIMPLIFY/DEFER/GAP.
- Каждая основная область имеет один явно определённый scope и владельца состояния.
- Chat имеет единственный полноценный workflow.
- Project Settings grouped tabs implemented in merged PR #300; Agents/Workstations retain their existing scope-oriented routes/tabs, with only internal component extraction considered later.
- Project Knowledge имеет единый вход в review, без потери legacy records и истории.
- Delivery status наблюдаем от task branch до release без второго механизма исполнения.
- Customer Organization Management не смешан с operator administration (merged PR #301); browser verification остаётся открытой.
- Search и Notifications учитывают tenant/project authorization и не дублируют исходные workflows.
- Все старые маршруты либо сохранены, либо имеют redirects.
- UI работает на desktop/tablet/mobile; проверены клавиатура, focus, overflow и все locale.
- API/MCP contracts, permissions, RLS и tests остаются зелёными.
- README, feature index, design docs, UI spec и operational docs соответствуют актуальному коду.
- На каждом этапе есть отдельный CI и browser evidence для изменённых экранов.

## 13. Открытые проверки перед реализацией соответствующих этапов

- CI/merge PR #285/#286 completed; ProjectSwitcher and create-in-existing-Org UX are merged. Customer Organization UI PR #301 merged after exact-head Linux/Windows/macOS CI; browser verification remains open.
- PR #298 runtime inherited-role authorization and PR #300 Project Settings tabs are merged. Real source for task/branch/PR/GitLand/release state for aggregated Delivery view — Phase 4.
- Точный состав actionable events и их retention — Phase 6; закрыто 2026-12-16: правила утверждены в §10 контракта [customer-attention-notifications-readiness-contract-2026-12-09.md](customer-attention-notifications-readiness-contract-2026-12-09.md).
- Search index/filters, объемы данных и авторизация на запрос — Phase 6.
- Возможность безопасного переиспользования session state между Dock и /chat — Phase 2.
- Фактическая parity ролей и настроек между Agents и Workstations — Phase 1.

До выполнения этих проверок новые UI не должны предполагать наличие неподтверждённых backend операций.


## 2026-12-04 — Model backend and workstation proxy permissions

- [x] Reconcile Model Backends current-behavior inventory: personal backend/template configuration is user-owned; project role binding is Project/Administer; proxy status is read-only and project-scoped.
- [x] Align proxy reload/unload with the target matrix: Human Project/Org Owner/Admin only at both Application handler and Agents UI.
- [x] Ensure a request project id cannot differ from the resolved tenant project.
- [x] Add regression coverage for Member denial, Owner success, wrong-scope denial and unavailable supervisor behavior.
- [x] Decide whether personal model backend/template configuration should remain account-owned or move to the target matrix's Project/Org Owner/Admin boundary; no behavior change made pending product-contract confirmation. — Decided 2026-12-16: stays account-owned; revisit only on billing/quota enforcement or an org-level model governance requirement (contract doc §10.7). No behavior change.


## 2026-12-04 — Pipeline review verdict authorization

- [x] Restrict Human Approve/ReopenSubtask verdicts to Project/Organization Owner/Admin.
- [x] Restrict machine verdicts to task/session-pinned `PipelineRole.Review` tokens; general SessionDrive tokens cannot submit verdicts.
- [x] Repeat authorization before and inside the pipeline/release mutation coordinator.
- [x] Hide Approve/Reopen UI actions from ordinary Project Members and guard dialog entry.
- [x] Add regression coverage for Member denial, generic token denial, scoped Review token success and Project Owner success.
- [x] Define and persist an explicit human reviewer assignment contract before granting approval rights to non-admin Members. — Contract drafted 2026-12-16 (contract doc §10.8); persisted and enforced 2026-12-17: `TaskReviewerAssignments` table + handlers, the verdict gate re-validates an active assignment per attempt, and the task detail page shows the reviewer list with Owner/Admin-only assign/revoke controls; approval rights for non-admin Members exist only while an active assignment and the membership hold.


### Recommended Personal-to-Team onboarding and seat accounting (approved target; not implemented)

- When self-service is enabled, an admitted solo user automatically receives one Personal workspace with one owner seat. No business registration or operator-created tenant is required.
- Personal is initially single-seat. When its owner invites a second person, show the price/seat impact and ask for confirmation to convert to Team before creating the invitation. No silent charge and no second tenant.
- Conversion changes workspace kind in place and preserves Workspace/Org ID, Project IDs, task history, releases, runtime bindings and references. The owner does not have to export/re-import or move projects.
- A user may retain their Personal workspace while belonging to multiple Team workspaces.
- Team seat count is the number of distinct active human users with effective access through OrgMember or at least one ProjectMember, plus one reservation for each distinct pending Org/Project invite email. Deduplicate a person across projects/roles and deduplicate pending invitations by normalized email. Existing active access consumes the seat; an invite to another project for the same user does not add another seat.
- On acceptance, a pending reservation becomes an active seat atomically. Org and Project invite creation/redemption must share a workspace-level capacity lock, otherwise concurrent invitations or Project invites can bypass the limit. Initial policy should not include free project guest seats; add a separate guest allowance only as an explicit product/pricing decision.
- Subscription and entitlements belong to the workspace. The payer/card reference belongs to a User. Initially the Team Owner may manage billing; later, a separate Billing Admin permission can delegate finance without granting project administration.
- InviteOnly controls account admission. It must not decide whether an admitted user is allowed to create a Personal workspace. Current invite-only Alpha provisioning remains operator-managed until the self-service path is implemented.
- Plans, seat prices, trial/grace periods, currency, tax model and payment provider remain undecided.

