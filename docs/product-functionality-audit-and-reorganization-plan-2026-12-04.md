# ProjectBeacon — аудит функциональности и план реорганизации

Дата исходного аудита: 4 декабря 2026  
Последнее обновление продуктовых решений: 5 декабря 2026  
Базовая ветка: main  
Базовый commit: e3dc3ff0f5e3aab800ee1ba144cf2a9c2a674701  
Версия: 0.7.6.0  
Рабочая ветка: audit/product-model-decisions-2026-12-05  
Статус: функциональный аудит; продуктовые решения 5 декабря приняты и задокументированы. Их реализация выделяется в отдельные PR.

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
- Project и Organization — разные границы доступа. Проектное членство не является заменой организационного членства. **Целевой контракт:** прямое Project invitation создаёт `ProjectMember` независимо от `OrgMember`; пользователь может работать в проекте, не становясь участником всей организации. **Текущая реализация:** `AcceptInviteHandler` дополнительно создаёт `OrgMember(Member)`, если получатель ещё не состоит в Org; project-only invite acceptance остаётся implementation gap.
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
| Оперативный Dashboard | Dashboard | KEEP | Сохранить как обзор текущей работы, не возвращать туда административные формы проекта |
| Kanban Board | Board | KEEP | Сохранить как основной оперативный способ менять статусы |
| Backlog | Backlog | KEEP | Сохранить как список для сортировки, фильтрации и планирования; не сливать с Board |
| Task Detail | TaskDetail | KEEP + STRUCTURE | Оставить центральной страницей задачи; сохранить primary actions, Work, Pipeline, Context, Discussion, Workspace и Agent Results & Findings; вынести ожидающие agent forms в отдельную область Requests |
| Task steps | TaskDetail | KEEP | Оставить небольшими чек-листами внутри задачи |
| Dependencies | Task/Task API/MCP | KEEP | Должны быть видны в контексте задачи и учитываться при планировании; не превращать в отдельный task tracker |
| Comments / Discussion | TaskDiscussionPanel | KEEP + CLARIFY | Оставить для разговорной истории и замечаний участников |
| Review Notes | TaskReviewNotesPanel | KEEP + CLARIFY | Оставить как структурированные заметки ревью; визуально объяснить разницу с Discussion |
| Task Workspace | TaskDetail / Task workspace tools | KEEP | Сохранить как артефакты задачи, созданные агентами и людьми |
| Attachments | TaskAttachmentsPanel / DatabaseAttachmentService | KEEP — storage safeguards implemented; lifecycle + attribution/authorization boundary GAP | PostgreSQL payload storage, 10 MiB/file, project/task count/byte quotas, two concurrent uploads, signature-derived media type, executable/archive/HTML/SVG rejection, metadata-only list, bounded reads, and safe forced downloads. Individual delete is absent; the only cleanup is destructive Task→Attachment→Content cascade. CreatedById is stored but DTO/UI expose only CreatedByType. HTTP upload checks TaskWrite and downloads TaskRead, while Web calls the storage service directly without an explicit AuthorizationService check (currently all Human ProjectMembers have Task Update, so this is a layering gap, not a confirmed escalation). Missing: antivirus/quarantine, expiry/retention purge and content-hash dedup. Define delete authority/soft-vs-hard semantics, scan/read gates, uploader attribution, retention/legal hold and consistent authorization before schema work. |
| Task phases / Task Kinds | Agents / TaskKindEditor и TaskDetail | GROUP | Управление типами задач в AI & Runtime; назначенные фазы остаются видимы в Task Detail |
| Subtasks | Task Work panel / Pipeline | KEEP | Оставить частью Pipeline задачи; не создавать отдельный независимый backlog подзадач |
| Pipeline sessions | PipelinePanel / ActivityPanel | KEEP | Сохранить историю Planner/Actor/Review и диагностику в задаче |
| Pipeline actions | TaskDetail / PipelineDialog | SIMPLIFY PRESENTATION | Сгруппировать primary, secondary и destructive действия; не убирать retry/cancel/reopen/force-close без замены сценария |
| Pipeline activity | PipelineActivityPanel / PipelinePendingFormsPanel | KEEP + SPLIT PRESENTATION | Оставить ленту активности по сессиям; интерактивные формы вынести в отдельную область Agent Requests, не теряя answer state |
| Context brief | TaskContextPanel | KEEP | Оставить предварительный просмотр собранного контекста и бюджета в задаче |
| ChatDock | MainLayout / ChatDock | SIMPLIFY | Сделать quick interaction: текущий диалог, короткий prompt, краткий статус и переход в /chat. Убрать дублирующие полноценные controls по мере проверки parity |
| Full Chat | /chat | KEEP | Единственное полное рабочее место для истории, сессий, модели, streaming, tool calls, forms, Plan/Act, retry и abort |
| Global command palette | CommandPalette | RENAME / CLARIFY | Называть Navigate/Commands или явно обозначить навигационное назначение. Не обещать поиск содержимого |
| Global data search | отсутствует как полноценный сценарий | GAP | Добавить поиск по задачам, проектам, Context, Decisions, Releases и Reports |

Task UI прошёл отдельную компоновочную работу. PR #273 merged; Agent Requests, Agent Results & Findings, actor-aware WorkspaceIndex/WorkspaceRead и fixed-viewport/inner-scroll layout уже находятся в main. Сохраняются permission gates из #302/#305; browser verification fixed viewport и task scroll ownership остаётся обязательной.

Проверка фактических вызовов Application handlers выявила route-level регрессию: `ListProjectTasksHandler` требует `ActorContext` и проверяет `Task/Read`, но исходные вызовы в `Backlog.razor` и `Roadmap.razor` передавали только request и тем самым использовали пустой actor. В результате оба экрана могли получать Forbidden вместо списка задач, хотя `Board`, `ContextCostReport` и HTTP endpoint передают actor явно. Исправление call sites и member regression tests вынесены в отдельный PR #284.

Отдельно `DeleteTaskHandler` требует `Task/Delete`, который `AuthorizationService` относит к Project Administer. При этом Backlog и Task Detail показывали destructive Delete всем участникам. PR #284 скрывает эти affordances при отказе того же permission check и оставляет участникам разрешённые Task Read/Create/Update действия.

### 5.2 Project Knowledge

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Context sections | Context | KEEP | Оставить основным источником проектного контекста |
| Project description | Context / Project Settings | CLARIFY OWNERSHIP | Определить одну основную точку редактирования и показывать ссылку из другой |
| Context history / restore | Context | KEEP | Сохранить revision history и восстановление как новую ревизию |
| Export AGENTS.md | Context | KEEP | Оставить экспортом проекции контекста, не превращать файл в отдельную систему хранения |
| Constraints | Context | GROUP | Визуально отделить от обычных секций, но пока не выносить в отдельный route |
| Decisions | Decisions | GROUP | Оставить самостоятельный экран в Project Knowledge |
| Proposal Inbox | Inbox | KEEP + GROUP | Единый центр reviewable changes |
| Legacy review records | Inbox | MIGRATE GRADUALLY | Оставить до перевода всех старых сценариев. Не удалять только потому, что появился Proposal |
| Proposal diff / base revision / conflict | Inbox | KEEP | Сохранить прозрачное сравнение, конфликт revision и человеческое подтверждение |
| Bulk review | Inbox (`AcceptSelected`) | KEEP — per-item sequential semantics verified 2026-12-06 | The UI calls the ordinary `AcceptProposalHandler` once per selected Pending proposal; each call repeats Human/project membership/governance/status/expiry/payload checks, and reports accepted/queued/conflict/error per item. Partial successes are intentional; this is not one atomic batch. Legacy Context/Decision/Constraint review is separate and not bulked. |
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
| Local run_command / Project MCP | Native harness + project MCP | LIMITED / TRUST BOUNDARY VERIFIED | run_command uses argv validation, blocked executables, read-only Git allowlist, local Ask/Auto policy, manifest-fingerprint approvals, clean child env and detached worktree. Agent Profile CommandsEnabled is monotonic (override can narrow only); Pipeline command execution is Actor-only, Plan mode blocked. Auto skips consent. Neither run_command nor stdio/HTTP Project MCP is an OS sandbox: child scripts/MCP tools retain workstation-user or remote-server capabilities. Project MCP is a separate path gated by project Enabled + workstation master consent + exact local descriptor/runtime fingerprint + Actor AllowedMcpTools; its tools do not pass through run_command's executable/path policy. Keep Ask default and be explicit about Auto/MCP trust; a restricted OS account/container is needed if outside-worktree access must be prevented.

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
| Task branch / commits / PR | CLI / MCP / Task Detail | PARTLY IMPLEMENTED | Task branch pin and Review proof exist; `git_pr status`/`forge_read` read live PR/check/review state on the workstation, but Task Detail does not show the complete snapshot or its freshness. |
| GitHub PR status/checks | workstation `git_pr` / `forge_read` | PARTLY IMPLEMENTED | Agent reads bounded live state; no persisted customer-facing project PR/check feed or exact-head snapshot in Task UI. |
| GitLand | Task pipeline | KEEP | Сохранить server-authorized preview/execute/revert flow |
| Release history | Roadmap | PARTLY IMPLEMENTED | ReleasePrepare PR, candidate/prepared SHA, publication tag, deployment run/version/SHA are persisted; candidate evidence is not joined to task PR/GitLand in one view. |
| Delivery overview | Task Detail + daemon `forge_read` + Roadmap | GAP — no joined Web read model | Shared `ReviewRun` proof branches into either local GitLand `LandingAttempt` or external GitHub PR path (`forge_read` before merge, `RemoteLandingProof` after verified merge); these are alternatives, not sequential stages. PR #388 (exact-head Linux/Windows/macOS CI passed) is the superset of #358: it exposes safe typed latest `ReviewRunProofDto` plus exact-attempt/source-bound external `RemoteLandingProofDto` in Task Detail. It returns only the latest ReviewRun and latest LandingAttempt; no historical read model. Pre-merge `forge_read` returns a `collectedAtUtc` exact-head/review/check snapshot; if the tool runs in a session, its raw result can be stored in the bounded `PipelineSession.ActivityJson` and shown in Activity. What remains missing is a typed independently queryable Delivery snapshot/history and project-level rollup. `ReleaseCandidateSnapshot` schema v1 pins milestone/task content, task statuses/revisions/checklists and version-impact declarations/warnings, plus Candidate/base/prepared SHAs, but not per-task ReviewRun/LandingAttempt/RemoteLandingProof IDs, PR or merge SHAs. The snapshot has no customer read DTO; `ReleaseDto`/Roadmap show Candidate state/ID and PR link but not Candidate SHA/tree/manifest or snapshot warnings. Prepare currently records missing/unconfirmed Version Impact as warnings and does not hard-block non-Done tasks; decide whether this needs explicit acknowledgement or a blocker. Evidence linkage still requires exact branch/SHA continuity validation. A read-only Delivery view should preserve explicit Milestone/Release vs Unassigned and exact-SHA/freshness provenance; do not add another merge/execute/publish path. Merge #388 as one superset and close overlapping #358; do not duplicate the patch. |
| Reports | Reports | KEEP | Сохранить генерацию и просмотр отчётов |
| Context cost report | Reports | KEEP | Оставить специализированным аналитическим отчётом |
| Product/usage analytics | частично Dashboard/Reports | GAP | Добавлять постепенно после согласования метрик и источников |

Delivery не должен дублировать Task Detail. В задаче остаётся статус конкретного изменения, в Roadmap — планирование и релизы, в будущем Delivery overview — агрегированная картина по проекту.

### 5.5 Administration и SaaS

| Функция | Текущее место | Решение | Целевое действие |
|---|---|---|---|
| Project list / project switcher | `ListMyProjectsHandler` includes direct `ProjectMember` plus Owner/Admin membership in the project's owning Org | COMPLETE — PR #285 merged | Organization Owner/Admin can discover every managed project without artificial direct membership; ordinary Org Members still require direct project membership |
| Project creation | `/projects/new` | IMPLEMENTED IN OPEN PR #360 — exact-head CI passed | Human Owners/Admins can select any active Org they manage; Member-only/suspended/unrelated Orgs are excluded. The selector uses a narrow user-bound OrgMembers self-read SELECT RLS policy, not an unscoped Org/member directory; `CreateProjectHandler` rechecks exact `Org/Administer`. System Admins retain only the exact active `ActorContext.OrgId` option. New-Org creation stays a separate choice and remains denied by `CreateOrgHandler` under InviteOnly. |
| Project delete/list | Project Settings / `DeleteProjectHandler` | CONTRACT APPROVED — implementation gap | Current code still physically deletes when no Release exists, blocks when Release history exists, and authorizes generic `Project/Administer` (too broad). Target: reversible 30-calendar-day Beacon-side soft-delete/restore by owning Org Owner or System Admin only; Project Owner/Admin and Org Admin must be denied. Preserve all Release/Candidate/content history during recovery. Requires a lifecycle permission, active-project EF + PostgreSQL RLS enforcement across 32 `IProjectScoped` entities (beware permissive RLS policies combining with OR), a narrow restore/purge path, token/invite suspension rules, and lifecycle serialization across WorkstationCommand enqueue/claim/complete because commands are device-scoped and not project-RLS-protected. Cancel Pending commands; Running commands require exact-generation daemon stop/ack, not token revocation alone. Never delete local directories/worktrees or send cleanup commands. See `docs/project-soft-delete-implementation-map-2026-12-06.md` for current code-path inventory and interleaving tests. |
- **Verified current mismatch and implementation boundary:** `DeleteProjectHandler` still checks generic `Project/Administer`, hard-deletes dependent data when no Release exists and returns Conflict when any Release history exists. No lifecycle state, restore route or 30-day purge worker exists. `Project.DeletedAt` alone is insufficient: EF filters and PostgreSQL RLS must consistently hide all 32 `IProjectScoped` entities, and permissive RLS policies combine with OR. `WorkstationCommand` is device-scoped/not project-RLS-protected; claim-by-DeviceId and ProjectRuntimeResolver's `IgnoreQueryFilters` need an atomic active-project gate. Pending command cancellation/token revocation do not prove a running process stopped; a generation-bound stop/ack is required before claiming termination. Full impact map and interleaving tests: `docs/project-soft-delete-implementation-map-2026-12-06.md`.
| Project general settings | Project Settings | KEEP | Оставить |
| Project Git / Version / Proposal policies | Project Settings | GROUP — merged PR #300 | Вкладки This project, Git & releases, Governance, Project folder и Members используют прежний `/project/settings` route; browser verification scroll/keyboard/locales остаётся открытой |
| Project members and invites | ProjectMembersPanel; `/v1/projects/{projectId}/members` and `/v1/projects/{projectId}/members/{userId}/role` | KEEP — role management merged PR #306 | Roster, invitations, removals and Member/Admin role changes are available to authorized managers. Owner transitions require Project/Org Owner or system admin; the last active Owner cannot be demoted. |
| Project member role changes | Members panel and `PUT /v1/projects/{projectId}/members/{userId}/role` | IMPLEMENTED — PR #306 merged | Application authorization, Owner transition guard, audit trail and Member/Admin UI affordances are covered by regression tests. |
| Multi-user task collaboration / shared workstations | Project invites, ProjectMembersPanel, ProjectRuntime and Task Pipeline | PARTLY IMPLEMENTED — policy clarified | Project-only acceptance remains unimplemented: AcceptInviteHandler provisions OrgMember.Member and may expire a matching pending Org invite (including Admin/Owner) when a user accepts only the Project invite. PR #321 closes safe first-run workstation selection; multiple eligible devices require explicit DeviceId and task pins are preserved. PR #330 closes effective-access runtime revocation and exact owner detach. Explicit post-pin worktree migration and generic running-process stop/ack remain open; the pinned branch, sidecar metadata and unpushed WIP commits reside on the source workstation and require a verified transfer protocol. |
| Project labels | ProjectLabelsPanel | KEEP | Оставить на проектном уровне |
| Organization profile / discovery | `/organization`; `/v1/orgs`, `GET/PUT /v1/orgs/{orgId}` | IMPLEMENTED — PR #301 merged | Customer page is tenant-bound, permission-aware and uses the existing actor-scoped Org handlers; Org Member with no direct ProjectMember still lacks organization-only tenant scope. |
| Organization members | `/organization`; Org member list/role/remove API | IMPLEMENTED — PR #301 merged | Owner/Admin manage roster and invitations. An Org Member without a direct ProjectMember receives no broad tenant context; an optional own-membership/display card must use a narrow exact-membership read. Owner/last-active-Owner and operator-account guards remain server-enforced. |
| Organization invitations | `/organization`; `POST/GET/DELETE /v1/orgs/{orgId}/invites` | IMPLEMENTED — PR #301 merged | Owner/Admin issue/revoke invitations in the customer UI; server-side Owner-grant and redemption checks remain authoritative. |
| Organization creation | `/projects/new` → `CreateOrgHandler` or existing-active-Org path → `CreateProjectHandler` | PARTIAL / deployment and selector constraints | New-Org creation is available only when `InviteOnly` is disabled; InviteOnly deployments reserve provisioning for the platform operator. An Org Owner/Admin can create a project inside the active Org. A selector for another Org the same actor administers is not present. |
| Theme / language / timezone | shell/settings | GROUP | Preferences |
| Default chat model | Settings | MOVE | Перенести в AI & Runtime preferences, чтобы убрать смешение с безопасностью аккаунта |
| Organization export | Settings + `GET /v1/orgs/{orgId}/export.zip` | KEEP / MOVE LATER | ZIP export уже реализован и проверяет активный org Owner/Admin; в будущем переместить в Organization → Data & Export |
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
| Search across project data | Полноценного пользовательского поиска не обнаружено | GAP |
| Snackbar/operation notifications | Есть общий UI notification service | KEEP как краткая обратная связь, не заменять toast-уведомлениями все события |
| Needs Attention / Inbox badge | Частичные сигналы в разных местах | GROUP в общий notification/attention read model |
| Notification center | Не обнаружен | GAP |
| Recent activity | Есть ограниченная активность на Dashboard | GAP для полноценной фильтруемой истории событий проекта |
| Localization | Есть en/ru/de/ja/zh resource infrastructure | KEEP; проверить hard-coded English на Billing/customer surfaces и длинные переводы |
| Responsive navigation | Недавняя работа добавила mobile More menu | KEEP; требуется реальная browser verification |
| Fixed page viewport / nested scroll | MainLayout, TaskDetail and responsive shell CSS | IMPLEMENTED — PR #273 merged | Fixed `100dvh` app shell, page-level scroll owner, Agent Requests and Agent Results; browser verification remains required before declaring the cross-cutting contract visually complete. |
| Scroll ownership | Не для каждого экрана явно определено, какой контейнер владеет вертикальным/горизонтальным scroll | VERIFY | Для каждой страницы зафиксировать scroll owner и проверить вложенные панели, мобильный visual viewport и клавиатуру |
| Shared loading/empty/error states | Shared components существуют | KEEP; проверить полноту применения и единообразие |
| Accessibility | Есть отдельные keyboard/focus improvements | GAP for systematic audit |
| Project context indicator | ProjectSwitcher в shell | KEEP; open PR #372 also restricts Dashboard Pulse to exact Project-scope + Reviewed goals/definition-of-done Context; NeedsReview and Repo/Path/Task sections cannot be promoted to project-wide brief. Exact-head Linux/Windows/macOS CI passed. |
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
| Live updates | `PollAsync` + `ChatEventSignal` для выбранной сессии | Отдельный `PollAsync`; пока Dock закрыт, session/parts не запрашиваются, но waiting-task attention/recovery продолжает обновляться. На `/chat` Dock скрыт, однако его скрытый цикл всё ещё делает waiting-task query; это не двойной polling одной сессии, но лишний фоновый запрос |
| Контекст | Не добавляет автоматически текущий route/task в prompt | Добавляет route label и task title в prompt; передаёт `TaskId` в запрос |
| Pipeline attention | Не показывает список ожидающих pipeline tasks | Показывает задачи, ожидающие продолжения |
| Entry point | Полноценная страница и управление историей | Глобальный FAB и компактная панель |

**Вывод:** Dock не является чистым дублем: контекст текущей страницы/задачи и waiting-pipeline attention — самостоятельные полезные сценарии. `ChatSession` и `ChatPane` общие; `OpenFullChat` открывает тот же sessionId, а не копию разговора. Однако host state/controllers остаются раздельными: model registry/preferred model, selected-session state, send/abort и polling. Dock сохраняет собственный последний выбор и не auto-selects при открытии; после Dock → `/chat` TaskId/context не передаётся, так как ссылка несёт только sessionId. Dock скрыт на `/chat` и не опрашивает session/parts, но продолжает waiting-task query в скрытом состоянии. Он не поддерживает Retry/Rename/Archive; для этих действий нужен полный Chat. Перед консолидацией нужно сохранить явный route/task context affordance и решить, нужен ли opt-out toggle, добавить parity tests на session identity/context/selection/continuation и приостановить hidden waiting-task polling на `/chat`. Follow-up verification (07.12.2026) found two additional gaps: (1) `OpenFullChat` passes only `sessionId`; `/chat` does not accept or resend the current `TaskId`, so Task context is lost for prompts after Dock → full Chat navigation; (2) Dock's `PollAsync` calls `ReloadWaitingTasks` before checking `_visible`, so it keeps querying while hidden on `/chat`. Existing tests cover Dock visibility and transient poll recovery but not task-context handoff or stopping hidden polling.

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

- **Agents / Runtime Diagnostics** читает model runtime (LlamaSwap status), показывает загруженную модель и host load, позволяет refresh/reload/unload. Это состояние model execution.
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

Нельзя просто удалять отдельные типы review из Inbox. Main proposal list показывает revision-bound proposals; NeedsReview Context drafts и Proposed Decisions/Constraints пока остаются в отдельной группе. Follow-up ветка `fix/inbox-review-visibility-2026-12-07` убирает эффект скрытого legacy-блока: показывает счётчики всех трёх дополнительных типов, раскрывает группу при наличии элементов и использует нейтральную подпись Other review items. При этом это ещё не общая хронологическая очередь: `DecisionDto` и `ConstraintDto` не содержат CreatedAt, фильтры относятся к ProposalDto, а bulk accept — только к Pending proposals. Governance actions дублируются на source screens и в Inbox; их права должны оставаться типоспецифичными.

Текущая авторизация различается намеренно: Human Project Member может approve/reject `NeedsReview` Context draft через `CanWriteAsync` при точном `ExpectedRevision`, ContentVersion и AuditEvent; Decision/Constraint governance требует `Project/Administer`. Revision-bound Decision/Constraint/Milestone proposals также требуют elevated governance. Объединять можно обзор и navigation, но не права и не сами сущности. Цель: единая Project Knowledge navigation area, единая review overview с resource-specific cards/adapters/actions; source screens остаются authoring/detail/history surfaces. Убирать дублирующие action shortcuts можно только после проверки всех route/API/MCP consumers и сохранения discoverability.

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

1. **Organization Management для клиента — IMPLEMENTED, merged PR #301; multi-Org project creation реализовано в open PR #360.** `/organization` использует actor-scoped profile/member/invite/export contracts, поддерживает Owner/Admin management, Member read при наличии разрешённого контекста и self-leave с серверской защитой последнего активного Owner. PR #360 добавляет RLS-safe выбор любой Active Org, где Human — Owner/Admin, при сохранении точной backend `Org/Administer` проверки; не раскрывает roster и не расширяет tenant scope. Exact-head Linux/Windows/macOS CI PR #360 passed; PR remains open/unmerged. Создание новой Org в invite-only Alpha остаётся operator-managed. Browser verification ещё не выполнена.
2. **Project invitation и совместная работа — project-only acceptance остаётся открытой; workstation control gaps закрыты.** **Целевой контракт:** прямой Project invite создаёт `ProjectMember` без автоматического `OrgMember`; владение workstation не требуется. **Текущий код:** `AcceptInviteHandler` всё ещё создаёт `OrgMember(Member)` для приглашённого пользователя без членства в Org. Кроме того, при совпадающем pending Org invite на тот же OrgId/email он истекает это приглашение и всё равно создаёт OrgMember с ролью Member — даже если отдельный Org invite выдавал Admin/Owner. Принимать Project invite не должно молча поглощать отдельное Org invitation. Проектное членство само по себе уже даёт доступ к Board/Backlog/Task Detail, комментариям и разрешённому workflow. Участник не обязан владеть рабочей станцией: несколько user-owned devices могут быть явно подключены к ProjectRuntime. **First-run selection закрыт PR #321:** автоматический выбор происходит только при ровно одной eligible online workstation; при нескольких требуется явный DeviceId, существующая task pin не переназначается автоматически. Отдельная явная post-pin migration остаётся открытой. **Effective-access revocation и owner detach закрыты PR #330:** при потере последнего прямого/унаследованного доступа binding отзы́вается, pending commands получают штатное failure completion, command-bound tokens отзываются, а владелец устройства может отозвать свой exact binding без общего Project Read. **Generic daemon stop/ack — NOT IMPLEMENTED; command-by-command audit 2026-12-07.** PR #369 changes customer-facing wording to say cancellation was recorded and an already-running process may continue; this fixes the false termination claim, not the protocol. PR #374 adds local EvalCheck/ReviewCheck kill-and-wait when its token is cancelled, but does not connect server cancellation to the token. Chat is the only explicit Control-lane stop command: ChatAbort cancels the active turn, awaits NativeAgentRuntime.AbortAsync/StopAll, then the daemon completes the ChatAbort command. Pipeline cancellation marks exact RunPipelineSession rows Cancelled; the next progress rejection cancels the local turn, waits for runtime abort and lets NativeCommandRunner kill/wait child processes, but the server stores Cancelled before termination and receives no separate process-exit ACK. Network loss can prevent that rejection from reaching the daemon promptly. Progress API support is limited to UpdateClient, RunPipelineSession, ChatPrompt and ApplyProposalPatch, with different semantics: only Pipeline uses state-aware rejection-to-abort; ChatPrompt renews lease and relies on ChatAbort; ApplyProposalPatch renews lease/persists activity; UpdateClient records progress only. CancelPipeline also marks matching RunReviewCheck rows Cancelled, but ReviewCheck has no progress/control stop path. PR #374 adds local EvalCheck kill/wait when its CancellationToken is cancelled (exact-head Linux/Windows/macOS passed, PR open), but server cancellation does not cancel that token. RunEvalTurn has local AbortAsync/wait/preserve-workspace on local timeout/cancellation, not a remote stop request. GitSync/GitLand/ReleasePrepare/PublishRelease and most Main-lane commands have no generic Control poll. Runtime access revocation revokes Harness tokens for Pending/Running commands but cancels only Pending rows; PR #370 explicitly revokes exact Pipeline tokens (exact-head Linux/Windows/macOS passed, PR open), which remains credential invalidation, not process stop. CommandRecovery uses lease + daemon instance/heartbeat or a 30-minute long-stale grace; it re-queues idempotent commands once or fails at-most-once commands, but does not prove child-process exit. CompleteCommandHandler rejects late completion after terminal cancellation. Required protocol: exact CommandId+Generation StopRequested → Control-lane abort → wait for runtime/process exit → StopAcknowledged; otherwise persist StopUnconfirmed/Unknown and preserve local worktrees/files. Do not equate Cancelled/token revocation/lease expiry with termination. See the 2026-12-07 stop/ack audit.
3. **Org Member без ProjectMember — базовое разграничение подтверждено; invite creation side-effect остаётся.** Обычный Org Member не наследует доступ к проектам и задачам. Не выдавать ему общий Org-only tenant context и не открывать project list/metadata/tasks/runtime/billing. Узкий read собственного Org membership допустим только через точный endpoint. Project-only access должен создавать только ProjectMember; текущий AcceptInviteHandler нарушает этот контракт, создавая OrgMember.Member при принятии Project invite пользователем без членства в Org и поглощая совпадающий Org invite. См. P1 #2 и seat-accounting dependency.
4. **Удаление проекта — 30-day soft-delete lifecycle NOT IMPLEMENTED; interim physical-delete guards are in open PR #366.** The approved contract is to remove a project from the active Beacon workspace for 30 calendar days, allow restore of its Beacon data, then purge server-side; never delete local folders/worktrees or send workstation cleanup commands. The current main branch still has a physical-delete handler using Project/Administer and does not provide lifecycle/restore. PR #366 narrows that legacy path to the owning Org Owner/System Admin, rebinds the exact target project and blocks pending/running commands, active work and cross-project Repo Context references; it is interim containment, not soft-delete. On current head `b79996d1`, Linux and Windows passed; the macOS job was cancelled and has been re-queued. The actual lifecycle still needs Project lifecycle fields, active/deleted EF + PostgreSQL RLS filtering across Project and child tables, token/invite suspension and a defined command stop/ack policy before purge. Release history must remain recoverable during the 30-day window.
5. **Personal workspace, B2C self-service and Team seat accounting — P1 NOT IMPLEMENTED; current Alpha billing foundation is Org-only.** `Org` is the sole workspace container and has no Personal/Team type or User-owned payer relation. Entitlements, OrganizationSubscriptions, invoices and ledger are OrgId-scoped; the payment-method store contract is also OrgId-keyed. Customer `/billing` is read-only manual invoices. The operator plan catalog, manual invoice lifecycle and atomic Alpha→Production ManualInvoice conversion are implemented, but no provider adapter/resolver is registered, no payment-reference store implementation exists, and checkout/portal/webhook/funds verification/reconciliation are not shipped; prices/provider/licensing units remain undecided. Current `members` usage counts OrgMembers plus pending OrgInvites only. ProjectInvite creation does not reserve a seat; redemption rechecks capacity for non-OrgMembers but creates OrgMember.Member and may expire a matching OrgInvite (including a higher-role invite); direct AddProjectMemberHandler creates ProjectMember without the capacity check, so this path can bypass the limit. The approved target is Personal/Team over a shared workspace model with subscription/entitlements on workspace and payer/payment method on User; one atomic, deduplicated reservation across OrgMember, ProjectMember and pending Org/Project invites; acceptance converts only the exact reservation. Project-only acceptance must not create OrgMember or consume an OrgInvite. Preserve the current invite-only Alpha until self-service is deliberately implemented.
6. **Project-wide search — NOT IMPLEMENTED; v1 contract defined by the 2026-12-06 audit.** Current Ctrl+K CommandPalette filters only static navigation ShellCommands; CodeIndex search_code searches local workspace files, not project records. Extend Ctrl+K with a project-scoped results mode across Task (Title/Description/ReviewNotes), Context (Title/BodyMarkdown), Decision (Title/Context/DecisionBody/Consequences), Release (Name/Description/TargetVersion, only when enabled) and Report (Title/BodyMarkdown). Enforce each source's existing read permission independently; show NeedsReview Context only to Human reviewers; Reports remain Human/ReportRead-only and Releases follow the feature gate. Return bounded snippets and direct targets, not full text. Deterministic literal substring matching, title-first ranking and a bounded result cap are sufficient; no RAG/embeddings/indexing store for v1. Exclude comments, attachments, Workspace, proposals, Agent Results and source-code files until their provenance/retention/access contracts are separately resolved. Validate query plans before adding full-text/trigram indexes.
7. **Unified Notifications / Attention — NOT IMPLEMENTED; verified 2026-12-06.** UiNotificationService is transient Snackbar feedback only. MainLayout has an Inbox-only count badge plus separate live-Pipeline and workstation-status affordances; there is no persisted per-user notification model, read/dismiss state or unified feed. v1 target: persist per-user, idempotent references to authoritative source records for action-required Pipeline, proposal/review, runtime/command and delivery events; route into the existing Inbox/Task/Workstation/Roadmap surfaces, rechecking source authorization. Keep Inbox as the review action surface and Snackbar as immediate operation feedback. Do not expose AuditEvents as customer notifications. Define recipient rules, dedupe/collapse, expiry/retention, read-vs-dismiss and refresh/delivery before implementing schema.
8. **Readiness checklist — NOT IMPLEMENTED as a unified view; existing inputs are distributed.** Workstations shows enrollment/heartbeat/Probe and workstation default roots; Project Settings shows project-specific ProjectRuntime attachment; Agents shows Agent Template/mode, model registry, Solo/Planner/Actor/Review bindings, execution profiles and runtime diagnostics; Provider Connections exposes only secret-presence metadata; Project MCP settings, workstation AllowProjectMcpServers consent and profile tool grants remain separate. Implement an optional, non-blocking current-project checklist reusing these sources and deep links. Distinguish configuration presence from verified runtime success: HasApiKey is not proof a provider works, and a test prompt should be counted Ready only after a real successful run. Never expose LocalRoot/secrets or block normal app access. Define per-user vs shared-project state and invalidation on source changes before persisting checklist results.
9. **Delivery overview — NOT IMPLEMENTED as a unified project read model; per-task typed evidence is implemented in overlapping open PRs #358/#388.** PR #388 is the superset: it includes the typed `RemoteLandingProofDto`/external PR block from #358 and adds a safe latest `ReviewRunProofDto` to `PipelineStateDto` (status/reviewer/timestamps/checked source+tree SHA/base and proof flags; no artifact/transcript, actor/device ID or command hash). Both exact-head CI matrices passed Linux/Windows/macOS; do not merge both overlapping diffs. Prefer #388 alone, then close #358 as superseded. PR #387 is independent and preserves human/agent ReviewNotes during external merge reconciliation, versioning only a generated fallback; its exact-head CI also passed all three platforms. All three remain open/unmerged. These per-task changes still do not provide persisted live PR/review/check snapshots or observed-at freshness. The verified ReleasePrepare `BuildSnapshotAsync` schemaVersion 1 captures the exact task/milestone content and revisions but does not bind each task's ReviewRun/LandingAttempt/RemoteLandingProof IDs, PR number or merge SHA. A candidate branch SHA alone does not establish per-task contribution. Before claiming task delivery in a release, version an immutable per-task evidence manifest with the captured task revisions, delivery route, ReviewRun/source SHA, LandingAttempt and/or RemoteLandingProof/PR/merge SHA, evidence time, and target-branch/commit-ancestry validation against CandidateSha. Task→Release is one optional TaskItem.MilestoneId → Milestone.ReleaseId; Hotfix has a separate HotfixSourceReleaseId. Tasks without either explicit link remain Unassigned. Even after the per-task PRs merge, the project-level read-only Task→branch→review→(GitLand or external PR)→Candidate→tag/deployed SHA view remains absent. Roadmap separately shows ReleasePrepare PR, Candidate/Verify/Publish, tag and deployment workflow/version/SHA. Build a read-only project view preserving exact head/base SHA and observed-at freshness; distinguish Unknown/Unavailable/Stale/mismatched evidence from Passed/Verified. Link to Task Detail, Roadmap and GitHub; do not add another merge, Execute or Publish path.
10. **Ясность task communication — каналы разделены; attribution/history gaps подтверждены.** PR #341 implements safe `You`/`Participant` comment labels and local timestamps with a two-user privacy test; exact-head Linux/Windows/macOS CI passed, but the PR remains open/unmerged. The current comment API remains append-only; edit/delete are not implemented. Review Notes is one task-level field with ContentRevision and ContentVersion history/restore. Task Workspace replace overwrites text; cross-author append is allowed while Author* remains the section creator, and prior text is not recoverable. Agent Results is a derived view from immutable `report/*` and review verdicts; Proposals and Attachments remain distinct. Do not combine these entities into a common timeline without a retention/access/provenance contract.

**Закрытые P1, не возвращать в открытый backlog:**

- **Project hierarchy UX — PR #285 и #286:** project switcher показывает проекты, доступные через inherited Org Owner/Admin scope; wizard позволяет создать проект в текущей организации. Создание новой Org остаётся отдельным сценарием.
- **Project/Org Owner invite policy и roster access — PR #289:** Owner grants проверяются при выдаче и redemption; roster и member Login/Email доступны только Project/Org Owner/Admin.
- **Label taxonomy authorization — PR #294:** Application checks защищают Create/Update/Delete/AddPath; Members сохраняют read/match, write-контролы скрыты.
- **Project member role management — merged PR #306:** отдельный `PUT /v1/projects/{projectId}/members/{userId}/role` и role selector в Members panel; Member/Admin transitions требуют Project/Administer, переходы to/from Owner — Project/Org Owner или system admin. Последнего активного Owner нельзя понизить.
- **Task Agent Requests, Agent Results и fixed viewport — merged PR #273:** Agent Requests/Results, actor-aware workspace reads и фиксированный viewport реализованы; остаётся browser verification.

### P2 — расширение после консолидации

- **Фильтруемая история активности проекта — NOT IMPLEMENTED for customers.** `/v1/admin/audit` is an operator-only Control Plane reader (`AuditRead`/`AuditExport`) over an append-only security ledger; it includes IP/User-Agent/TraceId and allowlisted internal metadata and has no customer retention/purge contract. Producers cover selected identity/governance/policy/runtime/release operations, not ordinary Task create/update/status/sub-stage/dependency/step changes, TaskComment or most Workspace writes. PipelineActivityPanel is one session's latest mutable ActivityJson; Content History is per-target; neither is a project stream. Dashboard Recent Activity is only Recent Tasks using `CompletedAt ?? CreatedAt`; there is no Task UpdatedAt, so edits/in-progress Pipeline work do not update recency and reopening can clear CompletedAt. PR #363 renames/labels these known dates but does not create activity history. A customer feed needs its own Project/Read-scoped event projection, exact target authorization, safe actor/type/date/category filters, bounded cursor pagination and explicit retention/deletion policy. Use only curated metadata pointers (ContentVersion, Comment, Attachment, selected governance events); no content bodies, prompts, diffs, tool payloads, IP/User-Agent/TraceId or secret metadata. Workspace/ReviewVerdict attribution gaps must be fixed before claiming complete coverage.
- **Отчёты Pipeline success/failure/retries — PARTIAL RAW TELEMETRY, NOT IMPLEMENTED project-wide.** Task Detail shows per-task PipelineSession status/failure/activity. PipelineSession itself has no typed PromptTokens/CompletionTokens/Cost/ContextLimit/GenerationSeconds. Important existing raw data: successful `RunPipelineSession` completions include `promptTokens`, `completionTokens` and `assistantMessages` in `WorkstationCommand.ResultJson`; `PipelineSessionCompletion` currently consumes the external session id/commit SHA but does not materialize those usage values into a typed analytics model/DTO. Failed/interrupted turns may have no complete usage snapshot; the opaque latest `ActivityJson` is not a normalized usage contract. Cost, context limit and generation seconds are not supplied in that command result. `Closed` is used both when an Actor reports a result/normal session completion and when sessions are closed by approval, ForceClose or cancellation/recovery; it is not a reliable terminal outcome. `RetryPipelineSessionHandler` creates a new PipelineSession row with no `RetryOfSessionId`/AttemptNumber. `WorkstationCommand.Attempts` counts lease re-queues of the same command, not semantic Pipeline-session retries. `Subtask.ReopenCount` is a review-reopen counter, not a technical retry count. ChatSession has usage telemetry and EvalRun has evaluation telemetry, but neither is ordinary Pipeline usage. Next step: define normalized per-attempt outcome/retry lineage and a provenance-aware usage projection from successful command results; add project aggregates/filters/drill-down only after retention and missing-data semantics are defined. Keep missing usage unknown, not zero.
- **Модельная аналитика — PARTIAL SOURCE DATA, NO PROJECT AGGREGATE.** ChatSession stores prompt/completion tokens, assistant-message count, cost, context limit and generation seconds; EvalRun stores tokens/turns/pass/fail for eval comparisons. PipelineSession has no typed usage fields, although successful `RunPipelineSession` command results retain prompt/completion tokens and assistant-message count in WorkstationCommand.ResultJson. Treat that as raw per-command evidence until normalized with source/attempt identity; do not infer missing cost/context/time or backfill zeroes. Keep Chat, Eval and Pipeline usage distinct until common definitions and provenance exist.
- **Аналитика Delivery/Milestones — milestone history EXISTS; Task state history is NOT IMPLEMENTED.** Milestone Close/Reopen already calls `ContentWriter.SaveAsync`; immutable ContentVersion stores the actor/time, `ClosedAt`, revision and linked TaskIds, and Roadmap renders/restores this history. Do not duplicate milestone events. Task has only current Status, CompletedAt and StateRevision: `ChangeTaskStatusHandler` updates the row; `FinishWorkHandler` optionally emits a generic `work.finished` AuditEvent/comment but does not record previous/new status; pipeline verdict/close/cancel/restart paths also update the current Task row without a status-transition record. `ContentWriter` snapshots Task Description/ReviewNotes only, not Status. `CompletedAt` is overwritten on a new Done cycle and cleared by Done→InProgress, ResetToTodo, CancelPipeline and ResetPipeline, so previous completion cycles/cycle time cannot be reconstructed. Saved Reports are point-in-time snapshots, not transition telemetry. Add an immutable TaskStateTransition per successful change (from/to status, actor, UTC timestamp, reason/source workflow, task/project ids, and idempotency/concurrency link); define pipeline close/reopen/cancel/restart semantics and retention first. Then build read-only milestone/task throughput and Delivery trends with Unknown/Partial for pre-history data. Reuse existing milestone ContentVersions; do not duplicate them or add another execution surface.
- **Provider/MCP readiness — NOT IMPLEMENTED; ownership guard is now in open PRs.** Provider Connections remains user-owned List/Save/Delete with safe `HasApiKey`; no Test/Verify/last-tested state. `AgentProviderConnection` is keyed by UserId, and the device-only endpoint returns that user's credentials to any non-revoked enrolled device belonging to the same user; this is user-level credential sharing across the user's own devices, not cross-user sharing. Provider adapters test only during real streaming generation and sanitize remote error bodies.
  - **Pipeline model/runtime owner mismatch:** PR #389 (`Guard Pipeline model backend against mismatched workstation owner`) adds fail-closed checks before the initial Planner task pin and on every later Planner/Actor/Review session launch. `LocalModelBackend.UserId` must equal the selected ProjectRuntime device owner; mismatches do not queue the RunPipelineSession command. Actor mismatch also fails the subtask, emits a safe system report and cancels pending subtask commands. The first exact-head CI attempt exposed duplicate spawner calls on repeated Start and fixtures that accidentally used mismatched owners; the branch now moves the task transition precheck before SpawnAsync and aligns positive fixtures to same-owner/multiple-device scenarios. Current exact-head Linux/Windows/macOS CI is still running; do not mark merged/closed yet. Same-owner runtime selection remains supported. No credential copying or implicit backend sharing is introduced.
  - **Interactive Chat runtime selection:** PR #393 fixes a related but distinct case. CreateChatSessionHandler previously selected the oldest ProjectRuntime even if its device belonged to another ProjectMember. EnqueueCommandHandler correctly refuses commands where Device.UserId differs from the request user, and SendChatPromptHandler enforces the same owner equality; therefore the bug was a misleading Device-not-found failure even when the caller had their own online workstation attached. The PR selects only the caller's own non-revoked online runtime and displays an actionable setup message when a project has only other members' runtimes. Exact-head CI is running; credentials remain private to the device owner.
  - **Remaining gap:** neither preflight UI nor a dedicated readiness status yet exposes a safe `Model backend belongs to a different workstation owner` explanation before the user presses Start. Add a non-secret preflight/readiness reason after PR #389 passes CI. Do not copy keys or treat a saved provider connection as a verified model connection.
  - Project MCP remains Project-encrypted configuration; secrets enter a short-lived harness token only for an active device-bound command/runtime. Chat MCP secrets require matching heartbeat-reported local fingerprint + workstation master switch; Actor additionally requires exact subtask tool grants and pinned device. Stdio startup performs initialize/initialized/tools/list; Streamable HTTP tools/list with legacy initialize fallback, never tools/call for startup. No persisted per-device/provider or per-project-server/device health/last-tested status exists. Add explicit opt-in tests on the selected owner device: bounded no-context provider completion (warn about billable tokens), MCP protocol initialize/tools/list only under the exact live consent/approval gates. Persist sanitized result/category/tested-at + device/config fingerprint; never store keys, headers, raw bodies, prompts or tool results. Keep transport health separate from Effective MCP permission and readiness non-blocking.
- **Chat session visibility / ownership — CONTRACT UNRESOLVED.** `ChatSession` stores ProjectId + DeviceId but no creator/OwnerUserId. List/Get/Parts/Rename/Archive handlers accept a UserId in their requests but do not use it to authorize the session; under the current ProjectId query filter, any project member can see, rename and archive every non-archived project Chat session. `SendChatPromptHandler` is different: it requires the session Device.UserId to equal the requesting user. Thus transcript visibility/mutation is project-wide while prompt sending is device-owner-only. Decide explicitly whether Chat is a shared project conversation (and define who may send/rename/archive on a device-owned session) or private per-user sessions. Do not silently add an OwnerUserId filter or broaden sending before product policy is approved. If private is chosen, persist creator identity (historical ownership can be backfilled from Device.UserId), enforce it consistently across list/get/parts/rename/archive/send and add cross-member privacy tests; if shared, define a safe author/device ownership model and explicit device-owner execution consent.
- Улучшение customer billing experience после определения коммерческой модели.

### Отдельные backend/commercial workstreams

Не включать в UI IA refactor, но держать в продуктовом backlog:
- payment provider adapters, checkout/portal, verified webhooks, fund verification, refunds and reconciliation;
- server-generated invoice artifact/email delivery and jurisdiction-specific invoice requirements;
- additional product feature gates and usage counters;
- individual data-subject export, deletion/erasure, retention/purge and correction reporting;
- Kubernetes-native logs and live production operational verification;
- attachment deletion contract, antivirus/quarantine, expiry/retention and deduplication.

## 8. План реализации по этапам

Этапы независимы настолько, насколько это возможно. Каждый этап должен поставляться малыми PR, с тестами и явной фиксацией изменённых пользовательских сценариев.

### 6.9 Project creation and inherited project discovery

Current implementation has two different authorization/discovery paths:

- `CurrentProjectLookup.ForUserAsync` correctly resolves a requested project either through direct `ProjectMember` or inherited `OrgMember` Owner/Admin membership for that project's Org. It also permits organization-only scope before a managed project is selected.
- Merged PR #285 aligned `ListMyProjectsHandler` with `CurrentProjectLookup` and `ListProjectsHandler`: it includes direct ProjectMember projects plus projects in organizations where the actor is Owner/Admin, while excluding projects in unrelated organizations and keeping ordinary Org Members limited to direct membership.
- `/projects/new` multi-organization selection is implemented in open PR #360: a Human can choose any active Org where their own `OrgMember.Role` is Owner/Admin. `ListManagedOrganizationsForProjectHandler` reads only the caller's own memberships through the narrow `app.tenant_user_id` SELECT policy; it returns safe `Id/Name/Role`, and `CreateProjectHandler` rechecks the selected target Org. No all-Org/member directory or general Org-only tenant context is introduced.
- New-Org creation remains a separate explicit choice and is unavailable under InviteOnly. This is enforced by `CreateOrgHandler` itself (`LocalAuthOptions.InviteOnly`), not just the UI; Application regression test `CreateOrg_InviteOnlyPolicy_IsEnforcedOutsideTheApiEndpoint` proves direct handler invocation is denied with no Org or Owner row created. In deployed invite-only Alpha, Org provisioning is operator-managed; existing active Org project creation is still available to its Owner/Admins.

This is a user-facing hierarchy gap, not a reason to weaken membership checks. The target UX should distinguish **Create a new organization** from **Create a project in an existing organization**, list inherited managed projects only after exact Org Owner/Admin checks, and keep ordinary Org Members limited to projects where they have explicit membership. Tests must cover multiple organizations, mixed direct/inherited roles, inactive lifecycle and project switching.

PR #285 merged the read-model correction: `ListMyProjectsHandler` mirrors the existing `ListProjectsHandler` predicate (direct project membership OR exact Org Owner/Admin membership for that project's Org). Regression tests cover Org Owner, Org Admin, exclusion of unrelated organization projects, and an ordinary Org Member without project membership. Exact-head CI passed before merge.

### 6.8 Account Settings

`/settings` is smaller than Project Settings, but it combines different scopes in one vertical page:

- Account/security: password change and authenticator setup/disable.
- User preferences: theme and timezone.
- AI preference: default chat model.
- Organization-level data operation: ZIP export.

Keep password/TOTP in Account & Security; keep theme/timezone in Preferences; move the default chat model to AI & Runtime preferences; expose organization export from Organization → Data & Export (the current Settings link may remain during transition). Do not merge provider credentials from `/settings/connections` into personal account security, and do not duplicate the separate Agents/Workstations routes.

### Phase 0 — Baseline and contract cleanup

- [x] Сверить main и зафиксировать этот audit plan.
- [ ] Завершить route-by-route сверку customer/control pages и permissions; базовая role/scope модель и representative UI/backend checks уже описаны в §6.4, но полный маршрутный inventory ещё не закрыт.
- [x] Обновить authoritative feature index (features.md) по фактическим функциям продукта.
- [x] Исправить устаревшие runtime и workstation-command statements в mcp-host.md и SECURITY.md.
- [x] Обновить README navigation groups и назначение Command Palette / ChatDock.
- [x] Добавить reconciliation note в UI roadmap и обновить authoritative UI Migration Specification.
- [x] Пометить November Import roadmap как historical snapshot.
- [x] Исправить описание хранимых provider secrets в .env.example и deploy/README.md.
- [ ] Зафиксировать screenshots baseline desktop/tablet/mobile до дальнейших визуальных изменений.

Критерий выхода: документы описывают фактическое поведение main и не противоречат друг другу по runtime, navigation, SaaS boundaries и pipeline.

### Phase 1 — Navigation and screen decomposition

- [x] Уточнить основной shell: target is Workspace, Project Knowledge, Delivery, AI & Runtime, Administration. Implemented in open PR #356 (not yet in main) for desktop drawer, mobile More and Command Palette; mobile bottom bar keeps Overview/Tasks/Inbox/Chat pinned, so Inbox is not duplicated in More. Navigation-only; routes and permissions remain unchanged.
- [x] Разделить Settings concerns: /settings already has Preferences (theme/timezone), Account & Security (password/TOTP), AI/Chat defaults and a role-conditional Organization Data Export tab. Provider credentials remain a separate user-owned /settings/connections route; Agents/Workstations retain their own User/Project/Device scopes.
- [ ] Сохранить role-conditional visibility и все действующие deep links during shell regrouping; current Pipeline, Organization, Billing and Organization Data Export visibility is conditional, but full desktop/mobile browser verification is still outstanding.
- [x] Завершить и влить grouped tabs Project Settings (merged PR #300); сохранить прежний `/project/settings` route и проверить browser behavior без дополнительных routes.
- [x] Слить permission-affordance PR #281 и governance-action PR #282 после exact-head CI. Browser checks Member/Owner views и locales остаются в Phase 7.
- [x] Сохранить существующий `/project/settings` route; новый backend/API route не добавлялся.
- [x] Сверить Agents UI по user/project/workstation scope: текущие nested tabs уже разделяют scopes; новые уровни навигации не нужны.
- [ ] При необходимости выделять крупные панели Agents/Workstations в компоненты без изменения пользовательской IA и контрактов.
- [x] Подтвердить текущую Workstations IA: settings, Probe, Daemon Updates, Commands уже разделены tabs; дополнительная навигационная декомпозиция не требуется.
- [ ] Выносить крупные Workstations panels в отдельные компоненты только при изменении/расширении поведения.
- [x] Подтвердить, что Settings concerns уже разделены внутри /settings; не создавать отдельные routes без дополнительной причины.
- [ ] Не менять authorization contracts и persistence в рамках чистой UI decomposition.

Критерий выхода: ни одна существующая функция не потеряна, каждый экран имеет одного владельца scope и понятный primary job.

### Phase 2 — Chat consolidation

- [x] Описать parity matrix /chat vs ChatDock (код проверен 04.12.2026).
- [ ] Ограничить Dock quick-access сценарием после parity tests и извлечения общего controller/state.
- [ ] Сохранить session identity при Dock → `/chat` handoff и явно сохранить/повторно авторизовать текущий Task context; `sessionId` alone is not sufficient.
- [ ] Не потерять abort, retry, pending forms, Plan/Act, reasoning effort, tool outputs и usage в полном Chat.
- [ ] Extract one shared Chat controller/state owner; `ChatPane` alone is only presentation and does not consolidate host polling/send/session state.
- [ ] Stop Dock waiting-task polling while Dock is hidden (including on `/chat`); refresh the waiting badge when the Dock becomes available again.
- [ ] Add regression tests for TaskId propagation and handoff, same-session continuation, abort/forms/tool output, and no Dock background polling while hidden.
- [ ] Проверить mobile Chat, visual viewport и экранную клавиатуру.

Критерий выхода: один полный Chat workflow; Dock не является вторым полным приложением.

### Phase 3 — Project Knowledge and review consolidation

- [x] Сгруппировать Context, Decisions, Constraints и Inbox в одну Project Knowledge navigation area; desktop/More/Command Palette grouping is implemented by open PR #356 (not yet merged to main). Constraints remain inside Context; Inbox remains a separately navigable review surface.
- [x] Оставить разные типы ресурсов и их права: Context draft review is member-reviewable with exact expected revision; Decision/Constraint governance is Owner/Admin-only.
- [ ] Завершить единый chronological review overview. Interim visibility + source-correct timestamps are implemented in open PR #367: counts and auto-expansion of Other review items; Context uses UpdatedAt and Decision/Constraint DTOs expose their immutable CreatedAt. Exact-head Linux/Windows/macOS CI passed. PR #368 is closed unmerged as superseded by #367. Context drafts and Proposed Decisions/Constraints remain separate from revision-bound proposals; no shared cross-type queue, status/type filters or common paging exist yet. A true chronology still requires one exact-project authorized queue query: Proposal has CreatedAt/author fields, Context has UpdatedAt/updater, Decision/Constraint CreatedAt plus latest change/actor from ContentVersion (At/ChangedByType/Id). Add normalized kind/status, CreatedAt/LastChangedAt, revision and safe actor label; query latest ContentVersion by exact ProjectId + TargetKind + TargetId; deterministic timestamp/kind/id ordering; common type/status filters and actor filters only where attribution exists. Keep per-resource ExpectedRevision/actions and permission gates; bulk acceptance remains limited to compatible Pending proposals.
- [x] Сохранить diff, revision checks, conflict state, restore и audit semantics for current per-type workflows; maintain them during consolidation.
- [ ] Убрать дублирующие entry points только после проверки их consumers и MCP/API use; source-screen actions remain in place today.

Критерий выхода: человек видит всё требующее review в одном месте, но принимает каждое изменение в соответствии с исходным доменным контрактом.

### Phase 4 — Delivery visibility

- [ ] Уточнить navigation между Roadmap, Version Policy, Git policies и task delivery.
- [ ] Определить read model для task/branch/PR/checks/GitLand/release.
- [ ] Сделать read-only delivery overview без второго executor.
- [ ] Сохранить pinned review base, server authorization и GitLand rollback semantics.
- [ ] Проверить hotfix и forward-port как сквозной сценарий.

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

Критерий выхода: клиентский администратор управляет организацией и её проектной иерархией без обращения к оператору для обычных операций, но не получает platform-operator capabilities.

### Phase 6 — Search, Notifications and onboarding

- [ ] Спроектировать единый поиск с проверкой tenant/project authorization на сервере.
- [ ] Спроектировать общий attention/notification feed с ссылками на исходные workflows.
- [ ] Разделить transient toast, actionable notification и audit event.
- [ ] Добавить readiness checklist без блокирования обычной работы.
- [ ] Не использовать LLM для детерминированного поиска, прав доступа или статусов операций.

Критерий выхода: поиск и уведомления ведут пользователя к исходным ресурсам, не копируют их данные и не обходят их authorization.

### Phase 7 — Verification and documentation closure

- [ ] Desktop/tablet/mobile visual verification.
- [ ] Keyboard and screen-reader review основных flows.
- [ ] Проверка длинных переводов на всех пяти locale.
- [ ] Проверка empty/loading/error/queued/running/waiting/success/failed/offline states.
- [ ] Проверка маршрутов и прав для Org Owner/Admin/Member, Project Owner/Admin/Member и operator roles.
- [ ] Проверка UI/API/MCP parity для изменённых функций.
- [ ] Обновить feature index, README, design doc, UI spec и соответствующие contract docs.
- [ ] Архивировать только действительно заменённые планы; не удалять исторические решения и принятые ADR.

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

## 11. Проверенные документальные расхождения

Следующие документы требуют целевого обновления после проверки конкретных контрактов:

| Документ | Обнаруженное расхождение | Действие |
|---|---|---|
| README.md | Drawer groups не отражают актуальные Planning/Connections/Inbox/Backlog и mobile More navigation | Обновить после утверждения новой IA |
| dotnet project docs/mcp-host.md | Упоминает OpenCodeAgentRuntime и запуск opencode serve, несмотря на фактический NativeAgentRuntime | Исправить как фактический drift в Phase 0 |
| SECURITY.md | Таблица workstation всё ещё описывает OpenCode config | Исправить в Phase 0 |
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
- Точный состав actionable events и их retention — Phase 6.
- Search index/filters, объемы данных и авторизация на запрос — Phase 6.
- Возможность безопасного переиспользования session state между Dock и /chat — Phase 2.
- Фактическая parity ролей и настроек между Agents и Workstations — Phase 1.

До выполнения этих проверок новые UI не должны предполагать наличие неподтверждённых backend операций.


## 2026-12-04 — Model backend and workstation proxy permissions

- [x] Reconcile Model Backends current-behavior inventory and proxy privacy boundary: personal backend/template configuration is user-owned; project role binding is Project/Administer; proxy status/control use only an explicitly attached ProjectRuntime (PR #365; exact-head Linux/Windows/macOS CI passed). No fallback to a member's private workstation remains.
- [ ] Complete PR #375, which adds a separate Runtime Diagnostics target selector and passes exact `DeviceId` through status/Reload/Unload. It auto-selects only a single online attached runtime; multiple candidates require user selection; the proxy verifies exact ProjectRuntime binding and fails closed for ambiguous, offline or unattached targets. Keep open until exact-head Linux/Windows/macOS CI passes and PR #375 is merged; preserve ProjectRuntime consent and project mutation serialization.
- [ ] Design/implement explicit post-pin task worktree migration. `PipelineDeviceId` is immutable and the local `beacon/task/{taskId}` branch + `.beacon.json` + Git objects live on the source workstation; WIP commits are local and not guaranteed to exist on origin. Migration must stop/fence source commands, transfer and verify a clean bounded Git bundle + metadata to a second project-attached native runtime, run destination provider/model/MCP readiness checks without copying device credentials, and only then CAS the task pin with a generation token. Retain the source as rollback until destination acceptance. Never implement this as a bare `PipelineDeviceId` update.
- [x] Align proxy reload/unload with the target matrix: Human Project/Org Owner/Admin only at both Application handler and Agents UI.
- [x] Ensure a request project id cannot differ from the resolved tenant project.
- [x] Add regression coverage for Member denial, Owner success, wrong-scope denial and unavailable supervisor behavior.
- [ ] Decide whether personal model backend/template configuration should remain account-owned or move to the target matrix's Project/Org Owner/Admin boundary; no behavior change made pending product-contract confirmation.


## 2026-12-04 — Pipeline review verdict authorization

- [x] Restrict Human Approve/ReopenSubtask verdicts to Project/Organization Owner/Admin.
- [x] Restrict machine verdicts to task/session-pinned `PipelineRole.Review` tokens; general SessionDrive tokens cannot submit verdicts.
- [x] Repeat authorization before and inside the pipeline/release mutation coordinator.
- [x] Hide Approve/Reopen UI actions from ordinary Project Members and guard dialog entry.
- [x] Add regression coverage for Member denial, generic token denial, scoped Review token success and Project Owner success.
- [ ] Define and persist an explicit human reviewer assignment contract before granting approval rights to non-admin Members.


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

