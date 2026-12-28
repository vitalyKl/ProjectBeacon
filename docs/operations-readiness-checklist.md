# Operations Readiness Checklist (alpha)

Status date: 2026-12-17. The local subset of operational drills was executed on a
disposable PostgreSQL 16 instance with a local Web host and Worker process; evidence
for each drill is recorded in `product-functionality-audit-journal.md` under the
matching dated entry. Items that require the production-shaped VPS environment stay
pending operator access.

Drill environments are disposable and credential-free by design: nothing in this
document or the drill scripts carries real secrets.

## 1. Migration lifecycle — GREEN (local, 2026-12-17)

- [x] Fresh database applies all 85 migrations; `dotnet ef migrations has-pending-model-changes` reports no model drift.
- [x] Rollback drill: two steps back removes `ReadinessChecks` and `TaskReviewerAssignments` together with their RLS policies (0/0 rows and policies remain).
- [x] Forward re-apply restores the identical final state (85 history rows).
- [x] Upgrade path drill: rolled back to the September schema (16 history rows), then updated to latest — final state identical to the fresh-apply state.
- [x] App-role bootstrap: `beacon_app` created non-superuser, non-`BYPASSRLS`, with grants over the table set.
- [ ] Repeat against a production-shaped database with backup/restore rehearsed (VPS, pending access).

## 2. Expired-record purge rehearsal — GREEN (local, 2026-12-17)

- [x] A trashed project with `PurgeAtUtc` moved into the past is purged by the Worker's first cleanup tick ("Permanently purged 1 projects after their 30-day recovery window").
- [x] FK-safe delete order exercised end to end: TaskDependencies → RemoteLandingProofs → ReleaseCandidateSnapshots → Milestones → Decisions (superseded-link fix first) → ContextSections → Constraints → ApiTokens → Tasks (hotfix/port link fix first) → Releases → WorkstationCommands → Projects with the revision concurrency guard.
- [x] Pre-delete guards evaluated: active workstation commands, live pipeline sessions, streaming chat sessions, external context references.
- [x] Organization, user and org-membership rows retained after the purge.
- [ ] Repeat with live pipeline/chat workstations attached to confirm the guards skip rather than purge (VPS or a seeded workstation, pending).

## 3. Trash / Restore browser acceptance — GREEN (local, 2026-12-17), 7/7 checks

Script: `tests/playwright/acceptance/trash-restore-matrix.js` (Playwright, chromium).
Env: `BEACON_ACCEPT_BASE` (default `http://localhost:5093`), `BEACON_ACCEPT_LOGIN`
(default `admin`), `BEACON_ACCEPT_PASSWORD` (required). Screenshots land in
`tests/playwright/out/acceptance-trash-restore/` (gitignored).

- [x] Cookie login reaches the app.
- [x] Project-creation wizard shows the administrable-Org selector (#401) with the seeded Org.
- [x] Project creation succeeds (this check caught the defect below).
- [x] Delete moves the project to Trash with a 30-day purge deadline.
- [x] Trash lists the project with its Organization column.
- [x] Restore returns it to the active list and empties Trash.
- [x] A second delete leaves the project in Trash (purge-drill input).

Defect found and fixed by this drill: `CreateProjectHandler` opened its
entitlement-capacity transaction outside the EF execution strategy, so project
creation failed on PostgreSQL under the production `EnableRetryOnFailure` options
("NpgsqlRetryingExecutionStrategy does not support user-initiated transactions").
The fix wraps transaction + advisory lock + quota evaluation + project write +
commit in `CreateExecutionStrategy().ExecuteAsync`, preserving the lock-until-commit
semantics; regression test
`ExecutionStrategyPostgresTests.CreateProject_CapacityTransactionPath_Succeeds_UnderRetryOptions`.
Follow-up review fixes in the same wave: an at-most-once insert guard across strategy
retries (the project row commits on a separate connection before the capacity
transaction commits), and a fresh capacity context per attempt so a re-entered count
cannot run under reset RLS tenant GUCs and silently bypass the project limit.
Verification gap recorded: the guard's re-entry branch is inspection-verified, not
execution-verified (connection-level fault injection needed); the residual
ambiguous-commit window and a DB-level idempotency key on the project write stay as
follow-ups.

Defect found and fixed by the P1.5 tenant-rebind E2E re-run (2026-12-28): the three
project-membership transaction handlers (`AddProjectMemberHandler`,
`ChangeProjectMemberRoleHandler`, `RemoveProjectMemberHandler`) opened their transactions
outside the EF execution strategy, so membership add, role change and revoke returned 500
on PostgreSQL under the production `EnableRetryOnFailure` options (same defect class as
audit item B1). Each handler now wraps its whole unit in
`CreateExecutionStrategy().ExecuteAsync` with `ChangeTracker.Clear()` on re-entry, and the
regression test `ExecutionStrategyPostgresTests.RemoveProjectMember_TransactionPath_Succeeds_UnderRetryOptions`
pins the revoke path against real Postgres.

Defect found and fixed by the same P1.5 re-run (second part): cookie-login issued the auth
cookie without project/org claims. The login-time tenant lookup ran on a request connection
that was already open with fail-closed RLS GUCs (the connection interceptor only re-applies
them on open), so RLS masked every membership row. Circuit revalidation could then not
distinguish a revoked user from a tenant-less onboarding user at circuit open — the shell
binds the scoped tenant later — and the open-time sign-out flip never fired: a revoked
user's fresh /board load rendered instead of redirecting to /login (S3b). cookie-login now
re-applies the unscoped RLS session before the lookup, and CircuitTenantRevalidation falls
back to the principal's project_id/org_id claims while the scoped tenant is unbound, so an
open-time revalidation still signs out a circuit whose claimed membership no longer exists.
P1.5 is green 4/4 again.

Third defect of the same re-run, exposed by the chat suite: once cookie-login actually
issued project_id/org_id claims, TenantIsolationMiddleware counted the claimed org as an
explicit organization selection, which required an OrgMember row. A project-only member
(no OrgMember) was fail-closed on direct HTTP requests - the chat SSE endpoint
(/v1/chat/sessions/{id}/events) 404'd on its own seeded session. The middleware now
accepts membership in a project of the claimed org as the tie, matching
CurrentProjectLookup and circuit revalidation; a claimed org without any membership stays
fail-closed, and header-selected orgs keep their validated behavior. Chat is green 5/5.
Operational note: repeated E2E runs burst past the default 5-logins-per-60s IP window
(429 -> /login?error=rate_limited); raise RATE_LIMIT_PER_WINDOW for a dev session that
runs several suites back to back.

Provisioning note: an organization needs an active operator entitlement grant
containing the `core` feature to create projects (`EvaluateAsync` reports
`entitlement_missing` otherwise). The drill seeds the grant via SQL as a simulation
of operator provisioning during the SaaS alpha; org creation itself remains
operator-only by design.

## 4. Control Plane operational drills — PENDING operator access

- [ ] Bootstrap and control-host gating re-verified on the real control host (verified locally through Host-header API calls against `ControlHostMiddleware`).
- [ ] Migration drill on the production-shaped database with backup/restore.
- [ ] Worker cleanup/recovery alerting and monitoring surface reviewed.
- [ ] Purge drill with live workstations attached (see §2).

## Recorded observations (not blockers)

- Blazor Server circuit lifecycle: `ObjectDisposedException (IServiceProvider)` thrown
  from `MainLayout.BindShell` / `ChatDock.ReloadWaitingTasks` during render and
  background reloads after login; contained by `UiNotificationService` and the
  ChatDock retry, page recovery observed, recurred across every drill run. Needs its
  own investigation item.
- The Worker drill instance reported `Hosting environment: Production` despite
  `ASPNETCORE_ENVIRONMENT=Development`, and `StaleCommandRecoveryService` requires
  `DATA_PROTECTION_KEY` outside Development. Drill-environment gap, not a product
  defect; the cleanup service itself is not environment-gated and ran normally.
- Execution-strategy wrapping audit (2026-12-17): 41 wrap sites vs ~60
  `BeginTransactionAsync` sites. Candidates without a visible wrap, recorded as
  follow-ups: `OperatorRoleAdminService`, the `LoginHandlers` registration path,
  `TotpHandlers`, `BillingInvoiceAdminService`, `BillingPlanAdminService`,
  `InviteHandlers`, `OrgMemberHandlers`, `ProjectMemberHandlers`,
  `PipelineControlHandlers`, `TaskWorkspaceHandlers` (uncertain). `CreateProjectHandler`
  was the one reached by this wave's drills and is fixed; the rest are low-traffic or
  operator paths and need the same audit before any of them is trusted under the
  retrying strategy.