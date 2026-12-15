# ProjectBeacon — блокеры разработки и оставшиеся работы по аудиту

**Срез:** 14 декабря 2026  
**Проверенная база:** `main` — `438eab14d9e1573a42cbfb57c2b9eeb30569c698`  
**Основной план:** [product-functionality-audit-and-reorganization-plan-2026-12-04.md](product-functionality-audit-and-reorganization-plan-2026-12-04.md)  
**Журнал:** [product-functionality-audit-journal.md](product-functionality-audit-journal.md)  
**Маршрутная матрица:** [customer-control-page-route-matrix-2026-12-13.md](customer-control-page-route-matrix-2026-12-13.md)

Документ фиксирует, что именно мешает закрыть аудит и какие работы ещё необходимы. Это не новый roadmap реализации продукта и не разрешение менять открытые продуктовые контракты.

**Обновление 14 декабря 2026 (после исходного среза):** PR #541–#545 и #547 смержены в `main` (head `bd40f5eb`). Пагинационные тесты PR #546 исправлены; ветка перебазирована на актуальный `main`, exact-head CI перезапущен. Разделы ниже сохранены как исходный срез; актуальный статус указан в скобках.

---

## 1. Итоговое состояние

Формальный чек-лист основного плана: **54 из 71 пунктов закрыты — 76%**. Это арифметика актуального файла плана, а не оценка объёма оставшегося кода.

Важные оговорки:

- Сам план последний раз сверен с реализацией 9 декабря. Журнал содержит более поздние записи, но PR #541–#547 пока не влиты. Поэтому их нельзя считать выполненными пунктами основного чек-листа. *(Обновление: #541–#545 и #547 смержены 14 декабря; пересчёт чек-листа основного плана всё ещё требует отдельной сверки.)*
- Все семь PR остаются открытыми. Шесть имеют зелёный CI на указанных ниже SHA; у PR #546 CI красный из-за двух регрессионных тестов пагинации. *(Обновление: #541–#545 и #547 смержены; в PR #546 исправлены обе пагинационные ошибки, exact-head CI перезапускается.)*
- Phase 3 (Project Knowledge) и Phase 4 (Delivery visibility) в основном завершены по функциональным контрактам. Их полное визуальное и эксплуатационное подтверждение относится к Phase 7 и отдельной операционной приёмке.
- Реализация .NET 10 завершена в PR #400. Это не означает, что завершена эксплуатационная приёмка .NET 10 на staging/production.
- Успешный CI не заменяет проверку реального устройства, production/staging smoke, screen-reader/accessibility review или проверку всех пользовательских ролей в браузере.

### Что уже сделано и не должно повторно попадать в backlog

- Shell-навигация сгруппирована по Workspace, Project Knowledge, Delivery, AI & Runtime и Administration.
- Account/Security, Preferences и AI/Chat defaults разведены; Project Settings организованы по вкладкам; Organization UI построен поверх существующих actor-scoped API.
- ChatDock ограничен quick access, общий `ChatSessionPollController` используется Chat и Dock.
- Context, Decisions, Constraints и Proposal Inbox сгруппированы, но доменные типы и права сохранены.
- Read-only `/delivery` показывает связь Task → ReviewRun → LandingAttempt/RemoteLandingProof → Release Candidate; отдельный executor не добавлялся.
- Организационное членство, Project invitations и общий seat accounting имеют независимые consent-границы.
- Project-wide deterministic search реализован в PR #411; поиск не зависит от LLM, embeddings или filesystem scan.
- .NET 10 LTS target реализован в PR #400.
- Customer/Control Plane route inventory создан: 39 Razor page files, 40 route templates, 9 anonymous entry points, 22 authenticated customer routes и 9 Control Plane routes.

---

## 2. Что непосредственно блокирует дальнейшую работу

### 2.1. CI-блокер: Proposal Inbox pagination — PR #546 *(исправлено, ожидается CI)*

[PR #546](https://github.com/vitalyKl/ProjectBeacon/pull/546) — текущий единственный красный CI среди рассматриваемых PR.

Проверенный head: `f377996be6b71b03890eb6995f6479d98cb4b9a8`  
Workflow run: [49317147765](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49317147765)

Chat Playwright завершился успешно. Application test job завершился ошибкой на Linux, Windows и macOS. В логах повторялись две ошибки:

1. `ListProposals_ReturnsDeterministicOffsetPagesWithoutMissingRows`: ожидалось 101 уникальное Proposal ID, фактически получилось 97.
2. `ListProposals_UsesStableCursorAcrossTimestampTies`: третья страница должна содержать одну запись, но запрос возвращает 50 записей.

**Обновление 14 декабря 2026:** причины установлены и исправлены (commit `fix(inbox): order before offset skip and compare Guid keyset directly`):

1. Offset-пагинация: `Skip` применялся до `OrderByDescending`, и EF Core транслирует такой `Skip` в неупорядоченный `LIMIT/OFFSET` подзапрос — страницы перекрывались и теряли строки. Теперь сортировка строится первой, а `Skip`/`Take` применяются к ней (`ORDER BY ... LIMIT/OFFSET`).
2. Cursor-пагинация: keyset-предикат сравнивал текст `Id.ToString()` с представлением GUID в хранилище. EF Core SQLite хранит `Guid` как TEXT в верхнем регистре, а параметр курсора приходит в нижнем регистре из .NET — сравнение на ties давало неверный результат. Предикат и сортировка теперь сравнивают `Guid` напрямую (на PostgreSQL — `uuid`-сравнение), что совпадает с уже принятым в Application способом (`.ThenByDescending(x => x.Id)`).

Локально на перебазированной ветке полный `ProjectBeacon.Application.Tests` зелёный: 1552 passed, 0 failed, 3 skipped. Ветка перебазирована на `main` (`bd40f5eb`); exact-head CI перезапущен (run 49352712694). До зелёного exact-head CI PR нельзя считать готовым к merge.

### 2.2. Зелёные PR ещё не являются частью main *(смержены 14 декабря)*

Исходный срез: следующие изменения имели успешные точные CI-запуски, но оставались вне `main` до merge:

| PR | Содержание | Проверенный head | CI |
|---|---|---|---|
| [#541](https://github.com/vitalyKl/ProjectBeacon/pull/541) | Control Plane: прямой доступ к Operations/Invoices и перепроверка роли в открытом Blazor circuit | `b87e9ddebcd843930664957234ff703dd594103d` | Success — [49173833059](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49173833059) |
| [#542](https://github.com/vitalyKl/ProjectBeacon/pull/542) | Исправление устаревшего статуса Delivery overview в feature index | `81ec40875ff1f539ef33ad3bd567417e999f3617` | Success — [49202857366](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49202857366) |
| [#543](https://github.com/vitalyKl/ProjectBeacon/pull/543) | EvalPair: ActorContext вместо client ActorId; canonical inherited authorization и защита от task-existence probing | `a155ab534ffbfcff31374ebf6ba67b7132a0ed50` | Success — [49204908635](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49204908635) |
| [#544](https://github.com/vitalyKl/ProjectBeacon/pull/544) | Search page BUnit coverage: query-string navigation, exact task links и empty state | `955b183647f7bc35ef05e418e8b5d4dcc8aee11b` | Success — [49212385129](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49212385129) |
| [#545](https://github.com/vitalyKl/ProjectBeacon/pull/545) | Pipeline waiting forms: inherited Org Owner/Admin access при сохранении exact device ownership/runtime | `c4ba62cbac64d6e415617c54964c1c6fcf0e5490` | Success — [49204519571](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49204519571) |
| [#547](https://github.com/vitalyKl/ProjectBeacon/pull/547) | Project Knowledge: canonical lifecycle authorization для Human и project-bound Actor writes | `e774894c4723f1065f9795493b06717585bd3321` | Success — [49313993621](https://github.com/vitalyKl/ProjectBeacon/actions/runs/49313993621) |

**Обновление 14 декабря 2026:** все перечисленные PR смержены в `main` (`bd40f5eb`); пункты чек-листа, которые они закрывают, можно учитывать как выполненные после сверки с основным планом.

**Почему эти PR важны для аудита:** #543 и #545 закрывают подтверждённые расхождения с target authorization matrix; #547 исправляет lifecycle-проверку в Project Knowledge; #544 добавляет исполняемые UI-регрессии поиска; #541 добавляет Control Plane route guard tests; #542 синхронизирует feature index; #546 закрывает доступность старых элементов Proposal Inbox, но пока заблокирован CI.

### 2.3. Обязательный ProjectBeacon MCP недоступен в текущем рабочем контексте

`AGENTS.md` требует перед project work читать актуальные compiled Context brief, board и roadmap через ProjectBeacon MCP. В текущем контексте этот MCP-инструмент недоступен; поэтому сверка выполнена по текущему GitHub `main`, AGENTS.md, плану аудита, журналу и authorization/route matrices.

Это ограничение не отменяет проверенную информацию из репозитория, но блокирует утверждение, что этот документ синхронизирован с актуальными living Context/Board. Перед окончательным закрытием аудита нужно сопоставить этот список с живыми решениями и текущим состоянием задач Beacon.

### 2.4. Продуктовые решения, которые нельзя угадывать кодом

Следующие пункты намеренно остаются открытыми до утверждения контракта:

1. **Владение личными Model Backend и Agent Template.** Нужно решить, остаются ли они account-owned или должны переходить под Project/Org Owner/Admin boundary. До решения не менять текущую модель владения, видимость и право применения role bindings.
2. **Назначение human reviewer.** Требуется явный, сохраняемый контракт назначения reviewer (кто назначает, кому, на какой scope, что происходит при смене роли/членства и как фиксируется audit). До этого нельзя расширять approval rights обычным Project Member.
3. **Notifications contract.** До создания таблицы/схемы нужно утвердить event kinds, recipients, deduplication/collapse, read vs dismiss semantics, source resolution и retention/erasure. Нельзя использовать raw AuditEvents как customer notification feed.
4. **Readiness/diagnostics consent.** Диагностический запуск должен быть opt-in и выполняться на credential-owning/authorized device с соблюдением MCP grants. До контракта нельзя добавлять автоматические provider/MCP probes или сохранять чувствительные данные.

Это реальные policy dependencies, а не задачи, которые можно безопасно «доделать по умолчанию».

---

## 3. Оставшиеся работы по этапам аудита

### Phase -1 — .NET 10 LTS

**Реализация закрыта** в merged PR #400. Остаётся эксплуатационная приёмка:

- staging smoke для Web/API, Control Plane, Worker и supporting services;
- PostgreSQL fresh install, upgrade from current schema и rollback rehearsal на disposable production-like DB;
- проверка release image и immutable image digest;
- production rollback drill с зафиксированным результатом;
- запись evidence в operational journal.

Эта работа не требует нового перехода на .NET 11: production target остаётся .NET 10 LTS.

### Phase 0 — Baseline и route/authorization contract

**Закрыт 15 декабря 2026.** Route matrix (13 декабря), review прямых Application handler entry points, browser direct-route acceptance по ролям и screenshots baseline выполнены; детали — в audit journal и Phase 0 прогресс-заметках плана.

Закрыто:

- route-by-route проверка прямых Application handler entry points, включая находящиеся вне текущего UI/API call graph (прогресс-заметка плана от 15 декабря);
- browser direct-route acceptance: customer — 20 routes для Org Owner/Admin/Member плюс owner suspended-организации (fail-closed sign-out подтверждён live); Control Plane — 8 routes для operator-роли `SystemAdministrator`; host-boundary negatives подтверждены (customer host 404 на `/admin/*`, control host 404 на customer routes, unauthenticated `/admin/audit` → `/control/login`);
- screenshots baseline desktop/tablet/mobile: 120 снимков × 6 breakpoints, пересозданы от документированного acceptance-сида (прежний baseline был устарел даже на anonymous-страницах).

Остаток вне item: `/billing/invoices/{InvoiceId}` требует billing-фикстуру (подписка + invoice); `/agents` — compatibility redirect на `/settings/agents`. Сверка «каждый доступ/операция соответствует current authorization matrix» выполнена в рамках reconciliation #569; остаточные продуктовые вопросы (pipeline под Suspended org, ownership agents/model backends) сохранены открытыми в §2.4.

### Phase 1 — Navigation и decomposition

**Статическая работа закрыта.** Shell groups, Settings и существующие screen boundaries проверены. Дополнительное дробление Agents/Workstations сейчас не обосновано.

Осталось только в составе Phase 7:

- проверить direct URL/deep link и role-based page behavior;
- проверить сохранение scroll ownership, viewport и поведения панелей;
- проверить все локали и состояния экранов после изменений.

Не следует заводить новые абстракции или дробить уже компактные панели ради симметрии.

### Phase 2 — Chat consolidation

**Функциональная консолидация закрыта.** Dock quick access, handoff и shared polling controller реализованы.

Осталось подтвердить физическим устройством работу native software keyboard/visual viewport. CI уже прошёл 5/5 Chat Playwright сценариев на desktop Chromium с mobile viewport и simulated visualViewport resize. Это не заменяет проверку настоящего телефона/планшета и его клавиатуры.

### Phase 3 — Project Knowledge and review

**Группировка и основные доменные контракты закрыты.** Context, Decisions, Constraints и Proposal Inbox остаются отдельными типами с разными lifecycle и правами.

Осталось:

- довести PR #546 до зелёного CI и включить корректную pagination старых Proposal в main; *(исправлено 14 декабря; exact-head CI перезапущен, merge — после зелёного CI)*
- завершить merge PR #547 с lifecycle authorization; *(выполнено: #547 смержен 14 декабря в `bd40f5eb`)*
- после merge повторно проверить Human/Actor/API/MCP paths и актуализировать checklist;
- сохранить legacy review paths до миграции всех сценариев и истории.

Не сливать Decision, Constraint, ContextSection и Proposal в общий CRUD. Inbox является агрегацией и review surface, а не заменой исходных доменных workflows.

### Phase 4 — Delivery visibility

**Read model, навигация, pinned review evidence, GitLand authorization/rollback и Application/CLI Hotfix→forward-port проверки закрыты.**

Осталось эксплуатационное подтверждение:

- live smoke на enrolled workstation для полного delivery flow;
- browser acceptance пользовательского сценария;
- проверка реального release/CI/deployed digest timeline и его связи с immutable evidence;
- проверка operational behavior после staging rollout.

Эти проверки не превращают `/delivery` в executor и не должны обходить server-authorized GitLand flow.

### Phase 5 — Organization Management

**Основная реализация закрыта.** Org UI, invites, role guards, project discovery и shared seat accounting реализованы.

Оставшиеся продуктовые/UX gaps:

- project creation wizard не позволяет выбрать любую другую Org, которой тот же пользователь управляет; сейчас он работает с active `ActorContext.OrgId`;
- explicit post-pin migration task к другой workstation ещё не закрыт;
- Personal workspace lifecycle и B2C self-service относятся к отдельному SaaS workstream, а не к завершённому Organization UI этапу.

Не расширять права обычного Org Member на проекты без прямого ProjectMember membership.

### Phase 6 — Search, Notifications and onboarding

**Search v1 закрыт.** Deterministic project-scoped substring search реализован. Pipeline waiting-form authorization согласована с reply path. Детерминированные права доступа и статусы не используют LLM.

Осталось:

1. утвердить Notifications event/recipient/dedup/read/dismiss/source/retention contract;
2. реализовать per-user durable source-reference feed с idempotent transactional outbox, reauthorization при открытии source, tenant/project filters и bounded pagination;
3. держать toast, actionable notification и security/operator AuditEvent раздельно;
4. реализовать readiness как отдельную opt-in диагностику на authorized device, сохраняющую только sanitized status/reason/tested-at;
5. не вводить notification bell без действительного event source.

Первые четыре пункта требуют согласованного privacy/product contract; реализацию хранения нельзя начинать до его утверждения.

### Phase 7 — Verification and documentation closure

Это крупнейший незакрытый набор acceptance-проверок. Нужны:

- visual verification desktop/tablet/mobile;
- keyboard и screen-reader review основных flows;
- проверка длинных переводов на en/ru/de/ja/zh;
- проверка empty/loading/error/queued/running/waiting/success/failed/offline;
- проверка маршрутов и прав для Org Owner/Admin/Member, Project Owner/Admin/Member и всех operator roles;
- UI/API/MCP parity для изменённых функций;
- обновление feature index, README, design doc, UI spec и связанных contract docs;
- архивирование только планов, действительно заменённых новыми, без удаления исторических решений и ADR.

Критерий закрытия — зелёный CI на итоговом SHA, browser validation и документация, соответствующая реальному поведению. Успешная сборка или один скриншот не закрывают Phase 7.

---

## 4. Оставшиеся gaps вне узкой UI-консолидации

Эти пункты входят в общий продуктовый аудит, но должны планироваться отдельными workstreams.

### SaaS / Personal / commercial

- Personal workspace lifecycle и self-service onboarding для solo-разработчика;
- in-place Personal → Team conversion перед приглашением второго пользователя;
- workspace-owned subscription/entitlements и user-owned payer/payment method;
- выбор payment provider, checkout/portal, signature-verified webhooks, idempotency, fund verification, refunds и reconciliation;
- server-generated invoice artifacts/email и jurisdiction-specific invoice requirements.

Текущая Alpha остаётся invite-only/operator-provisioned. Provider-backed billing, pricing, tax model, currency и trial/grace policy пока не утверждены и не должны считаться реализованными только из-за наличия manual invoices/provider-neutral records.

### Data lifecycle / privacy

- individual data-subject export и erasure;
- retention schedules, purge и backup expiry;
- correction reporting и правила сохранения AuditEvents;
- legal/privacy basis для каждого destructive retention action.

До утверждения сроков и оснований retention не добавлять автоматический purge пользовательских данных по предположению.

### Attachments

Отдельно не реализованы либо остаются неполными: individual delete/restore policy, antivirus/quarantine, expiry/retention и deduplication. Это не следует подменять обычным task attachment upload/read coverage.

### Control Plane / operations

Помимо route tests PR #541, остаётся реальная эксплуатационная проверка:

- VPS DNS/TLS/browser smoke;
- Operations heartbeat и DockerLogProxy path verification;
- disposable DB migration forward/rollback;
- Kubernetes pod-log integration и failure drill;
- staging/production rollback evidence.

Эти проверки не должны выполняться через непроверенные production mutations в рамках UI audit.

### Остальные P2

После закрытия основных этапов можно планировать: фильтруемую project activity history, Pipeline success/failure analytics, model token/context/cost/latency analytics, delivery/Milestone analytics и расширенную readiness/MCP connectivity. Они не являются prerequisite для завершения текущей UI IA-консолидации.

---

## 5. Рекомендуемый порядок снятия блокеров

1. **Исправить PR #546.** Довести offset/keyset pagination tests до зелёного состояния на Linux, Windows и macOS; сохранить успешный Chat Playwright job. *(Выполнено 14 декабря: обе ошибки найдены и исправлены, ветка перебазирована на `bd40f5eb`, exact-head CI перезапущен; merge — после зелёного CI.)*
2. **Слить зелёные PR #541–#545 и #547 после проверки exact-head required checks.** Только после фактического merge обновлять основной audit checklist и считать соответствующие пункты закрытыми. *(Выполнено 14 декабря: все шесть PR смержены в `main`.)*
3. **Обновить основной audit plan и feature index.** Пересчитать checkbox progress после merge, отметить то, что закрыто CI/кодом, но отдельно сохранить native device и operational acceptance gaps. *(Выполнено 15 декабря: план и feature index сверены с финальным `main` после merge-волны #548–#555; authorization matrix обновлена под lifecycle-гарды #549/#552/#554/#555; документационный пункт Phase 7 закрыт; native device и operational acceptance gaps явно сохранены открытыми.)*
4. **Перебазировать новые открытые PR #548–#555 на актуальный `main`.** Они открыты 14 декабря после merge #541–#547 и большинство конфликтует с новым `main`; до rebase и зелёного exact-head CI их нельзя мержить. *(Выполнено 15 декабря: все PR #548–#555 плюс #556/#557 перебазированы на актуальный `main`, exact-head CI зелёный и все смержены в `main`.)*
5. **Закрыть Phase 0.** Довести direct Application handler review, direct URL role checks и screenshots baseline. *(Выполнено 15 декабря: handler review, browser direct-route acceptance по ролям для customer и Control Plane и пересозданный screenshots baseline закрыты; см. журнал и Phase 0 плана. По ходу приёмки найден и исправлен дефект Dashboard с отсутствующим ActorContext.)*
6. **Закрыть оставшийся browser/device acceptance.** Физическое устройство для Chat keyboard; visual/accessibility/locale/state matrix для основных flows.
7. **Получить product decisions.** Reviewer assignment и model backend/template ownership — до изменения связанных authorization boundaries.
8. **Утвердить Notification/Readiness contract.** Только затем schema, outbox, durable feed и opt-in device diagnostics.
9. **Вынести .NET 10, SaaS billing, data lifecycle и Control Plane operational checks в отдельные tracked workstreams** с собственными acceptance evidence.

До выполнения этих шагов не стоит объявлять аудит завершённым или переходить к широкому rewrite. Production/VPS изменения не входят в этот документ и требуют отдельного явного разрешения.

---

## 6. Ограничения текущей сверки

- Проверены репозиторий `main` и доступные GitHub PR/Actions на срез 14 декабря 2026.
- ProjectBeacon MCP не был доступен в текущем контексте; living Context brief/board не проверены.
- Локальный `dotnet build/test` в рамках этой сверки не запускался. CI результаты в PR-таблице — это результаты GitHub Actions, а не локальные тесты.
- Staging, production, физическое мобильное устройство и browser checks для всех страниц/ролей не проверялись.
- PR статусы могут измениться после даты среза; перед каждым merge требуется повторная проверка head SHA, mergeability и required checks.

