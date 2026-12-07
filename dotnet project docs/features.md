# Feature index

Current shipped behavior and explicitly incomplete product areas. This is a behavior index, not an implementation roadmap.

Architecture and trust boundaries: ProjectBeacon-design-doc-v3.md.  
Current product reorganization audit: ../docs/product-functionality-audit-and-reorganization-plan-2026-12-04.md.  
Pipeline contract: task-pipeline-local-agents.md.  
Workstation/MCP contract: mcp-host.md and ProjectBeacon.Application/Devices/WorkstationCommandCatalog.cs.  
SaaS/operator scope and remaining commercial gaps: ../docs/saas-operator-foundation.md.

## Current navigation and target information architecture

Current desktop shell and Command Palette groups are Operate, Intelligence, Planning and Govern; mobile keeps Dashboard/Board/Inbox/Chat pinned and exposes the remaining routes in a flat More menu. The target shell groups are Workspace, Project Knowledge, Delivery, AI & Runtime and Administration. This is a navigation-only consolidation: preserve existing routes and permission conditions. /settings already groups Preferences, Account & Security, AI/Chat defaults and optional Organization Data Export; Agents separates User/Project scopes; Workstations and Project Settings already have nested tabs. Keep provider connections user-owned, MCP project-owned, workstation consent/device settings owner-controlled and ProjectRuntime binding project-scoped.

## Product model

ProjectBeacon is a hosted, multi-tenant project operating system for mixed human and local-agent development.

- Current persistence: an Organization (`Org`) is the only workspace/tenant container and owns members, invitations, projects and organization entitlement state. It has no Personal/Team discriminator or payer relation. The approved target product model (not implemented) is Personal workspaces for solo developers and Team workspaces for collaboration; subscription belongs to a workspace and payer/payment method belongs to a User. Deployed InviteOnly alpha blocks customer self-service Org/Personal workspace creation.
- A Project is the main customer work scope and contains tasks, project knowledge, labels, milestones, releases, project policies and runtime bindings.
- A user owns agent configuration, model registry, provider connections and enrolled workstations.
- A workstation is a user-owned machine running beacon client. It owns the working tree, native agent runtime, local model process and workstation-local credentials. A user-owned workstation may be explicitly attached to a project as a shared runtime; this does not transfer device ownership or expose its local root, credentials or private settings to other project members.
- The Web/API/Worker hosts do not read user project disks, host agent turns or execute user project code.
- The separate Control Plane is for platform operators. It is not part of customer navigation.

Customer self-hosted deployments and self-host licensing are not supported product paths.

## Workspace and project work

Customer routes: /dashboard, /board, /backlog, /task/{taskId}, /chat.

- Dashboard — operational overview of active work, attention items, active pipeline, workstation health, host load, recent activity and project brief.
- Board — Kanban view of project tasks and status changes.
- Backlog — tabular/list-oriented view of the same task set, with task creation and project metadata.
- Task Detail — central task workspace with task description, status and priority, version impact when release management is enabled, steps, phases, subtasks, pipeline sessions, review verdicts, Git landing/sync actions, discussion, review notes, task context and workspace artifacts.
- Task relationships — dependencies and subtask hierarchy are represented in the task/application contracts.
- Discussion — human comments on a task.
- Review Notes — structured review material stored on the task; distinct from ordinary discussion.
- Task Workspace — durable task sections, agent reports and human notes, read by agents through workspace MCP tools.
- Attachments — task file upload/list/read/download, stored in PostgreSQL with content validation, quotas and scoped agent grants. See task-attachments.md.
- Task steps — lightweight checklist items within a task.
- Milestones and labels — task classification and planning metadata.

Board and Backlog are two views of one task domain. They are intentionally not separate task stores. **Approved target, not yet implemented:** accepting a direct project invitation should create `ProjectMember` without automatically adding `OrgMember`. Current `AcceptInviteHandler` still creates `OrgMember(Member)` when the invite recipient has no membership in the project's organization, so project-only invitations are not yet independent of organization membership. Project task access does not require workstation ownership. Any authorized Project Member can work on tasks and, when Pipeline Execute is allowed, use an attached shared runtime within the existing task/session scope and workstation command/MCP allowlists; attachment does not transfer device ownership, expose local roots/credentials or grant unrestricted shell access. **Workstation selection/revocation status (merged PRs #321 and #330):** first-run task workstation selection is implemented. `ResolveTaskWorkstationAsync` auto-selects only when exactly one eligible online native workstation is available; with multiple eligible devices the caller must provide an explicit DeviceId. Existing task pins and historical single-device launches are preserved; ambiguous historical multi-device runs are blocked rather than silently rerouted. Explicit post-pin worktree migration remains unimplemented. When a user loses their last effective access to a project, `ProjectRuntimeAccessRevocation` removes that user's runtime bindings and cancels pending commands; remaining direct ProjectMember or inherited Org Owner/Admin/system-admin access preserves the binding. The exact device owner can also detach their own binding after losing project access: `DetachRuntimeHandler` verifies device ownership before requiring project read, exposes no project metadata/local root on that owner path, and cancels pending commands before removing the binding. Neither path deletes local files or worktrees. This does not constitute a generic stop/ack handshake for an already-running local process; that remains a separate gap.

## Task Attachments

Attachments are stored in PostgreSQL with per-file size, per-task/per-project count and project byte quotas, bounded concurrent upload, signature-derived content type, rejection of common executable/archive/HTML/SVG types, and safe non-inline downloads (only verified raster images preview inline). Metadata lists do not load payload bytes; reads are bounded. **Not implemented:** per-file delete API/UI, antivirus/malware scanning or quarantine, expiry/retention purge, and content-level deduplication. Individual files currently remain until the containing task is deleted. Define delete authority/retention, scan/read-gating, legal-hold and project-scoped hashing policies before changing the schema.

## Project activity history

No customer-facing project Activity/Timeline view exists. The Control Plane `/admin/audit` is a separate operator-only security ledger: `IAuditReader` requires `AuditRead`/ `AuditExport`, runs through an explicit unscoped path and returns append-only `AuditEvents`. The events contain only allowlisted scalar metadata, no free-form business content, and have no automatic retention policy. The instrumentation covers selected identity, membership, invitations, tokens, device/runtime, project policy, proposals and releases; it does not cover ordinary Task lifecycle/dependency/checklist changes, TaskComment additions or most Task Workspace writes.

Task Detail's `PipelineActivityPanel` shows session-level diagnostics from one PipelineSession's `ActivityJson`; Content History restores revisions for one object. Neither is project-wide business history. A future customer feed needs a separately authorized Project/Read-scoped event read model with category/actor/date/target filters, bounded safe summaries and navigation links. It must not expose raw AuditEvents, IP/User-Agent/trace ids, prompts/tool payloads or content bodies. Define role visibility, event coverage, actor privacy, deleted-target behavior and retention before selecting whether to project curated AuditEvents or maintain dedicated activity events.

## Pipeline and model analytics

Not implemented as a project-wide report. Task Detail shows per-task Pipeline sessions and latest activity/failure, but the current `PipelineSession` stores no normalized terminal outcome, retry lineage/attempt number, usage tokens, cost, context utilization or generation duration. A retry creates a new row without a parent reference; `Subtask.ReopenCount` counts review reopens, not retries. `Closed` is not a reliable success outcome: it is used after workstation command completion, may coexist with an Actor Subtask being marked Failed when no result was reported, and is also used by privileged ForceClose.

Usage data is only partial and incompatible across sources:
- `ChatSession` stores aggregate prompt/completion tokens, assistant messages, cost, context limit and generation seconds, but does not persist the provider/model identity on the session; SetUsage overwrites the session snapshot rather than recording each turn.
- `EvalRun` stores model, prompt/completion tokens, turn count, pass/fail and evaluation configuration, but not cost/context/generation metrics.
- `PipelineSession` stores ModelBackendId but no usage metrics; `ReviewRun` stores review/check proof, not usage.
- Context Cost Report compares EvalRun pairs for one task; saved Reports snapshot task/milestone counts only.

A future analytics view needs explicit Pipeline terminal outcomes and retry lineage first, followed by source-attributed immutable usage records with exact provider/model identity and clear reported-vs-estimated cost semantics. Keep Chat/Eval/Pipeline/Review separately filterable until metrics are comparable; missing values stay unknown, not zero. Never aggregate prompts, tool payloads or transcripts.

## Project Knowledge and review

Partially consolidated. Context contains Sections, Compiled Brief and Constraints; Decisions remains a separate route; Inbox is a separate route with revision-bound proposals in its main list and legacy Context/Decision/Constraint review in a collapsed secondary panel. The shell still places Context, Decisions and Inbox in different navigation groups. Review authority is intentionally per resource: Human project members may approve/reject NeedsReview Context drafts with exact expected-revision checks and content/audit history; Decision and Constraint governance requires Project/Org Owner/Admin. A future unified overview should aggregate cards/adapters, not merge entities or weaken permissions; source pages remain authoring/detail/history views until duplicate shortcuts can be safely retired.

## Project-wide search

Not currently implemented. The Ctrl+K CommandPalette is navigation-only; MCP search_code searches local source files, not database content. The approved v1 scope is per-project deterministic search over Tasks, Context sections, Decisions, enabled Releases and authorized Reports, with per-source read checks, review-state visibility, bounded snippets/results and direct navigation targets. No RAG/embeddings or separate index is required initially. Comments, attachments, Workspace sections, proposals, Agent Results and local code remain out of scope until separate provenance/retention rules are defined.

## Delivery overview

Not currently implemented as a unified read-only project view. Task Detail shows per-task GitLand state and SHA/check evidence; workstation `git_pr status` and `forge_read` read live PR/review/checks but are not shown as a persisted customer-facing snapshot. External PR merge is stored as immutable `RemoteLandingProof` but has no current user-facing query/view. Roadmap separately presents ReleasePrepare PR, Candidate/Verify/Publish, tag and deployment workflow/version/SHA. A future overview should join these sources with exact-head provenance and observed-at freshness, distinguish stale/unknown from verified, and link to Task Detail/Roadmap/GitHub. It must remain read-only and must not duplicate merge/execute/publish controls.

## Delivery and Milestone analytics

No project-level throughput/lead-time/trend report exists. Roadmap shows current milestone progress (Done/total tasks), current milestone closed state and release lifecycle. Saved Reports are manual point-in-time snapshots of task Todo/InProgress/Done counts and open/closed milestone counts, not time-series queries.

Some evidence already exists: Milestone Close/Reopen writes ContentVersion snapshots; LandingAttempt stores preview/execute/revert/check timestamps; RemoteLandingProof stores PR merged/verified timestamps; Release stores candidate/preparation/publication/deployment timestamps. But TaskItem stores CreatedAt and current CompletedAt only, no StartedAt or status-transition history, and moving Done back to Todo clears CompletedAt. Historical task cycle time/throughput cannot therefore be reconstructed reliably from the current row alone.

A future analytics view needs explicit metric definitions/cohorts and immutable task status-transition evidence where the current state overwrites history. Keep project aggregates read-only and drillable to source Task/Milestone/Delivery/Release records; distinguish lead time from cycle time, count reopened/recompleted items deliberately and never infer missing timestamps. Delivery overview remains the per-item evidence view; this section is trend analytics, not another executor.

## First-run readiness

No unified customer readiness checklist exists. Existing inputs are distributed: Workstations (enrollment, heartbeat, Probe and default roots), Project Settings → Project Folder (project-specific ProjectRuntime binding), Agents (template/mode, model registry, role bindings, execution profiles and runtime diagnostics), Provider Connections (provider/model and safe HasApiKey metadata), Project MCP definitions, workstation MCP consent and profile tool grants. A future checklist should aggregate these sources without duplicating their settings, distinguish configured from runtime-verified, link to the relevant setup pages and remain optional/non-blocking. Never disclose LocalRoot or credentials. A saved provider key alone does not mean a test request succeeds.

## External Provider and MCP diagnostics

No separate connection-test/health surface exists. Workstation Probe covers local Git/Node/Docker/llama-swap/native runtime only. Provider Connections supports List/Save/Delete and exposes safe `HasApiKey` metadata; Project MCP Servers supports List/Save and enabled/secret-presence metadata only. `GetProxyStatusHandler` / workstation-backed `DeviceLlamaSwapProxy` reports heartbeat-derived llama-swap + host state; it does not validate external Provider credentials or prove a model generation succeeds. Effective MCP use also requires project server Enabled, workstation `AllowProjectMcpServers` consent, local approval and profile/Actor tool grants. `ProjectMcpToolClient` initializes and lists tools only during live Actor tool use, so failures surface at first actual invocation. A future optional diagnostic should perform a bounded, non-destructive provider auth/minimal request on the credential-owning workstation and MCP initialize/tools/list on an authorized workstation, return only sanitized status/failure category + tested-at, never echo credentials/raw server content, and invalidate on config/consent/model/grant changes. Separate authorization review remains open for Human-only `/v1/models/proxy/status`: its handler receives no Actor or explicit ProjectId and relies on ambient project scope; verify middleware binding rather than assuming either a vulnerability or safe isolation.

## Project lifecycle and self-service workspace limits

Project deletion currently performs a physical database deletion for a caller with Project/Administer; Project has no soft-delete/recovery state. It conflicts if Release history exists. The approved 30-day soft-delete/restore/purge contract is not implemented. It does not delete local folders/worktrees or send cleanup commands to workstations.

Personal/Team workspace types and self-service Personal workspace creation are not implemented. In deployed InviteOnly alpha, CreateOrgHandler is operator-only. Customer Billing is manual invoices only and payment takes place outside Beacon; provider-neutral contracts exist, but no billing provider implementation is selected or registered. Checkout, portal, payment-method management, verified webhooks and automatic subscription charging are not live.

These are product/SaaS contracts and must be implemented in separate work after decisions on recovery/retention, workspace ownership, payer/payment method, account admission, provider/pricing and unique seat accounting. Do not mix them into non-SaaS Git/harness work.

## Unified Notifications / Attention

Not currently implemented as a durable feed. UiNotificationService provides transient Snackbar feedback; MainLayout shows an Inbox-only count plus separate Pipeline and workstation status indicators. The Inbox remains the workflow surface for proposal/context review. A future Attention feed should store per-user references to authorized source records, preserve read/dismiss state and deduplicate events; it must not expose raw AuditEvents or duplicate source actions.

## Task pipeline and agent execution

The task pipeline has Planner, Actor and Review roles.

- Planner creates subtasks; it does not implement them or launch Actors directly.
- Actor executes one assigned subtask at a time for a given task. The server advances the queue after command completion.
- Planner can be woken at configured checkpoints or when the Actor queue is empty.
- Review examines task requirements and subtask artifacts, then approves or reopens a subtask with a fix note.
- The task can be closed after approval. Force-close is a separately privileged and audited path.
- Failed sessions retain diagnostics and can be retried as new attempts.
- Pipeline status exposes queued/running/waiting/completed/failed session lifecycle, timestamps, failure reason and activity snapshots.
- Pending user forms suspend applicable idle/absolute timeout accounting until answered.
- Pipeline turns have a server lease and workstation absolute/no-progress limits.
- Pipeline sessions execute on an online enrolled workstation through RunPipelineSession and NativeAgentRuntime. The Worker does not run the pipeline.
- Subtask profiles define behavior/mode/tool/path policy; effective profiles are snapshotted on the subtask.
- AllowedMcpTools and AllowedPaths are conveyed to the Actor and are enforced by the API-backed MCP tool boundary described in mcp-host.md. Empty lists mean unrestricted for that scope dimension.

Current detailed contract: task-pipeline-local-agents.md. UI components include TaskPipelinePanel, TaskWorkPanel, TaskSubtaskCard, PipelineActivityPanel, PipelinePendingFormsPanel and PipelineDialog. Task Detail also provides an Agent Results & Findings tab for shared Planner/Actor/Review reports and verdict notes.

## Chat and native agent runtime

Customer route: /chat. A global ChatDock is also hosted in MainLayout.

- Chat supports persistent sessions, streaming text/reasoning/tool parts, model selection, usage/context display, Plan/Act switching, reasoning effort, interactive forms, abort and retry.
- ChatPane and the underlying ChatSession are shared between the full `/chat` page and ChatDock; Open full chat deep-links with the exact current sessionId, so the conversation is continued rather than copied. Host state is still separate: both load model registry/preferred model and maintain their own selected-session/poll controller. Dock does not auto-select a session when opened; it keeps its own last selection. While closed it continues refreshing waiting-pipeline attention/recovering initial read failures but does not fetch session/parts; the Dock is hidden on `/chat`, avoiding concurrent session polling by both hosts. Dock injects current route/page label and, on Task Detail, TaskId into each prompt; the open panel shows a Context chip but has no opt-out toggle. It also shows waiting-pipeline links and supports Send/Abort/Create/select; it does not expose Retry/Rename/Archive. Failed/Aborted retry and session-history management remain in the full page. Current bUnit tests cover shared ChatPane, FAB rendering and Dock poll recovery, but no host-to-host parity test for session selection/context/deep-link flow exists. The Dock still exposes substantial composer/model/session controls and is not yet reduced to minimal quick interaction.
- NativeAgentRuntime runs locally inside beacon client and implements the IAgentRuntime contract.
- The runtime composes a session store, turn coordinator, context builder, model-step runner, provider service, tool catalog, tool coordinator and tool executor.
- Configured Anthropic and OpenAI-compatible provider paths and local models served through the workstation model proxy are supported by the native provider layer.
- Provider errors, usage, tool calls, live deltas and session state are surfaced back to the Web UI.
- Context compaction has a bounded retry for provider context-length rejection.
- The server does not host the agent loop or expose an inbound workstation execution port.

ChatDock simplification and the single-primary-chat workflow remain an identified UI consolidation item.

## Agents, models and runtime configuration

Customer routes: /settings/agents, /settings/workstations, /settings/connections.

- Agent templates and profiles are user-level configuration.
- Agent Profiles include behavior instructions, mode, tool/path policy and supported command policy.
- Pipeline role bindings map Planner, Actor and Review roles to configured models.
- Model registry is user-level. Backend types include FreeToken, LlamaCpp and OpenAiCompatible.
- Provider connections hold configured provider endpoints/credentials; secrets are protected at rest.
- Task Kinds define task types and optional phases.
- Project MCP Servers configure project-level tool servers and approvals.
- Workstation registration creates an enrolled device token shown once.
- Workstation inventory exposes online state, last heartbeat and device revocation.
- Workstation configuration includes project/model roots, model runtime paths, command policy, project MCP server permission, pipeline timeout settings and context response reserve.
- FolderPicker is the primary UI for selecting local paths; advanced path fields remain available.
- Probe reports workstation prerequisites/runtime diagnostics. Supported tool installation is allowlisted.
- Model runtime actions include proxy status, reload/unload, model swap/residency and host load visibility.
- Workstation client updates are checked and installed through the signed-off update flow.
- Workstation command history is available for operational diagnosis.
- The model registry and desired llama-swap configuration are controlled by ProjectBeacon; manually authored llama-swap YAML is not the source of truth.

The Agent UI still combines several distinct scopes (user configuration, project MCP configuration, runtime application and workstation diagnostics). Consolidating the presentation must preserve these boundaries.

## Project Knowledge and governance

Customer routes: /context, /decisions, /inbox.

- Context contains project context sections, version history, restore, deleted-content recovery and AGENTS.md export.
- Project Description is a revisioned project-level target and is edited through Project Settings.
- Constraints represent project rules and have lifecycle actions such as activation/rejection and revision history.
- Decisions support creation, acceptance, deprecation, superseding and revision history.
- Proposals provide revision-bound proposed changes, rationale, conflict detection, comparison against the base revision, acceptance/rejection and audit history.
- Proposal Inbox also presents legacy reviewable ContextSection drafts and proposed Decision/Constraint records. These are legacy domain flows that must not be deleted until their scenarios and histories have been safely migrated.
- Proposal policies are configured per project; auto-application is constrained by project policy and agent profile.
- Revision restore creates a new revision; history is not rewritten.

Context, Decisions, Constraints and Proposal are related but remain different domain types with distinct authorization and lifecycle rules.

## Roadmap, Git and release delivery

Customer routes: /roadmap and /reports; task-specific delivery details are in /task/{taskId}. Git/version policies are in /project/settings.

- Milestones support create/update/delete, close/reopen and association with tasks.
- Releases support target version/branch, milestone association, release status, preparation/verification and publication.
- Hotfix tasks can be created from a published/deployed release; forward-port is represented as a linked task.
- Project Version Policy supports configured version scheme, component count/calendar format, tag pattern, prerelease policy, sources and deployment version endpoint.
- Task version impact can be declared by an agent and reviewed.
- Git policy supports AutoSync, autonomy level, dirty-checkout behavior, revert policy and protected path/change-size constraints.
- Git Sync can inspect or fast-forward the configured repository under project policy.
- Task branch workflows use task worktrees and daemon-authorized Git identity.
- Native Git tools include bounded git_info, git_commit, git_integrate, git_publish and git_pr operations. git_publish creates/returns a task PR but does not merge it.
- forge_read exposes bounded read-only PR/review/check feedback for the daemon-authorized task branch.
- GitLand performs server-authorized Preview, Execute and Revert for reviewed task-branch landing.
- ReleasePrepare and PublishRelease prepare/verify release candidates and create explicitly authorized immutable publication tags; release workflow and configured deployed version/SHA are observed.
- Reports supports generated and persisted reports. ContextCostReport compares measured/estimated context use for selected task runs.

The complete user-facing visibility from task branch through PR/checks/GitLand to release is spread across Task Detail and Roadmap. A unified read-only Delivery overview is not currently present.

The evidence is split: `forge_read` reads live PR/review/check data on the daemon-authorized pinned workstation, but it is agent-session output, not a persisted Web snapshot. `ReviewRun` pins checked source/tree/base/device; `LandingAttempt` records Beacon Preview/Execute/Revert; `RemoteLandingProof` records the verified merged PR URL/number and merge SHA, but `PipelineStateDto` does not expose it. The task closure note contains a textual PR link in ReviewNotes. Roadmap exposes ReleasePrepare PR, candidate/tag/publication and deployed version/SHA; the immutable ReleaseCandidateSnapshot contains task/milestone snapshots and candidate SHAs, but no explicit task RemoteLandingProof-to-candidate mapping.

A future Delivery overview must remain read-only and preserve the existing action boundaries: Task Detail owns task/Review/GitLand actions, Roadmap owns release/publication/deployment actions. It should aggregate task, PR/check, review, landing proof, candidate and deployed SHA with exact source/head SHA matching and explicit freshness; Unknown/Stale must remain visible when remote data cannot be refreshed. Remote PR state must be obtained through the pinned workstation's existing authorized forge_read path (or a bounded read-only daemon refresh built on it), never through browser-supplied URLs or server-held user credentials.

## Organization, account and customer billing

Customer routes: /settings, /billing, /organization, /projects/new and /project/settings.

- Account supports password change, authenticator setup/disable, appearance, timezone and default chat model preferences.
- Authentication includes invite-only registration, login, forgot/reset password and invitation redemption.
- Project Settings supports project list/create/select/delete, project name/description, content history, Git policy, version policy, proposal policy, project folder/runtime binding, Git sync, members/invitations and labels. The New Project wizard currently offers the active organization or creation of a new one; it does not yet let a user choose among multiple active organizations they manage, although the CreateProject handler rechecks exact Org Owner/Admin authorization for the submitted organization.
- Approved project deletion contract (not yet shipped): deleting removes the project from active Beacon, never from a user's PC. Keep Beacon data for a 30-calendar-day soft-delete/recovery window, then purge server-side. Only Organization Owner/System Admin may initiate or restore; Project Admin/Org Admin cannot override lifecycle policy. Release history is retained during the recovery window.
- Label taxonomy is readable by project members; create, rename, delete and path-prefix writes require Project Administer in Application handlers. API-token reads remain limited to the TaskRead capability.
- Project Members supports project-scoped invitations, Owner/Admin-gated roster visibility, invitation/revocation controls, member removal, and changing Member/Admin roles. Any change to or from Project Owner requires a Project/Org Owner or system administrator; the last Owner cannot be demoted, and disabled users cannot be promoted to Owner. Owner invitations are limited to organization/project Owners or a system administrator; the inviter must retain the required authority when a pending Owner invite is accepted or used for registration.
- Customer `/billing` currently provides a tenant-bound read-only view of manual Org invoice records and a browser print view. Control Plane includes the provider-neutral BillingPlan catalog, manual invoice lifecycle and atomic/idempotent Alpha→Production conversion to a ManualInvoice subscription. These are operator Alpha controls, not customer checkout or payment collection. `OrganizationEntitlements`, `OrganizationSubscriptions`, `BillingInvoices` and `BillingLedgerEntries` are OrgId-scoped; there is no Personal/Team workspace type or User payer link. `IBillingProvider`/resolver/checkout/webhook and payment-method ports are defined, but no provider adapter/resolver or payment-method store is registered/implemented; there is no customer checkout/portal/webhook, funds verification or reconciliation flow. Prices/provider/licensing units remain undecided. Current `members` entitlement counts OrgMembers plus pending OrgInvites only. ProjectInvite creation does not reserve; acceptance rechecks Org capacity for a non-OrgMember but creates OrgMember.Member and can expire a matching pending OrgInvite; direct AddProjectMemberHandler creates ProjectMember without the capacity check. The target needs a deduplicated atomic reservation across OrgMember, ProjectMember and pending Org/Project invitations, plus a separate User payer relationship and an in-place Personal→Team conversion.
- A Paid manual invoice status records an operator-entered external receipt reference; it does not mean ProjectBeacon verified funds or collected payment.
- Organization ZIP export v1 is available to authorized organization Owners/Admins from Settings. The export has explicit inclusions/exclusions and does not include credentials or internal security/audit data.

Customer Organization Management is available at `/organization` for an actor with an authorized active-organization tenant scope. Organization Owner/Admin can edit the profile, enumerate the member roster, manage Member/Admin roles and invitations, grant or transfer Owner only when authorized, remove members, and download the organization ZIP export. An Org Member with direct ProjectMember membership can read the organization profile and can leave; member roster Login/Email and management controls remain Owner/Admin-only. Organization self-leave is available unless it would orphan the last active Owner. Removing or leaving an organization does not cascade independent ProjectMember rows; any remaining project access continues to be governed by the project's own membership. In invite-only SaaS mode, customer organization creation remains operator-managed; global account disable is also operator-only. **Tenant-scope limitation:** an ordinary Org Member without any ProjectMember does not receive organization-only tenant scope and therefore cannot open `/organization`, even though the general authorization policy recognizes Org metadata read. This contract mismatch remains tracked in the product audit; the tenant/RLS boundary is not broadened by the UI.

**Owner-invite authorization is enforced in Application handlers.** Organization Admin cannot grant Org Owner; Project Admin cannot grant Project Owner unless the actor is also an Owner through the project or owning organization. Both logged-in acceptance and invite-token registration revalidate that the inviter still exists, is enabled, and retains the required Owner/system-admin authority. This customer authorization contract is independent of operator Control Plane step-up.

## Operator Control Plane

The operator interface uses a separate host, authentication boundary and ControlLayout. Current routes include:

- Organizations — provision organizations, invite owners, inspect organization metadata, memberships/invitations/projects/workstations and manage Alpha entitlement lifecycle where authorized.
- Operators — assign/remove persisted operator role keys.
- Operations — metadata-only service heartbeats and operational overview; restricted container log tails are provided through the OpsAgent/DockerLogProxy path in the current single-VPS topology.
- Billing Plans — provider-neutral product plan catalog.
- Invoices — manual invoice creation and lifecycle changes.
- Audit — append-only audit events and filters.
- Security — TOTP elevation/recovery controls.
- Email — platform SMTP configuration.

Privileged mutations require operator permissions and current TOTP step-up as configured. Control Plane routes and cookies are not exposed through the customer host. No impersonation or arbitrary database console is part of the product UI.

## CLI, MCP and background services

- beacon client enrolls, heartbeats, polls device commands, hosts NativeAgentRuntime and local model lifecycle, performs workstation operations and reports runtime health.
- beacon mcp is stdio only. Local file/index tools operate under the supplied project root. Control-plane tools use the authenticated /v1 API path and fail closed when API credentials are absent.
- MCP tools cover project tasks, task steps/comments/dependencies, context compilation, decisions, constraints, milestones, labels, reports, model/pipeline operations, workspace operations and supported Git/Forge interactions. Full tool inventory and authorization semantics are in mcp-host.md.
- Native harness command execution is separate from the MCP server shell surface. It uses a local command policy, argv execution, path validation, reduced environment, timeouts, output caps and session worktree boundaries.
- ProjectBeacon.Worker handles expiry and stale command recovery/lease processing; it does not execute agent turns or workstation commands.
- ProjectBeacon.OpsAgent and DockerLogProxy expose bounded operational log access in the documented single-host topology. They are not customer workstation agents.

## Explicitly not shipped or incomplete

- Customer self-hosted deployment, self-host licensing and offline activation.
- Server-hosted agent execution, hosted clone, HTTP/SSE MCP, inbound workstation tunnel and WSS file tunnel.
- Public self-service registration in deployed SaaS mode.
- Full-text search across project content.
- Unified customer notification/attention center.
- Unified read-only Delivery overview across branch, PR, checks, GitLand and release.
- Broad task/model/delivery analytics beyond existing Dashboard and Reports features.
- Payment provider adapters, checkout/portal, verified webhooks, fund verification, refunds and automated reconciliation.
- Server-generated PDF invoice artifact delivery and tax/fiscal invoice compliance.
- Additional product module feature gates and usage counters beyond currently enforced capacity keys.
- Individual data-subject export, deletion/erasure, retention/purge and correction reporting.
- Attachment antivirus, expiry and deduplication.
- Kubernetes-native pod-log access and full live production smoke-test evidence.
- Standalone Learn and Files screens. Task attachments and task workspace artifacts are available inside task workflows.
- Hand-authored llama-swap YAML as the product configuration source of truth.
- HTTP MCP, hosted agent clone, outbound WSS tunnel and write_handoff.

Do not infer that a capability is shipped merely because a DTO, interface, enum or future contract exists. Check its executable handler, route/tool registration, authorization, persistence, tests and user entry point.


## Personal and Team workspace commercial direction (not yet implemented)

- Self-service default: create a single-seat Personal workspace for an admitted solo user.
- The first additional collaborator requires a confirmed, priced in-place Personal-to-Team conversion; preserve workspace/project identity and data.
- Team seats count unique active users across OrgMember and ProjectMember access plus distinct pending Org/Project invitations. Invites across projects do not create duplicate seats; project invites cannot bypass capacity.
- Subscription belongs to the workspace; payer/payment method belong to a user. Current invite-only Alpha and manual invoice behavior remain unchanged until separate implementation PRs.

