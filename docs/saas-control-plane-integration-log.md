# SaaS Control Plane integration log

**Status:** Mainline integration merged; production rollout acceptance remains in progress  
**Implementation branch:** `integrate/saas-control-plane-mainline`  
**Pull request:** [#255 — Reintegrate SaaS Control Plane on current main](https://github.com/vitalyKl/ProjectBeacon/pull/255)  
**Base:** `main` at `dc09dac95087f1bf45157af73ef77a87cf48f56b`  
**Source:** PR #97 at `8f3834e413921516edcaca0d8517579d7e19f659`

> **Current status — 2026-12-02 (supersedes older checkpoint statements below):**  
> - PR [#255 — Reintegrate SaaS Control Plane on current main](https://github.com/vitalyKl/ProjectBeacon/pull/255) was merged into `main` on 2026-12-01 as `eaede652f967d027e8a0c8e244b3f06dcad13b24`. Its exact-head CI #1857 passed on Linux/PostgreSQL, Windows and macOS. Historical lines below saying that #255 remains Draft/unmerged are snapshots from earlier dates, not the current state.  
> - Production smoke testing then identified the Blazor component authorization metadata issue, the ControlPlane heartbeat database constraint mismatch, and the already-completed-bootstrap UX. The follow-up fix was initially opened as PR #260.  
> - PR #260's source head `c7635ca88c7b50233a6e8df37bf4a293ea2f20bc` passed CI #1875, but its branch was 15 commits ahead and 2 behind current `main`; it was not safe to merge directly.  
> - PR [#263](https://github.com/vitalyKl/ProjectBeacon/pull/263) was merged by squash into `main` on 2026-12-02 as `2dc43f4212544c69ba21fee1b33d6b669ac5761c`. Its final head was `a5100f11fdeda11594c378f5e70bf647ae916598`; exact-head CI #1893 passed on Linux/PostgreSQL, Windows and macOS. The merged PR contained 12 application/test/migration files plus this journal (13 changed files in total).  
> - Exact-head CI #1893 for code HEAD `a5100f11fdeda11594c378f5e70bf647ae916598` completed successfully on Linux/PostgreSQL, Windows and macOS: build, EF model check, all test modules, TRX guards and formatting passed. The source branch's direct HTTP assertion for rendering `/admin/audit` was not retained: because interactive routes disable prerendering, the current branch uses a reflection-based check of the eight component `AuthorizeAttribute` values. This guards against pinning an authentication scheme but does not prove the actual VPS browser route now renders; post-deployment browser verification remains mandatory.  
> - No version bump, production secret/database change, or deployment was performed during this follow-up.
>
This log records reconciliation work specific to PR #255. The requirements/status document remains `docs/saas-operator-foundation.md`; this file records integration actions, verification evidence and the next blockers.

## 2026-11-30 — exact-head reconciliation

### Completed in this pass

- Reproduced the exact-head CI failure from run [46396009784](https://github.com/vitalyKl/ProjectBeacon/actions/runs/46396009784). Build failed on 12 stale `AttachRuntimeRequest` call sites after the request contract began requiring an authenticated `ActorContext`.
- Updated all 12 call sites: 8 Application test usages, 2 API test usages, and 2 Web usages. Tests use the existing `TestActorFactory.MemberFor` / `RuntimeActor` helpers; API tests supply a Human actor built from the seeded user; UI passes the actor resolved from the authenticated principal. The runtime handler's actor check was not weakened and no default/anonymous actor was substituted.
- Reconciled the 5 resource catalogs without replacing the newer `main` catalogs. Added only the 33 missing SaaS audit and organization-export keys from the source branch to `Web.resx`, `Web.de.resx`, `Web.ja.resx`, `Web.ru.resx`, and `Web.zh.resx`.
- Rechecked all five resource files: 1,385 keys per culture, zero duplicate keys, and all 33 previously missing keys present.
- Kept `.github/workflows/release.yml` at the current `main` version; the source PR copy is older and the integration branch does not alter it.

### CI evidence

- Run `46396009784` failed during compilation because of the missing actor arguments above. The later API/Application/Web test steps could not start because their build outputs were absent; those zero-test process-start errors were downstream of the build failure.
- Follow-up run `46400081543` was observed as pending for the integration HEAD `5b6b4c15727b5c05029223db66fbade1e8af309b`. Its completion and full job results must be checked before accepting this fix.
- Current integration HEAD at the time of this log: `5b6b4c15727b5c05029223db66fbade1e8af309b`.

## Next actions

1. Confirm the follow-up exact-head CI is green on Linux/PostgreSQL, Windows and macOS. If it fails, inspect the actual build/test errors and fix them on this branch; do not treat downstream missing-binary errors as independent test failures.
2. Continue manual reconciliation of the 65 source paths intentionally not copied because their current-main implementations had changed. Preserve current-main behavior and merge only demonstrably missing SaaS requirements.
3. Complete a focused security review of Control Plane host isolation, per-request operator authorization, TOTP elevation/recovery, FORCE RLS and tenant boundaries, export redaction, and operational log access.
4. Keep production DNS/TLS/browser smoke tests and live VPS verification explicitly unverified until the owner can validate the deployment environment. Do not change production configuration or secrets from this integration branch.
5. Keep PR #255 Draft and unmerged until exact-head CI, reconciliation and security review are complete.

## Known product / operational gaps (not silently accepted as complete)

- Payment-provider adapters, checkout/portal, verified webhooks, funds verification, refunds and automated reconciliation/renewals.
- Server-generated fiscal/invoice PDF artifacts and email delivery; browser Print / Save PDF remains an informational copy of the manual invoice.
- Additional per-module feature gates and usage counters beyond the atomic `projects` and `members` limits.
- Individual data-subject export, deletion/erasure, retention/purge and operator correction reporting.
- Kubernetes-native pod-log access and live VPS smoke tests.
- Separate operator identity/credential store; current operator roles reuse customer `User` accounts.

These gaps remain governed by `docs/saas-operator-foundation.md` and are not merge blockers to claim as completed merely because the integration compiles. Any production release or expansion of alpha scope requires separate acceptance.


## 2026-11-30 — authorization and exact-head CI reconciliation

### Findings and fixes

- Reproduced the exact-head failures from run `46404312071`: 7 Application tests, 4 API tests and 20 Web/BUnit render tests failed. Build and EF model checks were successful. The failures were traced to stale test actors/expectations and a missing `org_id` claim in the shared BUnit principal; production authorization checks were not relaxed.
- Updated task-status concurrency tests to supply a scoped Human admin actor. Updated the pipeline approval and task deletion tests to use a verified Human actor where approval/deletion requires one. The planner/review test now asserts the actual missing-Review-backend guard. The token review-check test now uses a real active Review session instead of an unrelated random session id.
- Added the Org lifecycle-filter entity to the tenant-filter inventory and updated the reviewed `LoginHandlers.cs` `IgnoreQueryFilters` allowlist from 9 to 16 after inspecting the additional explicitly scoped invite/session lookups.
- Fixed the shared BUnit authentication principal to include the seeded project's `org_id`. Changed the organization-only circuit test to use an Org Member (an Org Owner/Admin intentionally inherits project administration scope).
- Fixed circuit tenant selection: an old preferred tenant is no longer retained after its organization becomes inactive when the user has another active membership. The lookup still enforces lifecycle restrictions if no active tenant is available.
- Security review found that `ReviewCheckCommand` (a trusted shell command) was exposed through ordinary project reads. `GetProjectHandler` now returns it only after `Project/Administer` authorization; collection reads redact it; `GetCurrentProjectHandler` applies the same authorization and redacts it for unbound informational reads. The API regression test verifies that administrators can read the field and ordinary Members cannot read it either from the detail route or the project list.
- Added the customer Billing navigation entry. It is rendered only after `BillingInvoiceCustomerService.CanViewAsync` confirms Owner/Admin access in the active tenant. Visibility is rebound and recalculated on tenant changes; a failed check hides the entry and does not block the rest of the shell.
- Extended the existing entitlement capacity tests with a `long.MaxValue` arithmetic boundary check. The test file already existed in current main, so it was extended rather than copied from the older source branch.
- Compared the 315-file source PR #97 file list with the reconstructed PR #255 changes. The remaining source paths without a separate PR #255 diff were checked against current-main implementations: Milestone API/Application handlers, Decision authorization, task UI actor propagation and the existing entitlement tests already have current equivalents. The newer `.github/workflows/release.yml` from main remains intentionally untouched. The only functionality needed from this comparison was the customer Billing navigation, now added in this branch.

### Verification status

- Latest code HEAD at this checkpoint: `0e43f03764d2f5ea064e3865df4a9d8601bc2073`.
- Exact-head CI run #1819: [46411684134](https://github.com/vitalyKl/ProjectBeacon/actions/runs/46411684134). At the time of this log update, Linux/PostgreSQL had started and macOS/Windows were queued or initializing; no final result was available.
- Earlier follow-up runs #1816–#1818 were cancelled after subsequent commits were pushed. Their cancellation is not a pass or a test failure; only a completed run on the latest HEAD may be used as merge evidence.
- PR #255 remains Draft and unmerged. No version bump, production configuration change or deployment was made.

### Next actions

1. Complete run #1819 on the exact current HEAD; inspect and fix only real build/test failures, preserving actor authorization, trusted-command redaction and tenant/RLS boundaries.
2. Run a fresh full matrix after any further source edit; do not cite cancelled or superseded runs as green.
3. Keep the 65-path historical reconstruction note distinct from actual missing functionality: current-main equivalents were reviewed rather than overwritten with stale source code. Continue the focused security review and record any remaining concrete gaps.
4. Production DNS/TLS and browser smoke tests remain owner-side/unverified. Payment-provider integration, fiscal PDF delivery, expanded usage gates, data erasure/retention and Kubernetes log access remain the previously documented out-of-scope gaps.

## 2026-11-30 — runtime tenant-filter allowlist follow-up

### CI finding and correction

- Exact-head CI run #1824 ([46414973054](https://github.com/vitalyKl/ProjectBeacon/actions/runs/46414973054)) completed with one failing Application test on Linux/PostgreSQL, Windows and macOS. Build, EF model checks and the remaining test modules passed on all three platforms.
- The single failure was the reviewed bypass-count assertion for `ProjectBeacon.Application/Devices/ProjectRuntimeHandlers.cs`: the allowlist expected 15 calls, while the current branch contains 21.
- Compared the branch file with current `main`. The six additional calls are from the newer guarded detach flow: exact runtime/project re-read after locking; membership revalidation; exact runtime-device owner lookup; project Owner/Admin lookup; exact persisted system-admin lookup; and organization lookup from the exact project for audit scope.
- Reviewed all 21 occurrences in context. Each query is bounded by an exact project, runtime, device, or user identifier; the detach path performs membership validation before privileged checks and re-reads the runtime after acquiring the project mutation lock. No unscoped collection/list operation was introduced.
- Updated `docs/ignore-query-filters.allowlist` from 15 to 21 and expanded the rationale to describe the added checks. No authorization condition or tenant filter was relaxed.

### Verification status

- Correction commit: `b9a34729b00ef1cd5f6bf4b1d4e6c18a43310b87`.
- This changes only the reviewed allowlist manifest. A new exact-head cross-platform CI run must complete before treating the correction as verified.
- Keep PR #255 Draft and unmerged until the latest full matrix, the remaining integration/security review and owner-side deployment checks are complete.

## 2026-11-30 — source-path reconciliation and recovery-code step-up

### Historical source-path reconciliation

- Compared the complete changed-file manifests of source PR #97 (315 paths) and integration PR #255 (336 paths).
- Ten source paths have no separate PR #255 diff. The newer `.github/workflows/release.yml` from current `main` is intentionally retained.
- Reviewed the remaining nine source patches against their current-`main` equivalents: milestone endpoints/contracts/handlers, decision commands/tests, Backlog, TaskDialog and TaskReviewNotesPanel. The newer `main` implementations already carry authenticated actor context, authorization checks, explicit project scoping and/or content-revision concurrency checks. No stale source file was copied over those newer implementations.
- This closes the filename-level reconciliation list. It does not claim that every historical line-level hunk was copied verbatim; behavior is retained through the newer current-`main` implementations.

### Security review — TOTP recovery-code rotation

- The security review found that recovery-code rotation validated a second six-digit TOTP code directly from a Blazor circuit event. The named HTTP `auth` rate-limit policy protects `/control/elevate`, but is not attached to the circuit event that invoked the rotation handler.
- Changed recovery-code rotation to use the shared signed ten-minute Control Plane elevation instead. The Security page now asks the operator to unlock using the Control Plane top-bar form; the Application handler independently checks `AdminActor.IsElevatedAt(TimeProvider.GetUtcNow())` before generating replacement codes.
- The command no longer accepts a client-supplied authenticator code. Existing persisted operator-role permission checks, active-operator check, PostgreSQL row lock, transactional hash replacement and audit event remain in place.
- Added a test proving rotation is denied without step-up and succeeds with a still-valid elevated AdminActor. This uses the existing rate-limited `/control/elevate` authentication path rather than adding an unbounded TOTP verification path to circuit events.

### Current verification

- Code commits: `8ec370c687f33f40e888858fe2ab9d392814dd56` (Application handler/command), `ef926aab967885c86ac23eb687287fe6cdf111a6` (Control Security UI), `39e2b2341dcebe2e7d3a9f7d283de40bef99574d` (regression test).
- Exact-head CI run #1828 was queued on code HEAD `39e2b2341dcebe2e7d3a9f7d283de40bef99574d` when this journal entry was prepared. The journal update will create a newer HEAD; accept only a completed full CI run on that final HEAD.
- PR #255 remains Draft and unmerged. Production DNS/TLS/browser smoke tests and live VPS socket/network validation remain owner-side blockers; no production settings or secrets were changed.

## 2026-11-30 — PostgreSQL runtime/migration credential isolation

### Finding

- The closed-alpha Compose stack loaded the complete `.env` into long-lived Web and Worker containers. That file contained `POSTGRES_PASSWORD`; both containers also received `ConnectionStrings__Migration` authenticated as the `beacon` superuser.
- The Compose template reused the same password for `beacon` and `beacon_app`, so removing only the explicit migration variable would not have preserved a credential boundary.
- The Kubernetes sample put `POSTGRES_PASSWORD`, the runtime `ConnectionStrings__Default`, and the superuser `ConnectionStrings__Migration` in one `beacon-web` Secret mounted by both Web and the migrate Job.
- The previous `verify-topology.sh` cleanup trap also removed an existing operator `.env` after refusing to overwrite it. Cleanup is now limited to a temporary file created by the script.

### Changes

- Split configuration into `POSTGRES_APP_PASSWORD` for `beacon_app` and `POSTGRES_PASSWORD` for the migration/superuser `beacon`. Development fallback values are different.
- `PostgresConnection.Resolve` now reads only the app password; `ResolveMigration` reads only the migration password. When deriving migration connection details from `ConnectionStrings:Default`, it reuses host/database settings but deliberately discards the app password.
- `EnsureAppRoleAsync` now refuses to bootstrap different role names with a shared password. PostgreSQL integration fixtures use a distinct app-role password.
- Compose Web/Worker explicitly receive empty `POSTGRES_PASSWORD`, `POSTGRES_APP_PASSWORD`, and `ConnectionStrings__Migration`; their only DB credential is the runtime `ConnectionStrings__Default`. The one-shot migrate container receives both role credentials.
- Kubernetes now defines `beacon-web` (runtime connection and app secrets) and `beacon-migrate` (migration connection only). Web blue/green Deployments mount only the former; the migrate Job mounts both.
- Extended `verify-topology.sh` to assert Compose credential separation and Kubernetes Secret mounts. Invoked it from both the CI and release-test Linux gates.

### CI correction

- The interrupted CI #1828 exposed a compile-time error in the new TOTP test: it referenced `ErrorKind` without importing its namespace. Removed the unnecessary enum assertion; the test still proves rejection without step-up and success with a valid elevated actor.

### Verification status

- A configuration gate is wired into the authoritative Linux CI and release-test jobs. It renders Compose configuration without starting containers, checks the role passwords are distinct, rejects privileged credentials in Web/Worker, and checks Kubernetes Secret separation.
- This is repository configuration only. No live VPS, Kubernetes Secret, database password or production deployment was changed.
- CI must complete on the resulting branch HEAD before this fix is considered verified.

### Deployment-gate follow-up

- CI #1831 confirmed that Compose omits services attached to inactive profiles from the rendered configuration. The verifier now enables the `migrate` profile explicitly before asserting the one-shot service's two database connections.
- CI #1831 stopped before Build because this gate failed; all downstream missing-build/test-report errors are consequences of that early stop, not independent test failures.
- `verify-topology.sh` is tracked executable (`100755`), so direct invocation from the workflow is valid.

## 2026-11-30 — preserve rollback compatibility during runtime-role cutover

### Finding

- The initial password split still changed the password of the existing `beacon_app` role during the pre-deploy migrate step. Old Web/Worker containers and the last-known-good image could still be using that old password; if the new image failed its health gate, rollback would start the old image with a database role whose password had already changed.
- Changing `POSTGRES_PASSWORD` in Compose/Kubernetes configuration does not rotate the password already stored in an initialized PostgreSQL data volume. The existing migration/superuser credential must therefore be retained during this cutover.

### Changes

- Production Compose and Kubernetes runtime connection strings now use a new `beacon_runtime` login. The migrate process creates/alters this dedicated `NOSUPERUSER NOBYPASSRLS` role with the independent `POSTGRES_APP_PASSWORD`, while the legacy `beacon_app` role and password are left untouched.
- Existing serving containers keep using their old role while migration prepares the new runtime login. New Web/Worker containers use `beacon_runtime`; if the new image fails and `upgrade.sh` rolls back, the previous image receives the same explicit `ConnectionStrings__Default` connection string and preserves its username/password instead of forcing the legacy role.
- The Compose/Kubernetes topology gate asserts the exact `beacon_runtime` username for serving connections and the separate `beacon` migration username. Local development continues to use the `beacon_app` fallback.
- Deployment instructions tell existing operators to keep the already-initialized `POSTGRES_PASSWORD` unchanged, create an independent runtime password, and retain legacy `beacon_app` until the rollback window expires.
- Added a connection-resolution regression test proving that an explicit `beacon_runtime` identity is preserved. Fixed the remaining Web PostgreSQL persistence fixture to derive an app-role password different from its superuser password.

### Verification status

- No live VPS, Kubernetes Secret, database password or production deployment was changed.
- Full cross-platform CI must pass on the final branch HEAD. Upgrade/rollback smoke tests against a disposable copy of the current production database remain required before release.

## 2026-11-30 — final historical-path pass and CI formatter correction

### Remaining source paths reviewed

- Reconstructed the source PR #97 paths omitted by the first integration application and distinguished paths intentionally retained from current `main` (the newer CI/Release workflows and a test file already present in main) from actual code-path reconciliation.
- Reviewed the final same-path/no-separate-diff set against the original PR #97 patches:
  - Milestone endpoints/commands/queries/handlers in current `main` already pass a trusted actor and additionally enforce route-project scoping, expected revisions, project locks and lifecycle checks; the old source patch did not contain those newer safeguards.
  - Decision commands and lifecycle tests in current `main` already require a verified actor and enforce project administration; the source patch only adapted call sites to the earlier actor API.
  - Tenant-filter inventory in current `main` already includes Org lifecycle, AuditEvent, BillingPlan and operator-only email entities; its baseline is newer than the old source patch.
  - TaskDialog and TaskReviewNotesPanel already pass the authenticated actor. Backlog creation/listing also uses its cached authenticated actor; the source patch exposed one remaining gap in deletion, where the actor was not passed to `DeleteTaskCommand`. Fixed this by passing the same authenticated `_actorContext`; the Application handler's Task/Delete authorization remains enforced.
- The other historical paths that now have integration-branch diffs were reconciled in the actor propagation, tenant-isolation, audit, localization and runtime-security passes rather than copied wholesale from the stale source branch. This does not replace the exact-head CI gate or the remaining production smoke tests.

### CI #1836 finding

- Linux API/Application/CLI/Domain/Infrastructure/Web/Worker tests all passed: 3,092 TRX results, seven modules, one allowed platform-conditional skip and no failed tests. Windows/macOS test modules also passed; PostgreSQL-only tests are explicitly skipped in those two lanes.
- The only red step on all three platforms was `dotnet format --verify-no-changes`, caused by xUnit2031 in `P2AuthorizationHttpTests.cs`: `Assert.Single(sequence.Where(predicate))`. Replaced it with the predicate overload `Assert.Single(sequence, predicate)`.
- Fixed the Backlog delete actor propagation described above in the same commit, so the subsequent exact-head run validates both the formatter correction and the previously missing UI actor.
- CI #1836 is not green and must not be used as merge evidence. A new complete matrix is required on the resulting HEAD.

### Remaining operational blockers

- PR #255 remains Draft. No merge, version bump, production secret rotation or deployment has been performed.
- Owner-side validation remains required for Control Plane DNS/TLS/browser flow and the Docker socket/network/container-log path on the real VPS. A disposable-database upgrade/rollback smoke test is required before deploying the `beacon_runtime` cutover.

## 2026-11-30 — actor propagation follow-up in report and chat UI

- A final UI call-site scan found two reads that were actor-aware in their server handlers but still used the default `ActorContext` in the UI:
  - `ChatDock.ReloadRouteContext` called `GetTaskHandler`, which checks `Task/Read`.
  - `ContextCostReport.OnInitializedAsync` called `ListProjectTasksHandler`, which checks `Task/Read`.
- Both components already resolve the authenticated principal. ChatDock now retains that actor for route-context reads; ContextCostReport resolves it once and uses it for both the task selector and report request.
- This is fail-closed actor propagation; it does not weaken the Application authorization checks or rely on a client-supplied user id.
- The latest branch also provisions the dedicated runtime role before EF migrations so default grants apply to tables created by that migration pass; the Web PostgreSQL persistence fixture mirrors the same order. No legacy `beacon_app` password or live production database was changed.
- CI #1837 had a WebTestFactory teardown failure; `e080d75` fixes the factory shutdown order. A fresh exact-head matrix is required after these actor-propagation changes.

## 2026-11-30 — final historical-path reconciliation and runtime-role verification

### PR #97 source-path accounting

- The source PR #97 changed 315 paths. The original reconstruction commit changed 249 of those paths, leaving 66 source paths without a dedicated diff at that checkpoint (65 source files had diverged from current `main`; one source test file already existed in `main`).
- Compared the complete source PR #97 file manifest with the current PR #255 manifest. 61 of the 66 initially omitted paths are now present as changed paths in the current integration branch after the follow-up actor propagation, authorization, tenant-scope, security, test and localization work.
- The five remaining source paths are intentionally unchanged in PR #255 and their current feature-branch blob SHAs exactly match `main`:
  - `ProjectBeacon.API/Endpoints/MilestoneEndpoints.cs`
  - `ProjectBeacon.Application/Milestones/MilestoneCommands.cs`
  - `ProjectBeacon.Application/Milestones/MilestoneQueries.cs`
  - `ProjectBeacon.Web/Features/Tasks/TaskDialog.razor`
  - `ProjectBeacon.Web/Features/Tasks/TaskReviewNotesPanel.razor`
- Inspected the source PR patches for those five files. Current `main` already contains the authenticated actor propagation from the source patch, plus newer protections: explicit project-scoped milestone routes/queries, Owner/Admin checks, post-lock authorization revalidation, release-candidate mutation guards, and task content-revision concurrency. `TaskReviewNotesPanel` uses the current authenticated actor and expected content revision. No stale source version was copied over these exact current-main implementations.
- Result: all 315 historical source paths are accounted for at path level (310 now have an integration-branch diff; five are exact current-main equivalents). This is a conflict-aware reconciliation, not a claim that every old source hunk was copied verbatim.

### Focused authorization review

- Milestone create/read/list paths pass a verified actor and enforce project-scoped authorization. Existing milestone mutations serialize on the project mutation gate, reload after locking, re-check authorization, and apply the Release candidate guard before updating/deleting/closing/reopening.
- Decision create/propose/list/read handlers require an actor; project membership or the bound ContextRead capability gates proposal/read paths. Accept/deprecate/supersede require a Human Owner/Admin and authorize against the decision's actual owning project. The API routes use the authenticated actor; no permission check was weakened to make the integration compile.
- The remaining control-plane limitations are operational/product acceptance items listed in `docs/saas-operator-foundation.md`, not silently treated as completed.

### Runtime-role cutover test

- Production Compose/Kubernetes use `beacon_runtime` with `NOSUPERUSER NOBYPASSRLS`; migration remains the separate `beacon` superuser. The one-shot migration entrypoint provisions `beacon_runtime` before applying schema migrations and grants existing/default table and sequence privileges.
- Web and Worker have no migration connection string or superuser password in their effective environment. Production serving hosts fail closed if the connected role cannot be verified or has `SUPERUSER`/`BYPASSRLS`.
- Legacy `beacon_app` is not altered by the production cutover and remains available through the rollback window. Existing operators must retain the password already stored in their initialized Postgres volume; changing `POSTGRES_PASSWORD` in an environment file does not itself rotate that database password.
- Updated the end-to-end PostgreSQL RLS test to connect as the actual production role name `beacon_runtime`. It now reads `current_user`/role flags through `GetAppRoleStatusAsync` and asserts the exact role name, `NOSUPERUSER`, and `NOBYPASSRLS` before exercising cross-tenant select/insert/update/delete and unscoped access.

### Verification status

- CI #1846 completed successfully on Linux/PostgreSQL, Windows and macOS for exact HEAD `afbbcce7f52cbb5a2d62d6bad2acbf91d7a270a6`.
- Subsequent commits replaced the RLS test's local-role helper with an explicit `beacon_runtime` connection and added role-flag assertions. The run on the prior test revision was cancelled after the branch advanced; the latest exact-head CI must complete before treating this added coverage as verified.
- Current documentation commit is appended after the runtime-role test change. No production secrets, database, customer records or deployment were changed.
- PR #255 remains Draft and unmerged. Owner-side DNS/TLS/browser checks, Docker socket/log behavior on the VPS, and a disposable-database upgrade/rollback smoke test remain required.

## 2026-11-30 — exact-head cross-platform CI #1850

### Verification

- Exact tested HEAD: `a880a4818ffac530dae5f4794d7e167b9746ceff`.
- CI run #1850: [46482561050](https://github.com/vitalyKl/ProjectBeacon/actions/runs/46482561050) completed successfully on that exact HEAD.
- Linux/PostgreSQL passed the release-workflow permission and manifest checks, the deployment credential-isolation gate, Restore, Build, EF no-pending-model-changes, API, Application, CLI, Domain, Infrastructure, Web and Worker test modules, TRX reporting/guards and formatting.
- Windows and macOS passed Restore, Build, EF no-pending-model-changes, all seven test modules, TRX reporting and formatting. PostgreSQL-only integration tests are intentionally skipped in those two platform lanes.
- The Linux API suite includes the end-to-end `beacon_runtime` RLS test. It asserts the connected PostgreSQL role is exactly `beacon_runtime`, `rolsuper=false`, and `rolbypassrls=false`, then exercises cross-tenant read/write boundaries.
- The deployment gate verifies the effective Compose environment gives Web/Worker only a password-bearing `beacon_runtime` connection, keeps `POSTGRES_PASSWORD` and `ConnectionStrings__Migration` out of serving containers, and reserves the migration/superuser connection for the one-shot migrate service. It also checks the Kubernetes `beacon-web` / `beacon-migrate` Secret split and mounts.
- The one-shot production entrypoint bootstraps the `beacon_runtime` role before applying EF migrations. It then verifies the runtime role and persisted data-protection key ring before exiting. Production Web/Worker serving processes do not auto-run schema migrations and fail closed if the connected role cannot be verified or has `SUPERUSER` / `BYPASSRLS`.
- The source PR #97 / integration PR #255 path reconciliation is complete at the path level: 315 source paths are accounted for; 310 have a current integration-branch diff and five are unchanged exact current-`main` equivalents whose newer actor/scope/revision protections were verified against the source patches.

### Remaining blockers and release decision

- PR #255 remains Draft and unmerged. The green CI verifies repository code and deployment templates; it does not prove the real VPS environment is correctly configured.
- Owner-side validation is still required for the Control Plane DNS/TLS/browser flow, the live Docker socket/network/container-log path, and an upgrade/rollback smoke test against a disposable copy of the currently deployed PostgreSQL database.
- The operator must retain the password already stored in the initialized PostgreSQL volume; changing `POSTGRES_PASSWORD` in an environment file does not rotate the database role password. Keep the legacy `beacon_app` role through the rollback window. No live secret, database password, VPS, Kubernetes Secret, customer data or deployment was changed during this work.
- Payment provider checkout/webhooks/refunds/automated renewals, fiscal PDF generation/delivery, additional usage gates, individual data erasure/retention workflows and Kubernetes-native log access remain explicit product/operational gaps outside this alpha integration checkpoint.
- No merge, version bump or production deployment is authorized by this verification result.

## 2026-12-01 — independent Control Plane deployment

### Requirement

- The operator Control Plane should run in a separate container from the customer application so either application can be restarted, rolled out or fail without recycling the other process.

### Implementation

- Added explicit `BEACON_HOST_MODE=customer|control` behavior to `ControlHostMiddleware`. Customer mode accepts only the configured `BEACON_CUSTOMER_HOST` and hides every Control Plane route. Control mode accepts only `CONTROL_HOST` and the existing explicit operator route allowlist. Both modes allow only the `/health` probe outside their public host so Compose/Caddy and Kubernetes can monitor each process independently. Unknown modes and a missing customer host fail closed. Legacy `combined` mode remains the default for Development and existing unsplit environments.
- Added regression coverage for customer/control host isolation, rejection of a wrong upstream host, health probes and missing customer-host configuration.
- Docker Compose now runs separate `web` and `control-plane` containers from the same immutable image. Caddy routes `BEACON_DOMAIN` to Web and `CONTROL_HOST` to Control Plane, each with its own upstream health check and restart lifecycle.
- Kubernetes now has a standalone `beacon-control` Deployment and Service. Ingress routes the customer host to `beacon-web` and the Control Plane host to `beacon-control`. The control Deployment uses `maxUnavailable: 0` and a surge pod for rolling updates.
- Compose upgrade/rollback runs the Control Plane rollout and health check first while customer Web remains online, then rolls Web while the Control Plane remains online. Kubernetes `switch.sh` uses the same order before switching the blue/green customer Service.
- Extended the deployment topology gate to assert the two Compose host modes, separate Caddy upstreams, separate Kubernetes Services and the distinct Control Plane Deployment. Release verification now checks the public Control Plane health endpoint as well as customer Web health/version.

### Shared dependencies and limits

- The two applications remain separate Web processes using the same immutable image and shared Postgres database/Data Protection key ring. The Control Plane also uses the existing OpsAgent for restricted container-log access. A shared database, key-material or OpsAgent outage can still affect both; this change isolates application process restarts and application-level failures, not common infrastructure.
- No customer/API route, operator authorization rule, tenant boundary, migration policy or runtime database role was relaxed to achieve the split.
- No live DNS/TLS, VPS Compose file, Kubernetes Secret or production deployment was changed.

### Verification status

- Added middleware and topology regression tests; an exact-head Linux/PostgreSQL + Windows + macOS CI run is required before accepting the split.
- The previous CI #1851 passed all three platforms on the pre-split head. It is not evidence for these new changes.
- Owner-side DNS/TLS and browser smoke checks remain required after the separate container is deployed.

### Follow-up — protect client-side Blazor navigation

- A separate Deployment is not sufficient if a route change inside an already-connected Blazor Server circuit bypasses the HTTP middleware.
- `ControlPlaneHostGuard.IsRouteAllowed` now enforces the active deployment mode and reuses the exact static route predicates from `ControlHostMiddleware`; it does not maintain a second independent operator allowlist.
- `Routes.razor` checks the current host and path before rendering any matched route and also guards the NotFound layout. A circuit on the Control Plane host cannot render customer pages; a circuit on the customer host cannot render operator routes.
- Added customer/control/combined-mode route tests, including wrong-host, unknown-mode and missing-customer-host fail-closed cases.
- The HTTP middleware remains authoritative for fresh requests, API routes, static files and WebSocket negotiation. The circuit guard covers subsequent in-circuit navigation.
- This follow-up supersedes the earlier “host mode only” verification note: exact-head CI must include both middleware and Web route-guard tests.

### Follow-up — distinguish and observe the independent Control Plane process

- Added `PlatformServiceKind.ControlPlane`. The Web host now emits a ControlPlane heartbeat when `BEACON_HOST_MODE=control`, while the customer host continues to report Web. Existing rows remain compatible: heartbeat service names are stored as strings and no schema migration is required.
- The Operations page labels Customer Web and Control Plane independently.
- Added Control Plane to the restricted container-log target enum and exact Compose-service allowlists in the operator client, OpsAgent and DockerLogProxy. DockerLogProxy still filters by the configured Compose project and exact `com.docker.compose.service=control-plane` label; its Docker socket remains read-only and isolated from both application containers.
- Added regression coverage proving that a Control Plane log request selects only the Control Plane Compose container and uses the dedicated `/internal/v1/logs/control-plane` route.
- The Web test run #1853 exposed only a test-fixture error in the route-guard theories: NavigationManager correctly refuses initialization when the target URL is on another origin from BaseUri. The fixture now initializes each scenario on the target URL's own origin. This models a fresh circuit on that host; cross-host navigation necessarily creates a new HTTP request/circuit.

## 2026-12-01 — independent Control Plane runtime and Kubernetes availability

### Runtime separation

- Verified the existing dedicated `control-plane` Compose service uses the same immutable Web image in a separate process/container, `BEACON_HOST_MODE=control`, its own 512 MiB memory limit and `restart: unless-stopped`. Caddy routes `CONTROL_HOST` only to `control-plane:8080`; customer traffic goes only to `web:8080`. Each upstream has an independent `/health` check.
- Verified the Kubernetes `beacon-control` Deployment and Service are distinct from the blue/green customer Web Deployment/Service, and the Control Plane host has its own ingress route. The release switch updates and waits for Control Plane readiness before swapping customer Web.
- These boundaries isolate application crashes, process restarts and independent rollouts. The database, Data Protection key ring and OpsAgent remain shared dependencies; this is not database high availability or multi-node VPS failover.

### Availability hardening

- Scaled the Kubernetes Control Plane from one to two replicas with preferred pod anti-affinity across nodes and a `PodDisruptionBudget` (`minAvailable: 1`). The rollout strategy remains `maxUnavailable: 0` / `maxSurge: 1`. Existing ingress cookie affinity remains required for Blazor Server circuits.
- Added `GET /health/live`, a process-only probe that does not query PostgreSQL. Kubernetes liveness now uses this endpoint; readiness and Caddy's upstream health continue to use `GET /health`, which verifies database connectivity. Customer Web blue/green pods use the same split so an outage in the shared database does not cause a liveness restart storm.
- Extended ControlHostMiddleware coverage to ensure both probes remain reachable through internal service names in customer and control host modes, and added an HTTP regression test for the process-only endpoint.
- Extended `verify-topology.sh` (already executed by CI and Release) to require two Control Plane replicas, the PDB, node-spread preference, DB-aware readiness and process-only liveness.

### Verification status

- No production DNS, ingress, Kubernetes Deployment, Compose stack, VPS or database was changed.
- Exact-head Linux/PostgreSQL, Windows and macOS CI must pass after these source/manifest changes. A real cluster dry-run and pod-failure drill remain owner-side rollout verification.

## 2026-12-01 — final historical source-path reconciliation and CI follow-up

### Historical source paths

- Reconstructed the source-change set from the exact PR #97 base tree and source head, then compared it with current `main` and the integration branch. The current PR's changed-file manifest contains 356 paths; the only five source PR #97 paths without a separate PR #255 diff are the Milestone API endpoint, Milestone command/query contracts, TaskDialog and TaskReviewNotesPanel.
- Fetched the exact PR #97 patches for all five paths and inspected their current-`main` implementations. Milestone routes already require authorization and Human actors, handlers resolve actors from the server context and recheck project membership inside the Application layer, and mutation coordination retains project locking, content revision and Release immutability protections. TaskDialog and TaskReviewNotesPanel already resolve the authenticated actor from the current principal and pass it to the relevant handlers.
- These five paths need no stale source-branch copy. Their current-`main` implementations are retained as equivalent or stronger replacements. This closes the filename-level 65-path reconciliation noted at the initial checkpoint; it does not claim that every historical source hunk was copied verbatim.
- Aligned the Operations UI and Compose runbook with the existing Control Plane container-log target, so the operator-visible allowlist explicitly includes Web, Control Plane, Worker and Migrate.

### Exact-head CI #1855

- Run #1855 on `903746f04f3b151c3cef4e4ebee5ca28bff18ba2` passed the full macOS matrix and the full Linux test modules, TRX guards and formatting checks. The Linux job also passed the new Control Plane/Kubernetes deployment topology gate.
- Windows passed Build, EF model check, API and the remaining CLI/Domain/Infrastructure/Web/Worker modules. Its single Application test failure was `CodeIndexTests.GetChangedFiles_OutsideGitRepository_Fails`: the assertion passed, but the test's cleanup threw `IOException` when Windows antivirus/minifilter still held a handle in the temporary workspace.
- The failing test now uses the suite's existing best-effort `DeleteWithRetry` cleanup helper, with a comment documenting the Windows handle-lock scenario. This changes only test cleanup; it does not relax assertions or product behavior.
- A fresh full cross-platform CI run is required on the resulting HEAD. PR #255 remains Draft and unmerged.

## 2026-12-01 — exact-head CI green and Control Plane availability verification

### Verification

- Exact-head CI #1856 ([run 46581043899](https://github.com/vitalyKl/ProjectBeacon/actions/runs/46581043899)) completed successfully on `5d0d9ed23c03043c5cf27dd1644fa4110dab19a0`.
- Linux/PostgreSQL passed the deployment credential-isolation/topology gate, Build, EF no-pending-model-changes, all seven test modules, TRX guards and formatting.
- Windows and macOS passed Build, EF model check, all seven test modules, TRX reporting and formatting.
- The previous Windows-only failure in #1855 was a test cleanup race, not a product failure: `GetChangedFiles_OutsideGitRepository_Fails` asserted the expected Git failure, but one-shot temp-directory deletion hit a transient Windows AV/minifilter file lock. The test now uses its existing best-effort `DeleteWithRetry` helper; the complete Windows Application module passed in #1856.

### Control Plane deployment boundary

- Compose runs the customer Web and the operator Control Plane as separate containers from the same immutable image, with separate host modes and Caddy upstreams. The Control Plane has its own 512 MiB memory limit and `restart: unless-stopped`; its private internal-network route is `CONTROL_HOST → control-plane:8080`. The customer hostname routes only to `web:8080`.
- Kubernetes runs the Control Plane as two pods behind the dedicated `beacon-control` Service/Ingress route. The Deployment prefers to spread pods across nodes, uses a PDB with `minAvailable: 1`, and rolls out with `maxUnavailable: 0` / `maxSurge: 1`. Existing ingress cookie affinity is retained for Blazor Server circuits.
- Liveness is process-only (`/health/live`); readiness continues to require database connectivity (`/health`). A PostgreSQL outage therefore removes pods from ready service without causing a process restart storm.
- This improves isolation from customer-Web process failures and from a single Control Plane pod failure/voluntary disruption. It is not full infrastructure HA: the single-VPS Compose deployment has one Control Plane container, and both deployments still share PostgreSQL, the Data Protection key ring and OpsAgent. Host/node or database failure remains a common failure domain.
- Production DNS/TLS/browser smoke tests, a real Kubernetes pod-failure drill and an upgrade/rollback test against a disposable copy of the deployed database remain owner-side acceptance work. No live environment was changed by this branch work.

### Remaining disposition

- Historical PR #97 path reconciliation is complete; the five unchanged current-main files were verified against their exact source patches and retained as stronger/equivalent implementations.
- PR #255 remains Draft and unmerged. No version bump, production secret rotation or deployment has been performed.


## 2026-12-01 — production Control Plane smoke-test corrections

### Findings reproduced from the production container

- The initial bootstrap had already completed. The persisted `IsAdmin` account was promoted to `SystemAdministrator` by the operator-role migration; the Control Plane correctly rejects a second bootstrap with HTTP 409. The bootstrap page now explains that initialization is complete and offers a direct route to operator sign-in.
- The operator and customer experiences still share the existing `Users` identity record, as documented above. Their authentication sessions remain separate: customer `BeaconAuth` and host-only Control Plane `BeaconControlAuth`. A separate operator credential store remains a product gap, not something implied by this hotfix.
- The production audit-page diagnostic reproduced a framework exception: Blazor `AuthorizeRouteView` cannot process component `[Authorize]` metadata that explicitly sets `AuthenticationSchemes`. The control-host-aware default `smart` policy scheme already selects `ControlCookie` for `control.projectbeacon.tech`; the eight Control Plane pages now use plain `[Authorize]` metadata. HTTP API endpoints keep their explicit control-cookie scheme requirements.
- The Control Plane heartbeat writer already emitted `PlatformServiceKind.ControlPlane`, but the original database check constraint allowed only `Web`, `Api`, and `Worker`. Added a forward migration to include `ControlPlane`; rollback removes Control Plane heartbeat rows before restoring the old constraint.

### Regression coverage and source-branch history

- The original source PR #260 temporarily had an HTTP test that signed in with the operator cookie and requested `/admin/audit`. That assertion was not carried into the clean mainline reapplication: the app disables prerendering for interactive routes, so a plain HTTP GET cannot prove the browser-side component render. PR #263 instead verifies that all eight component routes leave `AuthenticationSchemes` unset; this protects the host-aware default-scheme selection but is not a browser-render test.
- The current PR #263 adds an API test asserting a second bootstrap attempt returns HTTP 409 after the first administrator has been created, and extends the fresh-database migration test to insert a `ControlPlane` heartbeat after applying all migrations.
- Source-branch CI #1875 passed, but that run does not apply to the new mainline branch. PR #263 exact-head CI #1893 subsequently passed on Linux/PostgreSQL, Windows and macOS. Production browser verification remains unverified and must follow VPS deployment.



## 2026-12-02 — rebase of production Control Plane corrections

- Rechecked the open follow-up PR #260. Its exact source head `c7635ca88c7b50233a6e8df37bf4a293ea2f20bc` had a successful CI #1875 on Linux/PostgreSQL, Windows and macOS, but the branch had diverged from current `main` (15 commits ahead, 2 behind). It was not merged.
- Created a clean follow-up branch from current `main` at `4f9bb7694d3a075ad00688d3c9e82a5a069d8fd4` and reapplied the twelve application/test/migration files from the Control Plane correction. The PR comparison contains those 12 code files plus this journal (13 changed files total), with zero commits behind `main`.
- Opened [PR #263](https://github.com/vitalyKl/ProjectBeacon/pull/263) as a ready-for-review PR and merged it by squash into `main` as `2dc43f4212544c69ba21fee1b33d6b669ac5761c` on 2026-12-02. The final code head `a5100f11fdeda11594c378f5e70bf647ae916598` passed exact-head CI #1893 across Linux/PostgreSQL, Windows and macOS. CI #1875 belongs to the superseded source branch and is not used as evidence for PR #263.
- The eight Control Plane Razor routes now use plain `[Authorize]`, allowing the host-aware default authentication scheme to select the operator cookie. A forward EF migration permits `ControlPlane` heartbeat rows; its rollback deletes those rows before restoring the previous constraint. Tests cover fresh-database migration, repeated bootstrap, cookie separation and component authorization metadata.
- Remaining post-deployment acceptance work: real VPS DNS/TLS and browser verification of `/admin/audit`; live ControlPlane heartbeat observation in Operations; restricted Docker-log path verification against the deployed DockerLogProxy; and disposable-database upgrade/rollback validation. These checks require the updated image to be deployed and are not represented as completed by CI.


## 2026-12-02 — PR #263 merged; deployment acceptance follows release

- PR #263 merged into `main` as `2dc43f4212544c69ba21fee1b33d6b669ac5761c` after exact PR-head CI #1893 passed on Linux/PostgreSQL, Windows and macOS.
- The remaining VPS checks are post-deployment acceptance, not pre-merge blockers: browser sign-in and `/admin/audit`; Operations ControlPlane heartbeat; restricted DockerLogProxy access; and forward/rollback migration validation on a disposable database.
- The previous published release is `v0.7.5.14`; the next four-component patch release is prepared separately as `0.7.5.15`. Its tag will run the protected release workflow, which handles image build/scan and VPS Compose rollout. This log does not claim that deployment or the post-deployment checks have already happened.
