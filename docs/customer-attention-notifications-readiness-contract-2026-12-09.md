# Customer Attention, Notifications and Readiness — verified contract proposal

Status: design proposal; no runtime behavior or schema changes are included.

This document closes the source inventory for Phase 6 of the product-functionality audit. It deliberately separates immediate UI feedback, durable user attention and security/operator audit evidence. Readiness diagnostics are a fourth concern and must not silently become a notification or an execution gate.

## 1. Verified current behavior

| Existing surface | What it owns | What it does not provide |
|---|---|---|
| IUiNotificationService / UiNotificationService | Transient Snackbar feedback for an operation in the current UI circuit, including localized failures and diagnostic IDs | No durable record, recipient, unread state, cross-device feed or delivery retry |
| Proposal Inbox (/inbox) | Project review workflow for Proposals, conflicts, proposed Decisions/Constraints and legacy Context drafts | Not a general notification store; each source retains its own authorization, revision and action semantics |
| Inbox summary in MainLayout | A project-scoped count assembled by GetProposalInboxSummaryHandler; current handler requires ProposalProjectAuthorization.CanWriteAsync | Does not count pipeline waits, workstation health, release delivery or account/billing attention; it is not per-user notification state |
| Pipeline Activity (PipelineActivityV1) | Durable, versioned workstation activity snapshot including text/tool parts and interactive forms | Is task/session execution data, not a notification payload; its body/tool fields must not be copied to a user feed |
| Pipeline Pending Forms / ListWaitingPipelineTasksHandler | Locates sessions in WaitingForUser that contain at least one unanswered form and renders task/session pointers in Task Detail/Chat surfaces | Recipient is the direct ProjectMember who owns the non-revoked workstation bound to the exact ProjectRuntime used by the session. The list also requires the ProjectRuntime binding to remain attached and the project/task/session pair to be valid. A disconnected workstation remains the intended responder and must reconnect before answering. This resolves the prior mismatch with ReplyPipelineFormHandler; no durable notification feed/event producer exists yet. |
| Workstation heartbeat/probe and device command status | Device availability and execution diagnostics in Workstations/Agents/Task Detail | A device heartbeat is not proof that a provider or MCP server is healthy; a command row is device-scoped and RequestedByUserId may be absent on older/system-generated commands |
| AuditEvents | Append-only security/operator evidence, with allowlisted metadata and explicit audit retention | Not a customer activity stream or notification source. It may contain IP, User-Agent and TraceId, and intentionally excludes prompt/task/context/code content |

The UI design contract explicitly says not to add a notification bell until a real notification source exists. Keep that rule: do not surface a decorative bell or label Snackbar feedback as a notification center.

## 2. Required separation of concepts

### 2.1 Transient operation feedback

Keep IUiNotificationService as the immediate result of the action currently being performed. It has no durable read/dismiss semantics and should not be inserted into a notification table. A successful/failed operation should continue to update its source screen and show a Snackbar where useful.

### 2.2 Actionable user attention

A durable notification is a per-user pointer to a current source record that may need that user's attention. It is not a copy of the source record and is not an alternate action workflow.

A notification item may contain only:
- recipient UserId;
- event/category code from a closed allowlist;
- source kind and source identifier;
- optional source revision/state revision used for idempotency and stale-item detection;
- OrgId and optional ProjectId for tenant partitioning and diagnostics;
- creation time and per-recipient read/dismiss timestamps;
- optional expiry/resolution metadata only after a product retention rule is approved.

Do not store copied proposal rationale, decision bodies, task descriptions, pipeline transcript, tool input/output, command payload/result, provider response, credentials, local paths, IP, User-Agent or TraceId in a customer notification.

A source reference is not authorization. Every source open/action must re-run the source's ordinary Application authorization and load its current state. If the source was deleted, expired, resolved or is no longer visible to the recipient, the feed must not leak its old content or allow a stale action.

### 2.3 Security and operator audit

Keep AuditEvents append-only and separate. A customer feed must never query raw AuditEvents or infer that an audit record is safe because it is project-scoped. Security evidence has its own access policy, retention and privacy boundary.

## 3. Source and recipient inventory

Recipient assignment is a product/security contract, not a broadcast rule. “All project members” is not a safe default.

| Candidate source | Existing source of truth | Recipient rule that must be implemented and tested before enabling an event |
|---|---|---|
| Proposal awaiting review / conflicted proposal | Proposal status, source revision, author identity and Proposal Inbox handlers | Use the same exact project membership/Owner/Admin policy as the specific Inbox action. Do not send Decision/Constraint/Milestone governance items to a broader audience than their review permission allows. Exclude expired/resolved/superseded sources. |
| Proposed Decision / Constraint / Context draft | Decision/Constraint/ContextSection state and the existing governance/review handlers | Re-evaluate the exact source's read/review permission. Decision/Constraint approval is manager-only where the Application handler requires Project/Administer; ordinary membership is not approval authority. |
| Pipeline form waiting for a human | PipelineSession status and the matching PipelineActivityV1.Forms entry | Recipient is the direct ProjectMember who owns the non-revoked workstation in the session activity and whose device remains attached to the exact ProjectRuntime. The waiting list returns only sessions with at least one unanswered form and a valid project/task/session/device binding. An offline device remains the intended responder but must reconnect before the answer command can be enqueued. Never copy form fields/answers or activity transcript into the feed. |
| Workstation command failed/cancelled | WorkstationCommand status and completion metadata | Prefer the authenticated RequestedByUserId when it is present and still enabled. For legacy/system commands without a requester, do not guess a recipient from project membership; define a device-owner or operator policy per command kind first. Never include PayloadJson/ResultJson/Error wholesale. |
| Workstation offline / probe or runtime degraded | DaemonDevice heartbeat and Probe result | Device owner is the default recipient. A project administrator may receive only a sanitized project-runtime availability signal when the owner has explicitly attached that device to the project. Do not expose host telemetry, local root, machine identity, credentials or another user's personal workstation diagnostics. |
| Release candidate verified / publication failed / deployed | Release and immutable Candidate/Publication evidence | Define the subscribed audience and role boundary first. Publication state is not identical to task completion; use Release's authoritative state and exact candidate/deployed SHA. A notification must not create a second Publish/Retry action; link to Roadmap's existing Release workflow. |
| Invitation accepted/expired | OrgInvite/ProjectInvite lifecycle and inviter identity | Notify only the inviter/authorized invite manager and only when a reliable recipient identity exists. Project invite acceptance must not imply Org invite acceptance or Org role consent. |
| Billing/entitlement action required | Workspace subscription/entitlement and invoice records | Notify only the user(s) with the explicit billing role/payer authority. Do not expose invoice or payment metadata to ordinary Project Members. Manual operator-entered receipt references are not verified fund collection. |

### Source identity facts verified against current code (2026-12-14)

These are implementation facts, not approval of any recipient policy:

- **Workstation commands:** `WorkstationCommand` persists `DeviceId`, optional `ProjectId`, nullable `RequestedByUserId`, kind/status and lifecycle timestamps. The requester is set from the authenticated user for ordinary user-initiated enqueues. Release Prepare, VerifyLanding and PublishRelease also create their exact command rows with `RequestedByUserId = Actor.UserId`. For a command-specific completion event, that exact command row is the only reliable initiating-user reference; older/system commands may have no requester. A project ID does not imply that every project member is a recipient.
- **Workstation ownership and diagnostics:** `DaemonDevice` persists its owner `UserId`, `LastHeartbeatAt`, `RevokedAt`, `ProbeJson` and `WorkstationJson`. Online state is derived from a 45-second heartbeat window and revocation state. Probe/workstation JSON is diagnostic input, not a notification payload; owner-only detail remains separate from any explicitly approved sanitized project-availability signal.
- **Release transitions:** `Release` persists preparation/publication state, revisions, pinned device and command IDs, Candidate identity, sanitized failure summaries and immutable deployment proof. The Release aggregate itself does not store a general notification audience or initiating UserId. Prepare/Verify/Publish completion handlers validate the exact queued command, pinned workstation and evidence, then write `AuditEvent` as a Worker actor. A specific command's `RequestedByUserId` can be resolved through its exact stored command ID, but raw AuditEvents are not a customer feed and this does not authorize project-wide publication broadcasts.
- **Invitations:** OrgInvite and ProjectInvite persist OrgId/ProjectId, normalized email, role, status, nullable `InvitedByUserId`, `AcceptedAt`, creation/expiry timestamps and a token hash. They do not persist a recipient UserId; the invitee is represented by email. A reliable actor recipient may exist for the inviter, but there is no user-recipient identity on the invite row itself.
- **Billing:** The provider-neutral `BillingInvoice` view is organization-scoped and has no payer UserId. The underlying invoice row's `CreatedByUserId` and billing-ledger `ActorUserId` describe the operator/actor who performed a billing mutation, not the workspace payer or an intended customer recipient. The current customer invoice service is read-only and restricts access to active Organization Owners/Admins; that access gate is not proof that every Owner/Admin should receive every billing event.

Consequently, a future command-result event could be evaluated for the exact `RequestedByUserId` when present, while device-health, invitation, release-subscription and billing recipients still require their own explicit per-source contract. Missing requester/recipient identity must remain “no recipient”, not a guessed broadcast.

The initial implementation should select one narrow source family (for example, Inbox review items) and prove recipient calculation, idempotency and source authorization before adding additional event types.

## 4. Persistence and lifecycle proposal

A candidate implementation may use a recipient-scoped table plus a transactional outbox, but schema design remains blocked on the decisions below. The following invariants are required regardless of table shape:

1. Per-recipient uniqueness. Repeated processing of the same source transition must not create duplicate feed rows. Use a deterministic idempotency key derived from source kind/id, event code, source revision/state revision and recipient UserId; enforce it with a unique database constraint.
2. Transactional creation. If the source mutation and notification are in the same database transaction, stage the notification in the same unit of work. For external/asynchronous producers, use a durable outbox and an idempotent dispatcher; do not make a best-effort in-memory callback the only delivery path.
3. Per-user state. Read and dismiss are recipient-specific. Marking an item read must not resolve the source. Dismissing an item must not approve/reject a Proposal, answer a Pipeline form, acknowledge a Release or mutate any underlying workflow.
4. Source-driven resolution. The source remains authoritative. On list/open, detect whether the source is still action-required and visible. A stale pointer must become inert/hidden; it must never replay a previously valid action.
5. No global broadcast. Tenant membership does not imply project access. Derive recipients from exact source permissions and revalidate on every request.
6. Bounded reads. Use cursor pagination, a bounded page size, stable ordering and an unread count query. Do not load all user history in a customer shell render.
7. Privacy-preserving deletion. Project deletion/restore, account disable/erasure and Org membership changes must define how feed pointers are hidden, revoked or purged. Notification data must not keep deleted source content alive.

### Read versus dismiss

- ReadAt means the recipient has opened/seen the item.
- DismissedAt means the recipient no longer wants it in their active feed.
- Neither timestamp changes the source record.
- Actionable state is determined from the source record, not from an unread flag.
- A source that is no longer actionable may be shown in a separate history view only if retention and privacy rules permit it; otherwise remove the pointer after the approved retention window.

### Retention decisions still required

Do not invent a default expiry such as 30/90 days. The Project Trash 30-day recovery policy is not a general notification retention rule. Product/legal owners must decide:
- retention for actionable pointers after source resolution;
- retention for read/dismissed history;
- behavior when a user is disabled, leaves an Org, loses Project access, or requests account erasure;
- behavior when a Project is soft-deleted/restored/purged;
- whether system/security events are excluded completely (recommended) or represented by a separate sanitized customer-facing source.

## 5. Query and UI authorization

- Derive the recipient UserId from the authenticated actor; never accept an arbitrary UserId from a request body/query as the feed owner.
- List only the caller's notifications. Filter by exact OrgId/ProjectId where relevant and use standard EF query filters and PostgreSQL RLS.
- For every result, run the source-specific read/action authorization again before returning source metadata or allowing navigation/action.
- A stale notification must not disclose a title/snippet after the caller lost access. Return a generic “item unavailable” state or omit the entry.
- IgnoreQueryFilters is not a substitute for authorization; no unscoped cross-project source lookups in the customer feed.
- Keep Proposal Inbox as its existing review surface, Task Detail as the form/pipeline action surface, Roadmap as the Release action surface and Workstations as device diagnostics. The feed links into these screens; it must not duplicate their mutation buttons.
- The first UI surface may be a dedicated /attention route and a real unread count once the backend exists. The backend here includes the refresh path selected after the measurement in the next bullet; §9 step 6 and §10.9 govern the ship gate. Do not add a bell/badge before an authoritative source and recipient semantics are shipped.
- Refresh behavior (on navigation, bounded polling, circuit notification or push) must be selected after measuring current Blazor circuit behavior. Do not introduce a new SignalR/push channel merely to refresh a badge.

## 6. Readiness is a separate, non-blocking diagnostic

Readiness answers “is this user's/project's configured execution path ready?” It is not an actionable notification and must not stop task creation, task editing, chat or other normal work.

### Existing inputs

- Workstations: enrollment, heartbeat, Probe and local prerequisite/runtime diagnostics.
- Project Settings → Project Folder: actual project-to-workstation runtime binding.
- Agents: profile/template/mode, model registry, role bindings and runtime diagnostics.
- Provider Connections: configuration CRUD and safe secret-presence metadata; no provider Test/Verify health result is currently persisted.
- Project MCP definitions: project-side enabled/configured state.
- Workstation MCP consent/local approval and agent profile tool grants: additional independent gates on effective MCP access.

### Proposed diagnostic contract

- Run tests only after explicit user action, with an opt-in confirmation that explains which credential-owning workstation/provider will be contacted.
- Provider auth checks must run on the user/device that owns the credentials; never copy a member's credential to another user's workstation to make a shared project appear ready.
- MCP checks must respect Project Enabled, workstation/local consent and actor/profile tool grants. A successful transport handshake does not prove that the current task role is authorized to call each tool.
- Tests must be bounded, non-destructive and rate-limited. Use minimal authentication/initialization and list operations; do not execute arbitrary tools, run code, mutate repositories or create billable work unless the user explicitly confirms that specific test.
- Persist only sanitized metadata: status enum, failure category/reason code, tested-at, check version and safe target reference. Never persist or render secret values, provider response bodies, prompts, MCP tool results, command PayloadJson or raw exception messages.
- Invalidate last-tested state when endpoint/model/credential-presence, project MCP enabled state, workstation consent, device binding or profile grants change.
- Separate account-owned readiness from project-shared readiness. A user should not see another member's provider account health or private workstation telemetry. Shared project readiness may expose only the minimum sanitized capability/availability result needed to explain whether a project task can launch.

### Suggested readiness states

NotConfigured, NotTested, Checking, Ready, Degraded, Failed, BlockedByPolicy, Unavailable, Stale.

The checklist is explanatory, not an all-or-nothing gate. Each item must link to the authoritative configuration screen or workstation diagnostics surface.

## 7. Required decisions before schema or implementation

- Which event kinds are first-release actionable, and who exactly receives each one?
- Is a Proposal/Inbox event broadcast to all authorized reviewers or assigned to specific reviewers? There is no generic reviewer-assignment contract yet.
- Who is the intended responder for a Pipeline form when the pinned device belongs to a different Project Member? Align listing, recipient resolution and reply authorization before sending personal attention.
- Which command kinds can safely generate requester notifications, and what is the fallback where RequestedByUserId is null?
- Are Release/publication events personal to the initiator, sent to project managers, or delivered to an explicit subscription list?
- What are the retention/deletion rules for pointers after read, dismiss, source resolution, Project purge, Org access loss and account erasure?
- Should readiness results be private to the credential owner, shared as a sanitized project signal, or both with separate scopes?
- Which opt-in diagnostics may create provider cost or touch external services, and how is that consent recorded?
- Which refresh mechanism is justified for the first release?

## 8. Acceptance gates for the implementation phase

- Recipient resolver tests cover every enabled event kind and prove the audience derives from the source's exact authorization rule — review permission for Inbox sources, responder binding for pipeline forms: a membership-only fallback (a "project-wide broadcast" per §10.1) fails the gate even when the derived audience currently equals every project member.
- PostgreSQL runtime-role/RLS tests prove cross-Org and cross-Project notifications cannot be listed or opened.
- Removing Project/Org access immediately hides the affected source pointer even when a cached notification row remains.
- Duplicate event delivery creates one record per source transition and recipient.
- Read/dismiss state is isolated per recipient and never changes the source state.
- Source deletion, expiry, project soft-delete/purge and user disable/erasure have tested behavior.
- Pipeline form recipient tests prove that the selected user can actually answer using the bound device; no event is sent to a user who can see but cannot act.
- Readiness tests verify secret redaction, bounded/non-destructive behavior, credential-owner enforcement, consent enforcement and invalidation on configuration changes.
- No audit IP/User-Agent/TraceId, prompt, code diff, task content or workstation payload leaks into the customer feed.

## 9. Scope and implementation order

1. Close Search v1 and reconcile the feature/audit indexes.
2. Build an event-source/recipient matrix and resolve the Pipeline form responder mismatch before any new notification recipient is enabled.
3. Approve retention and erasure rules; then implement a minimal recipient-scoped notification reference plus transactional outbox and source reauthorization.
4. Add one event family at a time, beginning with a well-defined Inbox transition; retain the Inbox as its action surface.
5. Design readiness as a separate opt-in diagnostic surface, first for provider/MCP health, with tests on the credential-owning device.
6. Add the Attention UI only when a durable source, recipient, read/dismiss model and refresh path are actually shipped.

This proposal changes no runtime behavior, database schema, billing, audit retention, Control Plane permissions or workstation command protocol.

## 10. Approved decisions (2026-12-16)

The product owner approved the recommendations below after the audit-fix waves merged (PR #588/#589/#590). These decisions close the §7 questions for the first release; the command-policy and release-audience questions stay open until their families' waves (gated by the §3 per-source rules), and the refresh-mechanism question stays open until the §5 Blazor-circuit measurement is done. Schema and implementation still follow §9 order and the §8 gates. No runtime behavior, schema or permission changes are included by this section.

### 10.1 First-release event kinds and recipients

- Family 1 (first release): Proposal Inbox review transitions — proposals awaiting review, conflicted proposals, NeedsReview context drafts and Proposed Decision/Constraint items. Recipients derive from the exact review authorization of the source item at creation time: ordinary proposals and context drafts → holders of the Inbox review gate (every project member in current code); everything whose approval requires Project/Administer under its own approval handler → manager-only (Project/Administer): Proposed Decision/Constraint entities, gated by their Decision/Constraint handlers, and proposals targeting Decision, Constraint or Milestone or ContextSection delete, gated by ProposalReviewPolicy. The Inbox list shows all of them to every member while their approval is admin-gated. No broader audience, no new rights. A "project-wide broadcast" is an audience derived from tenant/project membership alone; an audience derived from a source's exact review permission is allowed even when it currently equals every project member, and the §8 resolver tests prove the derivation, not the absence of members.
- Family 2 (after the family-1 recipient-resolver and idempotency tests pass): Pipeline form waiting events. Recipient: the direct ProjectMember who owns the non-revoked workstation still attached to the exact ProjectRuntime of the session (the responder rule reconciled in the audit plan). A user who can see but cannot answer receives nothing.
- All other candidate sources (workstation command results, device health, release/publication, invitations, billing): no recipients and no events until the §3 per-source recipient rule for that source is turned into a tested resolver contract. These sources have no Inbox review gate to derive recipients from, and when a family is enabled its admissible audience is exactly the set derived from that source's §3 recipient rule and nothing broader. Missing recipient identity (e.g. legacy command rows without `RequestedByUserId`, invite rows without a user identity) means "no recipient", never a guessed broadcast.
- Security/operator events stay out of the customer feed completely (recommended option in §4); they remain AuditEvent-only.

### 10.2 Deduplication and collapse

- Idempotency key: (source kind, source id, event code, source revision/state revision, recipient UserId), enforced by a unique database constraint.
- Repeated delivery of the same transition collapses to one row; a new source revision is a new event row, not a duplicate.
- Collapse in the UI: items for the same source id share one pointer slot; the newest revision wins.

### 10.3 Read versus dismiss

- Per-recipient `ReadAt` (opened/seen) and `DismissedAt` (removed from the active feed); neither touches the source record.
- Actionable state is always derived from the source record, never from the read/dismiss flags.
- No history view in the first release: an item whose source is resolved, expired or no longer visible becomes inert and leaves the active feed; it is not archived into a separate view.

### 10.4 Source resolution

- Every list/open re-runs the source's ordinary Application authorization and loads current source state before returning metadata or allowing navigation.
- A stale pointer returns a generic "item unavailable" state or is omitted; it never replays a previously valid action and never discloses title/snippet after access loss.

### 10.5 Retention and erasure

- Single retention rule for the first release: a pointer hidden because its source resolved or became invisible is purged 30 days after hiding. A pointer dismissed while its source remains actionable is purged 30 days after dismissal. A read pointer stays in the active feed until its source resolves or becomes invisible, then follows the hiding rule. No second retention tier and no separate history view.
- User disabled, leaves the Org, or loses Project access: the source re-authorization on list/open hides the pointer immediately; the purge clock starts then.
- Account erasure request: all rows for that UserId are purged.
- Project soft-delete/restore: pointers become inert on delete (source invisible) and revive only if the source becomes actionable and visible again; Project purge purges rows referencing purged sources.
- No notification data keeps deleted source content alive; only pointers and per-recipient state are stored per §2.2.

### 10.6 Readiness framework

- Approved as a separate opt-in, non-blocking diagnostic per §6: explicit user action with an opt-in confirmation naming the credential-owning workstation/provider; checks run on the credential-owning device; MCP checks respect project enabled state, workstation consent and profile grants; tests bounded, non-destructive, rate-limited.
- Persist only sanitized metadata (status enum, reason code, tested-at, check version, safe target reference). Never secrets, provider bodies, prompts, tool results or raw exceptions.
- Account-owned readiness stays private to its owner; project-shared readiness exposes only the minimum sanitized capability/availability signal.
- Provider-cost or external-service tests require the user's explicit confirmation for that specific test; consent is recorded with the test run.
- Implementation follows §9 step 5; the diagnostic must not gate task creation, editing or chat.

#### 10.6.1 Outbound provider probe

- The provider reachability/credential probe is an outbound external-service test. It runs only on an enrolled, non-revoked device of the credential owner and never on the server: the server stores only the ciphertext (`ApiKeyCipher`) and must not decrypt keys or contact providers on the user's behalf.
- The probe is queued as a workstation command (kind `ProviderReadinessProbe`) only after the §10.6 opt-in confirmation is recorded for that specific run. The payload carries sanitized target references only (connection id, provider id, model id, base URL) and never secrets; the device obtains the plaintext key through the existing owner-scoped device connection endpoint.
- The device performs at most one bounded, non-destructive request: single attempt, fixed timeout, no retries, and no response body or header retention. It reports only a sanitized outcome class (ok, auth-rejected, rate-limited, unreachable) and, at most, the HTTP status code.
- The server maps the outcome onto the readiness status/reason enums and persists only sanitized metadata per §10.6. The readiness row moves to `Checking` when the probe is queued and to the mapped result when the command completes; a command that fails or is cancelled records `Unavailable` with the workstation-not-reported reason.
- Connections whose configuration is incomplete (missing model id or key) keep the synchronous persisted-facts result and never queue a probe, so no outbound call is made for obviously unconfigured targets.
- When the owner has no enrolled, non-revoked device currently reporting, the run records `Unavailable` with reason workstation-not-reported and queues nothing.
- The probe inherits the §10.6 rate limit, consent recording and sanitized-persistence rules, and does not gate task work (§6).

### 10.7 Personal model backend configuration

- Stays account-owned (current behavior). Moving it to the Project/Org Owner/Admin boundary changes behavior without a product contract and is not justified yet.
- Revisit triggers: billing/quota enforcement per project, or an org-level model governance requirement. No behavior change now; plan item closed with this decision.

### 10.8 Human reviewer assignment contract (draft; rights unchanged until persisted)

- Surface: pipeline task verdict approval (Approve/ReopenSubtask), the gap plan item 804 and the audit journal describe. Today non-admin Members cannot approve or reopen task verdicts (Project/Org Owner/Admin only); ordinary Proposal review stays member-reviewable and governance Proposal review stays manager-only. Neither is changed by this contract. Approval rights for non-admin Members on task verdicts remain forbidden until this contract is persisted and enforced.
- Contract shape: an explicit assignment row per (TaskId, ReviewerUserId) with assigned-by UserId, assigned-at and revoked-at; assignment is created/revoked only by users holding Project/Org Owner/Admin on the task's project; no self-assignment.
- Granting approval rights to a non-admin Member requires: an active, non-revoked assignment row; re-validation of the assignment on every approval attempt inside the pipeline/release mutation coordinator; and an AuditEvent for assignment create/revoke.
- The Task Detail surface lists the assigned reviewer and exposes the assignment controls to Owner/Admin only; the Proposal Inbox is not part of this contract and keeps its existing review semantics.
- Persistence, handlers and tests for this contract are a separate implementation wave; this section is the contract text they must implement.

### 10.9 Bell and Attention UI

- No bell or badge in the first release. The decorative-bell prohibition stays until a durable source, recipient semantics and the read/dismiss model actually ship, and the Attention UI (route plus unread count) ships only together with the §9 step 6 refresh path selected after the §5 measurement.
- When those preconditions ship, a bell may replace the route entry point as the attention surface; until then no bell, badge or decorative attention indicator is added.
