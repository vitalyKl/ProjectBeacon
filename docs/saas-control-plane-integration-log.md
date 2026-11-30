# SaaS Control Plane integration log

**Status:** In progress — integration checkpoint, not merge-ready  
**Implementation branch:** `integrate/saas-control-plane-mainline`  
**Pull request:** [#255 — Reintegrate SaaS Control Plane on current main](https://github.com/vitalyKl/ProjectBeacon/pull/255)  
**Base:** `main` at `dc09dac95087f1bf45157af73ef77a87cf48f56b`  
**Source:** PR #97 at `8f3834e413921516edcaca0d8517579d7e19f659`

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
