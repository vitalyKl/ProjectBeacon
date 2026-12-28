# Feature index

Current shipped behavior and explicitly incomplete product areas. This is a behavior index, not an implementation roadmap.

Architecture and trust boundaries: ProjectBeacon-design-doc-v3.md.  
Current product reorganization audit: ../docs/product-functionality-audit-and-reorganization-plan-2026-12-04.md.  
Pipeline contract: task-pipeline-local-agents.md.  
Workstation/MCP contract: mcp-host.md and ProjectBeacon.Application/Devices/WorkstationCommandCatalog.cs.  
SaaS/operator scope and remaining commercial gaps: ../docs/saas-operator-foundation.md.

## Product model

ProjectBeacon is a hosted, multi-tenant project operating system for mixed human and local-agent development.

- Current persistence: an Organization (`Org`) owns members, invitations, projects and entitlement/subscription state. Approved target product model (not yet implemented): Personal workspaces for solo developers and Team workspaces for collaboration share this tenant/project/task model; subscription belongs to a workspace and payer/payment method belongs to a User.
- A Project is the main customer work scope and contains tasks, project knowledge, labels, milestones, releases, project policies and runtime bindings.
- A user owns agent configuration, model registry, provider connections and enrolled workstations.
- A workstation is a user-owned machine running beacon client. It owns the working tree, the selected workstation agent runtime (Native by default, with opt-in experimental MAF), local model process and workstation-local credentials. A user-owned workstation may be explicitly attached to a project as a shared runtime; this does not transfer device ownership or expose its local root, credentials or private settings to other project members.
- The Web/API/Worker hosts do not read user project disks, host agent turns or execute user project code.
- The separate Control Plane is for platform operators. It is not part of customer navigation.

Customer self-hosted deployments and self-host licensing are not supported product paths.

## Workspace and project work

Customer routes: /dashboard, /board, /backlog, /task/{taskId}, /chat.

Navigation groups are shared by the desktop drawer, mobile More menu and Ctrl+K Command Palette: Workspace (Overview, Tasks, Backlog, conditional Pipeline), Project Knowledge (Context, Decisions, Proposal Inbox), Delivery (Delivery overview, Roadmap, Reports), AI & Runtime (Agents, Workstations, Chat, Connections) and Administration (Projects, Create Project, conditional Organization/Billing, Settings). Search remains a global entry point; the mobile bottom bar pins Overview, Tasks, Inbox and Chat without duplicating them in More.

- Dashboard — operational overview of active work, attention items, active pipeline, workstation health, host load, recent tasks and project brief. The Pulse brief includes only `goals` and `definition_of_done` sections in Project scope with Reviewed state; Repo/Path/Task guidance and NeedsReview drafts are excluded. Recent task dates are explicitly labelled Created or Completed; they are not a full task activity/change history.
- Board — Kanban view of project tasks and status changes.
- Backlog — tabular/list-oriented view of the same task set, with task creation and project metadata.
- Task Detail — central task workspace with task description, status and priority, version impact when release management is enabled, steps, phases, subtasks, pipeline sessions, review verdicts, Git landing/sync actions, discussion, review notes, task context and workspace artifacts. A verified GitHub delivery is immutable evidence; Task Detail separately shows safe latest ReviewRun evidence (checked source/tree SHA and target branch) and the typed RemoteLandingProof (PR, merge commit, fetched target SHA and verification timestamps), without exposing local artifact references or actor ids; the server rejects Pipeline restart for Done/Closed tasks or any task with a RemoteLandingProof.
- Task relationships — dependencies and subtask hierarchy are represented in the task/application contracts.
- Discussion — human comments on a task. Each comment shows a safe relative author label (You / Participant) and local date/time; participant login/email are not exposed in the discussion header.
- Review Notes — structured review material stored on the task; distinct from ordinary discussion.
- Task Workspace — durable task sections, agent reports and human notes, read by agents through workspace MCP tools.
- Attachments — task file upload/list/read/download, stored in PostgreSQL with content validation, quotas and scoped agent grants. Composite database FKs bind attachment metadata and payload to the same ProjectId as their task/metadata parent; the migration fails safely after a tenant-unscoped mismatch preflight. Individual delete/restore, antivirus/quarantine, expiry/retention and deduplication remain unimplemented. See task-attachments.md.
- Task steps — lightweight checklist items within a task.
- Milestones and labels — task classification and planning metadata.

Board and Backlog are two views of one task domain. They are intentionally not separate task stores. **Project/Org invitation consent and shared workspace seat accounting are implemented in merged PR #396 (8 December 2026):** accepting or registering through a Project invitation creates only `ProjectMember`; it does not create `OrgMember` or accept/expire a separate Org invitation. The `members` entitlement counts distinct active users reached through either OrgMember or ProjectMember plus distinct pending Org/Project invitation emails; Project-invite creation/acceptance and direct ProjectMember addition use the same evaluator and organization transaction lock. Project task access does not require workstation ownership. Any authorized Project Member can work on tasks and, when Pipeline Execute is allowed, use an attached shared runtime within the existing task/session scope and workstation command/MCP allowlists; attachment does not transfer device ownership, expose local roots/credentials or grant unrestricted shell access. Each task is pinned to one workstation after its first execution. On first run Beacon selects implicitly only when exactly one attached supported Native/MAF workstation is online; multiple online choices require explicit selection. Native remains the default runtime and MAF is opt-in experimental. When a user loses their last effective access to a project, `ProjectRuntimeAccessRevocation` removes that user's exact bindings and cancels pending project commands; the device owner may also detach their own exact binding after losing membership. Local files and worktrees are never deleted or cleaned up by these actions.

## Task pipeline and agent execution

The task pipeline has Planner, Actor and Review roles.

- Planner creates subtasks; it does not implement them or launch Actors directly.
- Actor executes one assigned subtask at a time for a given task. The server advances the queue after command completion.
- Planner can be woken at configured checkpoints or when the Actor queue is empty.
- Review examines task requirements and subtask artifacts, then approves or reopens a subtask with a fix note.
- The task can be closed after approval. Force-close is a separately privileged and audited path.
- Failed sessions retain diagnostics and can be retried as new attempts.
- Pipeline status exposes queued/running/waiting/completed/failed session lifecycle, timestamps, failure reason and activity snapshots.
- The Pending Forms list is recipient-scoped to the direct ProjectMember who owns the session's non-revoked workstation while its exact ProjectRuntime remains attached. Only valid waiting sessions with unanswered forms are listed; an offline owner remains the intended responder and must reconnect before answering.
- Pending user forms suspend applicable idle/absolute timeout accounting until answered.
- Pipeline turns have a server lease and workstation absolute/no-progress limits.
- Pipeline sessions execute on an online enrolled workstation through RunPipelineSession and the selected workstation runtime (Native by default, opt-in experimental MAF). The Worker does not run the pipeline.
- Subtask profiles define behavior/mode/tool/path policy; effective profiles are snapshotted on the subtask.
- AllowedMcpTools and AllowedPaths are conveyed to the Actor and are enforced by the API-backed MCP tool boundary described in mcp-host.md. Empty lists mean unrestricted for that scope dimension.

Current detailed contract: task-pipeline-local-agents.md. UI components include TaskPipelinePanel, TaskWorkPanel, TaskSubtaskCard, PipelineActivityPanel, PipelinePendingFormsPanel and PipelineDialog. Task Detail also provides an Agent Results & Findings tab for shared Planner/Actor/Review reports and verdict notes.

## Chat and workstation agent runtimes

Customer route: /chat. A global ChatDock is also hosted in MainLayout.

- Chat supports persistent sessions, streaming text/reasoning/tool parts, model selection, usage/context display, Plan/Act switching, reasoning effort, interactive forms, abort and retry.
- `ChatPane` is shared by the full `/chat` workspace and the global ChatDock. The Dock is now quick access to the most recently active conversation: bounded latest-assistant preview, phase/context usage status and a short composer that restores the conversation's saved model choice and shows an explicit warning when that choice is no longer available. It no longer exposes session switching, model/Plan/Act controls, transcript/tool/form history or abort/retry controls; those remain in `/chat`. Unanswered Chat questions disable the quick composer and direct the user to the full workspace. `Open full chat` carries the exact selected `sessionId` and current `taskId`; the full page revalidates Task/Read in the current project and includes the validated task id in subsequent prompts. New Chat sessions run only on an online, non-revoked workstation owned by the requesting user. Session lists, transcript reads and all human session mutations are scoped to that workstation owner; project membership does not grant access to another member's Chat history or private provider credentials. The Dock pauses database polling while hidden on `/chat` and resumes its waiting-task badge reads when visible again. Shared presentation and session handoff are covered by BUnit regression tests. Merged PR #505 extracts the shared `ChatSessionPollController` for event waits, safety-net polling, owner-scoped reads, stale-session handling and transient retry; host-specific visibility, callbacks and UI error state remain local. Browser-level visualViewport/mobile-keyboard verification remains open (tracked by PR #517 and Phase 7).
- NativeAgentRuntime is the default IAgentRuntime implementation; MafAgentRuntime is an opt-in experimental implementation. Both run locally inside beacon client and preserve Beacon-owned authorization and tool execution.
- The runtime composes a session store, turn coordinator, context builder, model-step runner, provider service, tool catalog, tool coordinator and tool executor.
- The shared Beacon provider layer supports configured Anthropic/OpenAI-compatible paths and local models served through the workstation model proxy for both Native and MAF runtimes.
- Model runtime diagnostics reads and controls only online workstations explicitly attached to the current project. If several are online, the user selects the target; implicit targeting is allowed only when exactly one attached runtime is online. This is separate from Pipeline's task-pinned workstation.
- Provider errors, usage, tool calls, live deltas and session state are surfaced back to the Web UI.
- Context compaction has a bounded retry for provider context-length rejection.
- The server does not host the agent loop or expose an inbound workstation execution port.


## Agents, models and runtime configuration

Customer routes: /settings/agents, /settings/workstations, /settings/connections.

- Agent templates and profiles are user-level configuration.
- Agent Profiles include behavior instructions, mode, tool/path policy and supported command policy.
- Pipeline role bindings map Planner, Actor and Review roles to configured models.
- Model registry is user-level. Backend types include FreeToken, LlamaCpp, Basalt, Strata and OpenAiCompatible.
- Provider connections hold configured provider endpoints/credentials; secrets are protected at rest.
- Task Kinds define task types and optional phases.
- Project MCP Servers configure project-level tool servers and approvals.
- Workstation registration creates an enrolled device token shown once.
- Workstation inventory exposes online state, last heartbeat and device revocation.
- Workstation configuration includes project/model roots, model runtime paths, command policy, project MCP server permission, pipeline timeout settings and context response reserve.
- FolderPicker is the primary UI for selecting local paths; advanced path fields remain available.
- Probe reports workstation prerequisites/runtime diagnostics. Supported tool installation is allowlisted.
- Model runtime actions include proxy status, reload/unload, model swap/residency and host load visibility.
- Runtime observability: the workstation collector reports the stage-8 metric set (switch/queue/start/stop durations, active requests, resident models, VRAM usage, admission rejections, start failures, recoveries, provider failure categories, first-token latency, and the recent-switch ring) through the heartbeat `runtimeMetrics` probe section; the server keeps the latest 60 samples per device and the dashboard shows the newest sample or a "source unavailable" marker. Metrics are device-reported only; no server-side inference.
- Workstation client updates are checked and installed through the signed-off update flow.
- Workstation command history is available for operational diagnosis.
- The model registry and desired device model configuration are controlled by ProjectBeacon; manually authored YAML configuration is not the source of truth.

The Agent UI still combines several distinct scopes (user configuration, project MCP configuration, runtime application and workstation diagnostics). Consolidating the presentation must preserve these boundaries.

## Project Knowledge and governance

Customer routes: /context, /decisions, /inbox.

- Context contains project context sections at Project, Repo, Path and Task scope, version history, restore, deleted-content recovery and AGENTS.md export. The editor keeps an existing section's scope/type fixed, shows Reviewed/NeedsReview state and links pending drafts to Inbox. Compile target selection is independent from authoring scope; Task scope can be compiled with Task/Read but cannot be exported to reusable AGENTS.md.
- Project Description is a revisioned project-level target and is edited through Project Settings.
- Constraints represent project rules and have lifecycle actions such as activation/rejection and revision history.
- Decisions support creation, acceptance, deprecation, superseding and revision history.
- Proposals provide revision-bound proposed changes, rationale, conflict detection, comparison against the base revision, acceptance/rejection and audit history.
- Proposal Inbox presents revision-bound Proposals with a diff against the exact base revision, plus a counted, automatically expanded "Other review items" section for reviewable ContextSection drafts and proposed Decision/Constraint records. Proposal cards load in bounded 50-item pages with an explicit Load more action; the cursor is pinned to the last displayed `(CreatedAt, Id)` pair, so newly arriving proposals at the front do not shift subsequent pages. Status/target/task/author filters apply across all pages the user has loaded, so older records remain reachable without loading the complete history at once. The human-only list API supports bounded keyset cursors and retains bounded limit/offset paging for compatibility. It shows local Updated/Created timestamps; Project Members may review eligible Context drafts, while Decision/Constraint governance actions remain Owner/Admin-only. Stale base revisions become conflicted without mutating the target; accept writes a new content revision and audit event atomically, and restore always appends a new revision. These remain separate domain flows and must not be deleted until their scenarios and histories have been safely migrated.
- Proposal policies are configured per project; auto-application is constrained by project policy and agent profile.
- Revision restore creates a new revision; history is not rewritten.

Context, Decisions, Constraints and Proposal are related but remain different domain types with distinct authorization and lifecycle rules.

## Roadmap, Git and release delivery

Customer routes: /delivery, /roadmap and /reports; task-specific delivery details are in /task/{taskId}. Git/version policies are in /project/settings. Project Settings > Delivery is directly addressable at `/project/settings?tab=delivery`.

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
- ReleasePrepare and PublishRelease prepare/verify release candidates and create explicitly authorized immutable publication tags; release workflow and configured deployed version/SHA are observed. Candidate schema v2 pins, for every included task, the exact completed ReviewRun proof and local LandingAttempt / external RemoteLandingProof; Verify rebuilds the task/evidence snapshot under the project mutation lock and rejects any post-Prepare drift. Roadmap projects only safe typed summaries, never raw snapshot JSON or private task/review/artifact/actor/workstation data. Legacy schema v1 Candidates remain readable with an explicit missing-evidence warning; create a new Release and run Prepare to capture v2 evidence before verification.
- Reports supports generated and persisted reports. ContextCostReport compares measured/estimated context use for selected task runs.

The read-only `/delivery` overview aggregates up to 100 recently changed delivery tasks and up to 100 recent Release Candidate snapshots per project. It exposes separate truncation flags and warning messages for both limits, so older task or Candidate evidence is never silently presented as a complete history. It links the exact latest ReviewRun, latest LandingAttempt and only a RemoteLandingProof that matches the reviewed source/device/target; Candidate v2 links are projected from the immutable Release snapshot and marked current only for supported schema-v2 evidence when the captured task status, ReviewRun identity, RemoteLandingProof identity and full mutable LandingAttempt facts still match current records; otherwise they are historical. The page requires `Task/Read`, performs no delivery actions, and exposes neither raw snapshots nor workstation identifiers. Task Detail remains the complete per-task workspace; Roadmap remains the release planning and Candidate management surface.

## Project-wide search

Customer route: `/search`; entry points include Ctrl+K, desktop navigation and the mobile More menu.

- Deterministic, case-insensitive substring search covers project metadata, task title/description/review notes, Context sections, Decisions, Reports and Releases when Release Management is enabled.
- Search requires a verified human and `Project Read`; every category is constrained to the exact ProjectId while EF query filters and PostgreSQL RLS remain active.
- Queries are limited to 2–120 characters, result counts are clamped to 1–50, snippets are bounded and title matches rank first. This is not RAG/embedding search, filesystem scanning or cross-tenant search.
- Implemented in merged PR #411 (9 December 2026); exact-head Linux/PostgreSQL, Windows and macOS CI passed.

## Organization, account and customer billing

Customer routes: /settings, /billing, /organization, /projects/new and /project/settings.

- Account supports password change, authenticator setup/disable, appearance, timezone and default chat model preferences.
- Authentication includes invite-only registration, login, forgot/reset password and invitation redemption.
- Project Settings supports project list/create/select/delete, project name/description, content history, Git policy, version policy, proposal policy, project folder/runtime binding, Git sync, members/invitations and labels. Customer project switcher, current-project selection, dashboard summaries, project overview and the `/v1/projects` inventory API include only non-deleted projects in Active organizations; System Admin does not bypass Suspended/Closed lifecycle in customer read models (operator inspection remains in Control Plane).
- Project Trash and lifecycle are implemented in merged PR #399 (8 December 2026): soft-delete retains Beacon data for a fixed 30-calendar-day recovery window, hides the project and child data from normal EF/RLS paths, and permits delete/list/restore only to the owning Organization Owner or System Admin. Project/Org Admin do not inherit lifecycle authority. Active project API tokens are revoked and pending Project invitations expire without being reactivated on restore. The Worker purges server-side in FK-safe order after the immutable deadline; user-owned devices, local folders and worktrees are not deleted or cleaned up.
- Label taxonomy is readable by project members; create, rename, delete and path-prefix writes require Project Administer in Application handlers. API-token reads remain limited to the TaskRead capability.
- Project Members supports project-scoped invitations, Owner/Admin-gated roster visibility, invitation/revocation controls, member removal, and changing Member/Admin roles. Any change to or from Project Owner requires a Project/Org Owner or system administrator; the last Owner cannot be demoted, and disabled users cannot be promoted to Owner. Owner invitations are limited to organization/project Owners or a system administrator; the inviter must retain the required authority when a pending Owner invite is accepted or used for registration.
- Customer Billing currently provides a tenant-bound read-only view of manual invoice records for eligible workspace Owners/Admins and a browser print view. Personal card-based subscription and self-service checkout for solo workspaces are approved product requirements but are not implemented; no payment provider or prices have been selected. The shared `members` entitlement is implemented by merged PR #396: it counts distinct active users reached through OrgMember or ProjectMember plus unique pending Org/Project invitation emails, deduplicates users across projects/roles, and uses a shared evaluator and organization transaction lock for Org/Project invite creation/redemption and direct ProjectMember writes. This is seat-cap enforcement only; it does not implement Personal workspace lifecycle, payer/payment-method ownership or provider-backed billing.
- A Paid manual invoice status records an operator-entered external receipt reference; it does not mean ProjectBeacon verified funds or collected payment.
- Organization ZIP export v1 is available to authorized organization Owners/Admins from Organization → Data & Export (`/organization`). The account Settings page does not duplicate this organization-scoped operation. The export has explicit inclusions/exclusions and does not include credentials or internal security/audit data.

Customer Organization Management is available at `/organization` for an authenticated human with at least one active `OrgMember` row. Organization discovery uses a narrow unscoped read derived only from the exact authenticated UserId's OrgMember rows; the page selects only one of those returned OrgIds and binds an Org-only tenant context for that profile/authorization operation. Organization Owner/Admin can edit the profile, enumerate the member roster, manage Member/Admin roles and invitations, grant or transfer Owner only when authorized, remove members, and download the organization ZIP export. An Org Member without any ProjectMember can read only their own organization profile and can leave; member roster Login/Email, invitations and management controls remain Owner/Admin-only. The page does not load project lists or expose projects, tasks, runtime, workstation credentials or billing through Org membership alone. Organization self-leave is available unless it would orphan the last active Owner. Removing or leaving an organization does not cascade independent ProjectMember rows; any remaining project access continues to be governed by the project's own membership. In invite-only SaaS mode, customer organization creation remains operator-managed; global account disable is also operator-only.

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

- beacon client enrolls, heartbeats, polls device commands, hosts the selected local agent runtime (Native by default, opt-in experimental MAF) and model lifecycle, performs workstation operations and reports runtime health.
- beacon mcp is stdio only. Local file/index tools operate under the supplied project root. Control-plane tools use the authenticated /v1 API path and fail closed when API credentials are absent.
- MCP tools cover project tasks, task steps/comments/dependencies, context compilation, decisions, constraints, milestones, labels, reports, model/pipeline operations, workspace operations and supported Git/Forge interactions. Full tool inventory and authorization semantics are in mcp-host.md.
- Native harness command execution is separate from the MCP server shell surface. It uses a local command policy, argv execution, path/symlink validation, reduced environment, timeouts, output caps and session worktrees. A worktree and argv path validator are not an OS sandbox: `run_command` child processes retain the workstation user's filesystem/network permissions. Approved stdio Project MCP servers are a separate trust path and also run with workstation-user OS permissions; their initial working directory and tool-name grants do not sandbox the process. Use a dedicated low-privilege account or container with explicit mounts/network rules when stronger isolation is required. See `SECURITY.md`.
- ProjectBeacon.Worker handles expiry and stale command recovery/lease processing; it does not execute agent turns or workstation commands.
- ProjectBeacon.OpsAgent and DockerLogProxy expose bounded operational log access in the documented single-host topology. They are not customer workstation agents.

## Explicitly not shipped or incomplete

- Customer self-hosted deployment, self-host licensing and offline activation.
- Server-hosted agent execution, hosted clone, HTTP/SSE MCP, inbound workstation tunnel and WSS file tunnel.
- Public self-service registration in deployed SaaS mode.

- Unified customer notification/attention center (design/source inventory only; no durable feed/read/dismiss store or UI yet; see [Attention/Notifications/Readiness contract proposal](../docs/customer-attention-notifications-readiness-contract-2026-12-09.md)).
- Broad task/model/delivery analytics beyond the read-only Delivery overview, Dashboard and Reports.
- Payment provider adapters, checkout/portal, verified webhooks, fund verification, refunds and automated reconciliation.
- Server-generated PDF invoice artifact delivery and tax/fiscal invoice compliance.
- Additional product module feature gates and usage counters beyond currently enforced capacity keys.
- Individual data-subject export, deletion/erasure, retention/purge and correction reporting.
- Attachment antivirus, expiry and deduplication.
- Kubernetes-native pod-log access and full live production smoke-test evidence.
- Standalone Learn and Files screens. Task attachments and task workspace artifacts are available inside task workflows.
- Hand-authored YAML configuration as the product configuration source of truth.
- HTTP MCP, hosted agent clone, outbound WSS tunnel and write_handoff.

Do not infer that a capability is shipped merely because a DTO, interface, enum or future contract exists. Check its executable handler, route/tool registration, authorization, persistence, tests and user entry point.


## Personal and Team workspace commercial direction (not yet implemented)

- Self-service default: create a single-seat Personal workspace for an admitted solo user.
- The first additional collaborator requires a confirmed, priced in-place Personal-to-Team conversion; preserve workspace/project identity and data.
- Team seats count unique active users across OrgMember and ProjectMember access plus distinct pending Org/Project invitations. Invites across projects do not create duplicate seats; project invites cannot bypass capacity.
- Subscription belongs to the workspace; payer/payment method belong to a user. Current invite-only Alpha and manual invoice behavior remain unchanged until separate implementation PRs.
- Pipeline session history records one-based attempt numbers and a parent retry-session ID. Retrying creates a new immutable attempt row; prior session status/failure/activity remain available instead of being overwritten.
