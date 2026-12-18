# ProjectBeacon — состояние работ по аудиту

**Срез:** 18 декабря 2026 (вечернее обновление)
**Проверенная база:** `main` — `610899ea` (PR #613, CI зелёный на всех трёх лейнах)
**Продуктовая версия:** 0.8.0.1 (опубликована и задеплоена; см. раздел 5)
**Основной план:** [product-functionality-audit-and-reorganization-plan-2026-12-04.md](product-functionality-audit-and-reorganization-plan-2026-12-04.md)
**Журнал:** [product-functionality-audit-journal.md](product-functionality-audit-journal.md)
**Блокеры (срез 14.12):** [product-functionality-audit-blockers-and-remaining-work-2026-12-14.md](product-functionality-audit-blockers-and-remaining-work-2026-12-14.md)
**Операционная готовность:** [operations-readiness-checklist.md](operations-readiness-checklist.md)

Документ фиксирует текущее состояние аудита одним срезом: что закрыто, что открыто и что
считается исследованным. Он не заменяет журнал (полная хронология) и не является новым
roadmap. Дальнейшие правки по аудиту приостановлены до выполнения пяти текущих задач. Статус на
вечер 18 декабря: релиз — выполнен (v0.8.0.1 опубликован и задеплоен, раздел 5); этот
срез — выполнен; локальный дебаг-крах БД — закрыт как средовой (порт 5432 vs 5433, без
изменений кода, запись журнала); 0-warnings — в работе (батч 1 смержен, #613; далее —
последующие батчи по оставшимся семействам предупреждений); рефакторинг-волна — не начата.

---

## 1. Итоговое состояние

- Формальный чек-лист основного плана: **72 из 72 пунктов закрыты** (0 незакрытых).
- CI на `main` зелёный: build-test-linux, build-test (windows-latest), Chat Playwright E2E.
- Последний полный прогон Application-сьюта: **1652 / 0 failed / 3 skips** (дерево drill-волны);
  после #610 прогнаны целевые классы (OperatorRoleAdminServiceTests 3/3, TotpHandlerKeyTests 12/12,
  RlsRuntimeRoleTests 27/27, включая billing invoice lifecycle).
- CLI-сьюит: 929 тестов (Windows-лейн CI). Known timing-flake: см. п. 3.3.
- Аудит прошёл фазу функциональных волн и перешёл в фазу hardening и эксплуатационной
  готовности; Guardrail-слой (allowlists + enforcement-тесты) закреплён.

## 2. Что закрыто срез 14.12 (волны 14–17 декабря)

Платформа и зависимости:

- .NET 11 runtime (PR #586); SDK-пин 11.0.101; MudBlazor 9.9.0 → 9.15.0.
- Dependency-миграция bUnit 2.15.2 и HtmlSanitizer 11.0.88 завершена волной 16.12;
  исходные dependabot-PR #565/#566 закрыты как superseded.

Функциональные волны:

- Phase 7 браузерная приёмка: state-matrix (состояния task/device/command на ST-* фикстурах),
  responsive-matrix (8 ширин, keyboard pass, culture/width overrides), screenshot baseline.
- Customer attention feed: схема, resolver, staging, feed-queries, purge (волна 1), family 2
  pipeline waiting-form events (волна 3), UI-поверхность (§9 step 6, §10.9).
- Readiness-диагностика (§9 step 5, §10.6): opt-in, sanitized, non-blocking; UI-поверхность;
  outbound credential-owner provider probe (§10.6.1, PR #601).
- Human reviewer assignment contract (§10.8) персистентно.
- Multi-Org селектор создания проекта (#401) — план §5.5 синхронизирован (#606).

Guardrails и hardening:

- AuditEvents feed-separation guardrail (#602): все 9 shipped-проектов сканируются на read-sites,
  allowlist — 3 pinned-сайта; drift-assertion к solution-проектам; выравнивание на
  solution-derived покрытие с fail-loud coverage assertion (#607).
- IgnoreQueryFilters guard для всех nine shipped-проектов (#603) с drift-assertion;
  allowlist — 61 entry.
- Command recovery: transition и completion effects атомарны (#604).
- CLI test log-sink race hardened (#605).
- Execution strategy: capacity reservation (#608); transaction-wrap wave (#610) — billing
  issue/mark-paid/void, plan save, operator-role assign/remove, TOTP rotate/recover,
  registration, entitlement grant + commit-ambiguity guards (maybeCommitted + re-entry lookup).

Эксплуатационные дрилы (локальный subset, GREEN):

- Drill 1: жизненный цикл миграций — 85 миграций с нуля, двухшаговый rollback, re-apply,
  upgrade-путь из сентябрьской схемы; Web bootstrap роли `beacon_app`.
- Drill 2: purge-репетиция — FK-safe delete order с четырьмя pre-delete guards.
- Drill 3: Trash/Restore приёмка 7/7 (новый Playwright-скрипт trash-restore-matrix.js).
- Дриллы нашли и закрыли реальный дефект: capacity-транзакция создания проекта вне execution
  strategy (#608).

A11y и локализация:

- Волны: landmarks, headings, contrast palette, composite/composite-control names, tap targets
  (WCAG 2.2), page titles, locale-матрица основных клиентских потоков.

Продуктовые решения зафиксированы: notifications contract, readiness frame, model backend,
reviewer contract (запись журнала 16.12).

## 3. Открытые пункты (follow-ups)

Код и hardening:

1. **Оставшиеся необёрнутые user-initiated transaction sites** (следующая волна, приоритетный
   список в журнале): `EfOrganizationAdminService` (CreateAsync — needs registration-style
   discipline; InviteOwnerAsync, RevokeInviteAsync, ChangeMemberRoleAsync,
   SetAccountDisabledAsync, SetLifecycleStatusAsync), `InviteHandlers`
   CreateOrgInvite/CreateProjectInvite (email send — вне делегата) и AcceptInvite branches,
   `OrgMemberHandlers` ChangeOrgMemberRole/RemoveOrgMember, `ProjectMemberHandlers`
   Add/ChangeRole/Remove, `PostgresEntitlementService` RevokeAsync/ConvertAlphaToProductionAsync,
   `EfOrganizationDataExportService.ExportAsync`. Все — single-context wraps.
2. **DB-level idempotency key**: residual ambiguous-commit окно (retry-on-commit дизайн
   repo-wide: сервер закоммитил, клиент бросил до выставления флага) и unverifiable re-entry
   ветки guard'ов (#608/#610) закрываются только idempotency key на стороне БД. Записано.
3. **CLI MAF cancellation propagation flake**:
   `RunPipelineSession_AbortsSelectedRuntimeWhenProgressAuthorizationIsRevoked(useMaf:True)`
   один раз упал на Windows-лейне 17.12 (5-секуннное окно наблюдения отмены не уложилось под
   параллельной нагрузкой; rerun зелёный; тот же base был зелёным на main). Кандидат на
   hardening после #592/#605.
4. **Root-level csproj note**: оба guard-теста игнорируют csproj-entries с пустым каталогом —
   unreachable-форма для `dotnet sln` tooling; записано, не исправляется.
5. **maybeCommitted interleaving note**: guard не различает «мой коммит применился» и
   «конкурентный актёр закоммитил идентичное изменение»; residual harm — только audit
   attribution. Записано.
6. **PB-series number burn**: rolled-back attempt при issue инвойса может сжечь один номер
   последовательности; принято и задокументировано на сайте (номера — financial identifiers).

Эксплуатация (pending operator access / VPS):

7. Повтор migration-дрила на production-shaped БД с backup/restore репетицией.
8. Purge-дрилл с живыми pipeline/chat workstation (guards skip, not purge).
9. Control Plane operational drills (раздел 4 operations-readiness-checklist).

Human-only приёмка:

10. Ручной screen-reader pass (NVDA).
11. Chat keyboard приёмка на физическом устройстве.

## 4. Исследовано и закрыто (не возвращать в backlog)

- **ObjectDisposedException (IServiceProvider)** в Blazor-циклах (MainLayout.BindShell /
  ChatDock.ReloadWaitingTasks): исследовано, contained (LoggingErrorBoundary log-only, ChatDock
  retry); две свежие репродукции — ноль fail-строк; атрибутировано наложению stale-инстансов
  при рестартах дрилла (гипотеза, не доказанная причина). Код не менялся.
- **Worker «Hosting environment: Production»** при ASPNETCORE_ENVIRONMENT=Development: не дефект
  продукта; StaleCommandRecoveryService требует DATA_PROTECTION_KEY вне Development; cleanup
  service не environment-gated и работает нормально.
- Двухшаговый recovery write в CommandRecovery закрыт атомаризацией (#604).

## 5. Релиз

- Версия **0.8.0.0** — minor/milestone bump относительно v0.7.6.0 (3 декабря; с тех пор 530
  коммитов). Основание: платформенный переход .NET 10 LTS → .NET 11 runtime (PR #586) плюс
  крупный пласт новых пользовательских возможностей (multi-Org создание проектов,
  readiness-диагностика с outbound-пробой, customer attention feed, billing invoice/plan
  lifecycle, Trash/Restore 30-day lifecycle, product-area navigation) и волна hardening
  (transaction-safety execution strategy, audit guardrails, атомарный command recovery).
  Это feature+platform milestone, а не patch, поэтому третий компонент инкрементируется
  (0.7.x → 0.8.0), четвёртый сброшен в 0; четырёхкомпонентная схема сохранена. Подготовленный
  11.12 вариант 0.7.6.1 (75f36dc4) устарел относительно накопленного объёма.
- Процесс: docs/releasing-projectbeacon.md — bump Version/InformationalVersion в
  Directory.Build.props, merge в main, тег `v0.8.0.0` на этом коммите; release.yml сам
  создаёт draft GitHub Release, собирает client archives и image, верифицирует, публикует,
  сканирует и деплоит на production VPS. Ручной публикацией GitHub Release не пользоваться.
- **Итог (18.12, вечер):** тег v0.8.0.0 заблокирован fail-closed Trivy-гейтом — 8 HIGH CVE в
  `/usr/bin/pebble` (Go-бинарь из базы Ubuntu 26.04; ни одному apt-пакету не принадлежит,
  образом не используется, `apt-get upgrade` не патчит). Патч v0.8.0.1 (#612): удаление
  бинаря в runtime-стадии + bump версии. Тег `v0.8.0.1` на `c1650323`; релизный прогон зелёный
  end-to-end (tests, image, scan, client, deploy); GitHub Release v0.8.0.1 опубликован
  (5 client archives + SHA256SUMS), production-деплой выполнен.