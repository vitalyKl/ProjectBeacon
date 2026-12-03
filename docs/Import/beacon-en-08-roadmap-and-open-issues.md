# ProjectBeacon — roadmap and open issues

**Historical snapshot — 8 November 2026, v0.7.5.2.** This file records statuses from that date only. Its Open/Done lists are not the current backlog and must not be used to infer current implementation. Current code, tests and the dated product audit at `docs/product-functionality-audit-and-reorganization-plan-2026-12-04.md` take precedence. Build, tests and CI were not run for this historical snapshot. Authoritative roadmaps: `ProjectBeacon-master-roadmap-v1.md`, `ProjectBeacon-Hardening-Roadmap-Updated-2026-10-10.md`, `ProjectBeacon-code-review-roadmap-v3.md`, `ProjectBeacon-ui-ux-review-roadmap-v1.1.md`, `saas-operator-foundation.md`.

## Done (verified from docs/commits)

- Security hardening: atomic command claim, delivery contract, stale-lease recovery, agent-token shell-command ban, RLS tests on real migrations, circuit tenant rebinding, `Secure` cookie, explicit trusted proxies, role guard for `beacon_app`, data protection key split with v1→v2 migration.
- Concurrency: `StateRevision` CAS for `finish_work`, atomic completion and pipeline reports, race-safe workstation completion.
- Runtime: native harness is the only runtime (OpenCode retired); command policy, worktree isolation, env allowlist.
- Pipeline: preflight state, `LastActivityAt`/`FailureReason`, server-driven actor queue, Planner wake, auto-launched review, failure handling for Actors, 75-minute lease and no-progress timeout.
- Task workspace, built-in and user-overridable agent profiles with immutable snapshots, task attachments in PostgreSQL.
- SaaS foundation: invite-only registration, account access revocation (A0), append-only audit foundation (A1/A2) with instrumentation of API tokens, project and organization invitations, membership and invitation registration, database-backed `IAdminGate`, billing/entitlement/registration contracts.
- Contracts: operation and command catalogs, typed dispatchers, stable error codes, typed MCP server descriptors, model role-binding authorization parity.

## Open

**Operator and SaaS**
- Operator console UI and alpha onboarding (create organization, invite owner, grant/renew/revoke alpha access, customer search) — first customer-alpha acceptance milestone; not started.
- Elevation / step-up authentication (TOTP) for operator mutations; recovery codes for TOTP.
- Audit coverage: org and project lifecycle, device lifecycle, other account/password operations, denied attempts; audit view, export, retention.
- Error events, service heartbeats, operator log access (ADR-023, ADR-024).
- Entitlement and billing persistence, enforcement, provider selection and adapter, owner billing page, Alpha → Production conversion (ADR-025); approval-request and verified-email registration modes (contracts only).
- Data lifecycle: export, deletion, retention.

**Pipeline and agents**
- Pending subtask cancellation (no "cancelled" status).
- Eval measurement of profile instructions and of workspace-check compliance on the owner's models.
- Provider-specific pipeline spawning for non-`LlamaCpp` backends (gated until an execution contract exists).
- Server-side enforcement of `AllowedMcpTools`/`AllowedPaths` and of `SessionDrive` (not implemented).
- Step 3.5 completion check: progress file lists all commits as "not started" although the token schema exists; confirm C1 (MCP via API only), C3–C5 (device-issued, command-bound tokens), C7 (`beacon login`), C8 (docs).

**Security**
- Hardening blocks H5–H7, H10, H13; per-account rate limiting (H11); `REVIEW REQUIRED` rows in the authorization matrix (route policy as data, ADR-020).
- Release gate: two consecutive full green CI-equivalent runs are `NOT VERIFIED`.
- Attachments: antivirus, expiry, deduplication.
- Stronger isolation for agent commands (container or dedicated low-privilege account) if the threat model requires it.

**Contracts and code quality (7 Nov walk-through)**
- P0: typed command payloads, shared wire contract project, command descriptor (ADR-021).
- P1: MCP tool-name registry, route policy as data, error codes instead of text (many legacy `Failure(string)`), `TimeProvider` (about 81 direct `UtcNow`).
- P2: guarded-transition helper, typed `ActivityJson`, unified client options, recorded fixtures for external-process parsers, allowlist test for tenant bypass.

**UI (7 Nov audit; status not rechecked)**
- Text overflow (board card title, step rows, `.beacon-pre`), tables without stacked mode, `100vh` in dialogs, magic chat heights, raw Markdown on Dashboard/Reports, checkbox without accessible name, keyboard access to chat sessions, `app.css` size and duplicate rules.
- Task page redesign (single composite status, one primary action, "Now" block, stage timeline, workspace section placement) — partly delivered with the workspace UI; remainder not verified.

**Documentation drift to clean up**
- `README.md` says version 0.6.0; actual 0.7.5.2.
- `SECURITY.md` trust table still mentions OpenCode and links the hardening roadmap by an older name.
- `README.md` says the Worker recovers stale command leases while `AGENTS.md` says it only expires sessions, tokens and invites; align them.
- `ProjectBeacon-step-3.5-progress.md` is stale; `ProjectBeacon-own-harness-plan.md` and the design doc still describe OpenCode as an option.
- Add `CONTRIBUTING.md` and `CHANGELOG.md` (absent at the 15 Oct audit; not rechecked).

## Next (suggested order)
1. Operator console alpha onboarding (B1) on top of the gate, revocation and audit foundation, plus elevation.
2. Remaining audit instrumentation, then error events and heartbeats (B4).
3. Contract P0 items before new command kinds or further harness work.
4. Commercial conversion (B2/B3) once product, commercial and legal decisions are made; provider adapter last (B5).
5. Documentation drift clean-up and a verified two-run green CI release gate.

## Owner decisions still needed
Billing provider and legal entity; plans, limits and commercial units; unpaid-access policy; retention periods; need for a free tier; log solution (external stack or ops agent); where the Worker runs in production; whether to keep Support/Billing/Auditor roles as separate assignable roles; mandatory operator TOTP from day one.
