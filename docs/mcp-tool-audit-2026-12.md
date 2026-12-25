# MCP Tool Audit — December 2026

Audit of the full `beacon mcp` tool catalog (95 tools, source v0.8.0.3) with focus on the pipeline
roles (Planner / Actor / Review / Eval). Environment: local Web `:5083` + Docker Postgres, throwaway
project "MCP Tool Audit", user `mcp-audit`, project token `bcn_` (31 caps), JWT-MCP human context,
role-scoped MCP servers driven by stdio. Evidence: `%TEMP%\opencode\mcp-audit\` (phase scripts
`phase-a…phase-e6`, `phase-fix-verify*.ps1`, `results.jsonl`, tools-list dumps, logs).

Verification levels used below: **live** = actually called during the audit; **tests** = covered by
unit/integration tests; **static** = catalog/schema/role-policy review only. Every tool passed
catalog, schema and role-policy validation (phases A–D); phases B–F exercised the live task,
pipeline, context, model and attachment flows.

## Fixed in this audit

### B1 (P1) — HTTP 500 on pipeline-session and subtask cancel
`CancelPipelineSessionHandler` and `CancelSubtaskHandler`
(`ProjectBeacon.Application/Tasks/PipelineControlHandlers.cs`) started a user transaction directly.
Production Npgsql options enable `NpgsqlRetryingExecutionStrategy`, which does not support
user-initiated transactions started outside it → every cancel returned 500
("…does not support user-initiated transactions."). Reproduced live three times (E5 session-cancel,
E6 subtask-cancel, and twice more during verification). Sibling handlers (`CancelPipelineHandler`,
`RestartPipelineHandler`) already had the correct pattern.

Fix: both handlers now wrap the whole operation in `db.Database.CreateExecutionStrategy()`,
re-reading task/permission/subtask rows after `ChangeTracker.Clear()` on every attempt.

Live verification after the fix (`phase-fix-verify2.ps1`): cancel of a Ready planner session → **200 OK**,
cancel of an actor subtask → **200 OK**.

### B2 (P2) — Actor `task_pipeline_status` advertised but rejected
`tools/list` always advertises `PipelineToolPolicy.ActorReadOnlyAlwaysTools` to an Actor, but
call-time enforcement ran `SubtaskScopeGuard.Reject` (narrowed subtask tool grant) **before**
`RejectActorToolGrant`'s always-allowed bypass. A restricted subtask grant that did not name
`task_pipeline_status` produced `tool 'task_pipeline_status' is not allowed for this subtask` on a
tool the catalog advertised (reproduced live in E6; Actor tools/list = 9).

Fix: `SubtaskScopeGuard.Reject` gained an optional `alwaysAllowedTools` parameter;
`McpStdioServer.EnforceSubtaskScopeAsync` passes `ActorReadOnlyAlwaysTools` for the Actor role.
Tests: `SubtaskScopeGuardTests.AlwaysAllowedTools_BypassTheSubtaskToolGrant`,
`McpStdioServerTests.ActorReadOnlyAlwaysTool_IsCallableInsideRestrictedSubtaskScope` (integration
through the real `EnforceSubtaskScopeAsync`).

### B3 (P2) — `pipeline_approve` advertised and instructed for the Review role, but human-only
The endpoint requires a verified human session (`RequireHuman` +
`ApprovePipelineHandler`: "A verified human actor is required to approve a pipeline."). The Review
catalog included `pipeline_approve`, the Review prompt instructed the agent to call it to finish the
pipeline, and `NativeAgentToolPolicy` treated it as a successful Review terminal tool — a guaranteed
403 dead-end for any Review harness agent.

Decision: the human-only security gate is intentional and stays. The stale side was fixed:
- removed from `ReviewerSupervisorTools` (Review catalog 27 → 26 tools),
- Review prompt now states approval/closing are human actions unavailable to the review agent,
- `NativeAgentToolPolicy.IsSuccessfulTerminalTool` no longer treats it as terminal for Review,
- tool description and `dotnet project docs/mcp-host.md` updated.

Tests: `McpStdioServerTests` reviewer tools/list assertion flipped to `DoesNotContain`,
`NativeAgentRuntimeTests` InlineData flipped to `false`, `PipelineToolPolicyTests` asserts
`pipeline_approve` absent for Review.

### B4 (P3) — misleading 409 on runtime attach/detach
`HasActiveRepositoryOperationAsync` also counts pending/running workstation commands, open pipeline
sessions and streaming chat sessions, but both 409 messages in `ProjectRuntimeHandlers.cs` blamed
GitSync only. Text updated to name all three blockers.

### B5 (P3) — `task_create_subtask` description gap
`optionalMcpTools` silently 400s ("optionalMcpTools requires a built-in profile…") when `profile`
is absent; the description mentioned neither the requirement nor the built-in profile names.
Description updated (`McpSessionTools.cs`): profiles `explorer, implementer, bugfixer, test-writer,
refactorer, docs-writer, build-config, verifier, knowledge-curator`.

### B6 (P3) — `pipeline_start_actor` description gap
The tool did not disclose that the dispatcher normally starts actors automatically (manual recovery
only) and that Actor sessions / subtask-scoped callers are rejected (guard behavior verified live
in E4/E5). Description updated (`McpPipelineApiTools.cs`); `pipeline_approve` description now also
states the human-session requirement.

### B7 (P2) — `workspace_write`: frequent 404 "Workspace section not found" (user-reported)
Agents frequently hit `Tool error: HTTP 404 [not_found]: Workspace section not found.` on
`workspace_write`. Root cause is a contract gap, not a regression: the CLI tool defaults `mode` to
`append`, and append (or replace) against a missing section returns 404
(`TaskWorkspaceHandlers.cs`); creating a section requires explicit `mode='create'` plus `title` and
`abstract` (≤200 chars each), and replace requires `expectedRevision` plus section authorship. None
of these rules were disclosed in the tool description, so an agent writing its first note with just
`key` + `content` landed in 404.

Verified this is **not** caused by recent changes or daemon/server version drift: the workspace
contract files (`McpWorkspaceApiTools.cs`, `TaskWorkspaceEndpoints.cs`, `TaskWorkspaceHandlers.cs`,
`ApiTokenAuthMiddleware.cs`) have an empty diff between the v0.8.0.2 release (`694de11a`,
2026-12-23) and HEAD, and every workspace hardening commit (9b0c696f, 01fdfe69, 702a7b6f, d0dfcb66,
edc93390) is included in the 0.8.0.2 build — the affected daemon (v0.8.0.2, delivered via the GH
release assets and the daemon-update feature) shares the current server contract.

Fix:
- `workspace_write` description rewritten with the full contract (mode semantics incl. the 404 for
  appending to a missing section, create requires title+abstract, replace requires
  expectedRevision, key/content/title/abstract limits, reserved namespaces).
- The 404 message now differentiates and self-corrects: append → "Workspace section not found;
  create a new section with mode 'create' plus title and abstract."; replace → "…replace requires
  an existing section you authored."

Full 400 surface for reference (`ProblemResults.cs:17,25` maps every kind-less failure to 400):
invalid key (lowercase, ≤160 chars, segments `[a-z0-9-_.]`, no `..`, `//`, leading/trailing `/`),
content 1–8000 chars, mode outside {create, append, replace}, create/replace without title+abstract
≤200 chars, at most 100 sections per task, 500KB total workspace, replace over 20000 chars, replace
without `expectedRevision`, endpoint-level `TaskId mismatch`. The open product question (whether
`append` to a missing section should auto-create instead of 404) was resolved by the user's decision
to split the tool instead — see B8; upsert was deliberately not implemented.

### B8 (P2) — `workspace_write` split into three note tools (user decision)
B7 exposed the deeper problem: one tool with a `mode` argument lets an agent pick the wrong mode
(default `append` + missing section = 404). The user decided to split the tool so the agent cannot
call "the wrong one", and declined the upsert alternative.

Implementation:
- Three canonical tools replace `workspace_write` in the catalog and the CLI:
  `workspace_create_note` (key+title+abstract+content; 409 when the key exists),
  `workspace_append_note` (key+content; 404 when the section is missing; re-appending an already
  present block is an idempotent success), `workspace_replace_note` (key+title+abstract+content+
  expectedRevision; 404 when the section is missing or not authored by the caller's token/session,
  409 on a stale revision). Each description states the full per-tool contract, limits and key rules.
- The wire contract is unchanged: all three POST to the existing `/v1/tasks/{id}/workspace` route
  with a fixed `mode` in the body. No API surface change, so an old daemon (v0.8.0.2, single
  `workspace_write`) works against the new server, and a new daemon works against an old server.
- Enforcement stays route-level, per the middleware's stated design ("maps each role onto the API
  routes"): Planner keeps role-level write access, Review keeps write denial, and an Actor needs a
  grant for any of the three note tools. The legacy `workspace_write` name has no catalog descriptor
  anymore; it survives only as the POST-route sentinel and as a persisted-allowlist compatibility
  grant (`PipelineToolPolicy.LegacyWorkspaceGrantCovers`, applied in `SubtaskScopeGuard.ToolAllowed`,
  `McpStdioServer.IsGrantedToSubtask`, and the middleware's `IsWorkspaceNoteGranted`), so subtasks
  created before the split keep working.
- `McpToolNames.WorkspaceWrite` remains only for the sentinel/legacy shim; `AgentProfileRequiredTools`
  now grants the three note tools to every built-in profile; the Planner/Actor role lists and the
  planner/actor prompts name the right tool per operation.
- Granularity note: per-mode enforcement (an append-only grant that actually blocks create/replace
  calls) would require body-mode mapping or dedicated subroutes in the middleware; today one
  workspace grant covers the route, exactly as the pre-split single tool did. Recorded as a future
  option, not implemented.
- Test coverage: catalog split + legacy-name-absent test, guard legacy/exact-match tests,
  tools-list legacy-grant test, middleware actor grants (create/append/legacy allowed; a
  non-workspace grant still denied), profile required-tools and prompt assertions updated.

### B9-B15 (P3) — contract-trap audit: descriptions/schema vs server validation
Systematic pass over the agent-facing catalog comparing every tool description and schema with the
handler validation (`Result.Failure` messages, domain rules). Most tools are self-correcting: their
server/client messages are clear and actionable, so state-dependent 409s are not description traps.
Seven description gaps were fixed where the server contract was stricter or different than stated:

- **B9 `set_task_status`** — the description said Done "still requires review notes"; the server
  requires review notes AND a completed review run with a check artifact
  (`ChangeTaskStatusHandler.cs:49-56`, `TaskItem.TransitionTo`), and rejects status changes while a
  pipeline session is open or workstation work is queued. Description now states all three.
- **B10 `task_create_subtask`** — added the Planning/Executing stage window, that `allowedMcpTools`
  can only narrow the profile's default grants, the profile path policies (required explicit
  `allowedPaths` / restricted to the default subtree), and `wakePlannerAfter` semantics.
- **B11 `task_review_verdict`** — added the Reviewing-stage requirement with an existing review
  session, and that `reopen_subtask` requires `subtaskId`.
- **B12 `create_task`** — `labelId`/`milestoneId` must be existing project ids; `path` is an
  optional repository-relative file path used for AutoLabel matching when `labelId` is absent.
- **B13 `knowledge_propose`** — the description now enumerates `targetKind` values (ContextSection,
  Decision, Constraint, Milestone, ProjectDescription, TaskDescription, RepoPatch), and the client
  error lists the supported kinds via `Enum.GetNames` instead of the unhelpful
  "must be a supported ContentTargetKind".
- **B14 `constraint_propose`** — `kind` values (Must, MustNot, Security, Compliance) now enumerated,
  matching `create_constraint`.
- **B15 `pipeline_force_close`** — disclosed that only the Approved or ReopenedForRevision stage can
  be closed (`TaskItem.ClosePipeline`).
- Cosmetic: `workspace_append_note` description reworded (appending near the 20000-char section
  limit fails with 409).

Tripwire refinement: the tools/list "no shell" guards (`Assert.DoesNotContain("exec", …)`) tripped
on legitimate prose — the new B10 text says "Executing pipeline stage". Replaced in
`McpStdioServerTests` and `McpApiToolsTests` with a shared `AssertNoShellOrExecTools` helper: prose
is checked whole-word (`\bexec\b`, case-insensitive) and tool NAMES are still checked by substring.
Guard intent unchanged: the catalog must not advertise shell/exec tools.

Audited and sound (no changes): `context_compile` (all validation rules already disclosed),
`land_request`/`land_status`/`land_revert` (approved-stage requirement disclosed; every 409 is
actionable), `subtask_report_result`/`pipeline_fail_subtask` (limits enforced client-side with the
exact message), `claim_task`, `set_task_dependencies` (self-dependency/clear not-found messages),
`set_task_substage`, steps tools, `task_attach_file`, `task_read_attachment`, `update_task` and
`add_review_notes` (`expectedContentRevision` disclosed and enforced), version tools,
`workspace_read`/`workspace_index`, all code tools (`read_file` paging, hash semantics), session
and model tools, remaining govern/milestone/catalog tools.

## Documented findings (not fixed)

- **F7 — phase models shadow RoleBindings; no API/MCP surface to set them.**
  `PipelineSupport.State.cs:72-78`: as soon as one `TaskPhases` row exists (new tasks are created
  with `understand`/`do`/`check` rows), `RoleBindings` are never consulted. `pipeline_start` then
  returns 409 "No Planner model is configured for this project." even with a valid Planner binding —
  reproduced live twice (E5 workaround and `phase-fix-verify.ps1`). Only the Web UI
  (SetTaskPhaseModel) can set a phase model. Suggested follow-up: an API/MCP surface for phase
  models, a binding fallback when the phase model is null, or a precise error message.
- **Human-only tools are advertised in the role-less catalog.** `RequireHuman` endpoints
  (model/proxy tools, milestone writes, report generation, context-node upsert/delete, constraint
  and decision lifecycle writes, `add_task_comment`, `add_label_path`, `pipeline_approve`) appear in
  `tools/list` for every caller; a plain `bcn_` token gets a bare `HTTP 403: Forbidden.` (no
  RFC 7807 detail). They work through JWT-MCP (human). Suggested follow-up: filter the catalog by
  actor type or return problem+json.
- **`knowledge_proposals` is reverse-asymmetric** — `RequireApiToken`, so human JWT-MCP gets 403.
  By design (agent-only surface; humans use the UI REST routes). Documented.
- **`list_tasks`/`get_task` gate asymmetry** — `TaskEndpoints.cs:58` vs `:59-60`. Policy decision;
  documented, not changed.
- **No MCP tools for pipeline/session/subtask cancel, restart, or review-check.** Agents can only
  reach those via REST (and review-check only via a completed device command). Harness-only agents
  dead-end; `pipeline_force_close` only works from Approved/ReopenedForRevision
  (409 "Cannot close pipeline from stage Closed" — live in E6). Suggested follow-up: consider MCP
  surfaces or document the REST routes in `mcp-host.md`.
- **`get_changed_scope` / `get_signatures(changed)` intermittent "git timed out"** — 10 s cap in
  `GitScope.cs:116` on large dirty trees; environment-dependent.
- **"Actor subtask is no longer active."** is returned for subtasks in `Pending` state (the guard
  treats any non-`InProgress` state as inactive); wording is misleading.
- **`tools/list` without a pipeline role env var** returns an empty list with no diagnostics
  (fail-closed by design; documented).
- **Artifact staleness** — the local `artifacts/daemon-win-x64/beacon.exe` copy is v0.7.3.7
  (71 tools, 04.11.2026) while source is v0.8.0.3 (95 tools). Fleet daemons run v0.8.0.2 delivered
  via the GH release assets and the daemon-update feature; the workspace contract is identical
  between 0.8.0.2 and HEAD, so the local staleness is unrelated to the B7 404s (source now carries
  97 tools after the B8 split). Rebuilding the
  local artifact is blocked: the current opencode MCP server (PID 15656) runs from that exact file
  and Windows locks it. After restarting the session, run: `pwsh scripts\publish-daemon.ps1 -Rid win-x64`.

## Per-tool status (97)

Status: **OK** = verified or statically sound, no findings; **FIXED-B#** = bug fixed in this audit;
**SPLIT-B8** = replaced by the workspace note split; **HUMAN** = `RequireHuman` endpoint — works via
JWT-MCP, plain API tokens get 403 (see findings).

### Local files & workspace (16)
| Tool | Status | Notes |
|---|---|---|
| read_file | OK | |
| write_file | OK | version-source mutation rejected |
| apply_patch | OK | |
| get_tree | OK | |
| search_code | OK | |
| get_changed_scope | OK | NOTES: intermittent "git timed out" on large dirty trees |
| get_signatures | OK | NOTES: same git-timeout exposure for changed-file mode |
| get_callers | OK | |
| hash_file | OK | |
| hash_text | OK | |
| hash_range | OK | |
| workspace_index | OK | |
| workspace_read | OK | |
| workspace_create_note | SPLIT-B8 | replaces workspace_write; create contract (409 on existing key) in the description |
| workspace_append_note | SPLIT-B8 | replaces workspace_write; append contract (404 on missing section, idempotent re-append) in the description |
| workspace_replace_note | SPLIT-B8 | replaces workspace_write; replace contract (authorship + expectedRevision) in the description |

### Context & knowledge (13)
| Tool | Status | Notes |
|---|---|---|
| context_compile | OK | taskId must match pinned BEACON_TASK_ID in role sessions |
| list_context_nodes | OK | non-human tokens see Reviewed sections only |
| get_context_node | OK | same Reviewed-only rule |
| upsert_context_node | HUMAN | |
| delete_context_node | HUMAN | |
| export_agents_md | OK | |
| release_context | OK | |
| context_create_draft | OK | draft lands in the human review inbox |
| knowledge_propose | FIXED-B13 | subtask grant enforcement verified live (E6); targetKind values enumerated in description + client error |
| knowledge_proposals | OK | NOTES: RequireApiToken — human JWT-MCP gets 403 (by design) |
| knowledge_withdraw | OK | |
| constraint_propose | OK | |
| decision_propose | OK | |
| constraint_propose | FIXED-B14 | kind values enumerated |

### Constraints, decisions, roadmap, labels, reports (27)
| Tool | Status | Notes |
|---|---|---|
| list_constraints / get_constraint | OK | |
| create_constraint / activate_constraint / reject_constraint | HUMAN | |
| list_decisions / get_decision | OK | |
| record_decision / accept_decision / deprecate_decision / supersede_decision | HUMAN | |
| list_milestones / get_milestone | OK | |
| create_milestone / update_milestone / delete_milestone / close_milestone / reopen_milestone | HUMAN | |
| list_labels / match_label | OK | |
| add_label_path | HUMAN | |
| list_reports / get_report | OK | |
| generate_report | HUMAN | |

### Tasks & project (16)
| Tool | Status | Notes |
|---|---|---|
| list_tasks | OK | NOTES: gate asymmetry vs get_task (TaskEndpoints.cs:58 vs :59-60) |
| get_task | OK | |
| create_task | FIXED-B12 | live (phase B); path/AutoLabel + id existence disclosed |
| update_task | OK | |
| set_task_status | FIXED-B9 | Done requires review notes AND a completed check-proof review run |
| set_task_substage | OK | |
| claim_task | OK | |
| add_task_comment | HUMAN | |
| set_task_dependencies | OK | |
| add_review_notes | OK | |
| list_task_steps / add_task_step / toggle_task_step / delete_task_step | OK | |
| finish_work | OK | guarded CAS finish; 409 contract per AGENTS.md |
| get_project | OK | |

### Attachments (3)
| Tool | Status | Notes |
|---|---|---|
| task_attach_file | OK | Actor-optional grant verified live (E6) |
| task_list_attachments | OK | |
| task_read_attachment | OK | |

### Pipeline (14)
| Tool | Status | Notes |
|---|---|---|
| pipeline_start | OK | live (E5/E6/verify); blocked by F7 when phase models are unset |
| pipeline_start_actor | FIXED-B6 | guard rejection for restricted subtasks is correct (live E4/E5) |
| pipeline_launch_session | OK | live (E6 device protocol) |
| pipeline_fail_subtask | OK | Actor terminal tool; description accurate |
| pipeline_start_review | OK | live (E6) |
| pipeline_approve | FIXED-B3 + HUMAN | removed from Review catalog; prompt fixed |
| pipeline_force_close | FIXED-B15 | only from Approved/ReopenedForRevision (live E6 409); now disclosed |
| land_request | OK | server-validated; 409 by design outside Approved (live E6) |
| land_status | OK | live (E6) |
| land_revert | OK | Planner-only |
| task_create_subtask | FIXED-B5 + B10 | profile requirement, names, stage window, narrowing-only grants, path policies, wakePlannerAfter documented |
| subtask_report_result | OK | Actor-session default subtaskId verified live (E6) |
| task_review_verdict | FIXED-B11 | plain token 403 correct; Review harness works (live E4/E6); Reviewing-stage + reopen subtaskId disclosed |
| task_pipeline_status | FIXED-B2 | Actor advertised-vs-rejected fixed |

### Models & proxy (7)
| Tool | Status | Notes |
|---|---|---|
| model_bind / model_status / model_upsert / model_delete / model_unbind | HUMAN | forbidden for Actor role; absent from Planner/Review catalogs |
| proxy_reload / proxy_unload | HUMAN | |

### Version & release (4)
| Tool | Status | Notes |
|---|---|---|
| version_check | OK | |
| version_impact | OK | |
| get_task_version_impact | OK | |
| review_version_impact | OK | Review-only |

## Verification log

- Build: `dotnet build ProjectBeacon.sln` — 0 warnings, 0 errors (TreatWarningsAsErrors on).
- Domain.Tests: 381/381 passed.
- Application.Tests: 1649 passed, 0 failed, 3 skipped.
- Cli.Tests: 949 passed, 1 failed, 2 skipped — the failure is the known environment-dependent
  `AgentTaskGitOperationsTests.GitPublish_RefusesLocalOriginWithoutPushingTaskBranch` (GitHub CLI
  auth unavailable; identical to baseline), the skips are Windows symlink limitations. Both new
  regression tests passed (total 952 = baseline 950 + 2).
- Infrastructure.Tests: 161/161 passed.
- API.Tests: without the skip lane 135 failures, all the same environmental
  `POSTGRES_APP_PASSWORD`/app-role configuration error (matches the documented pattern in
  `product-functionality-audit-journal.md:1406`). Sanctioned skip lane
  (`BEACON_TEST_SKIP_POSTGRES=1`): 261 passed, 0 failed, 120 reported Postgres skips.
- Web.Tests: same environmental pattern (30 failures without the lane); skip lane: 517 passed,
  0 failed, 3 reported Postgres skips.
- Live: cancel-session and cancel-subtask return 200 after B1 (`phase-fix-verify2.ps1`); F7
  reproduced (409 with a valid Planner binding present); audit environment fully cleaned up
  (devices revoked, backends deleted, bindings removed, `TaskPhases.ModelBackendId` reset,
  runtimes detached).
- Second round after B7: build 0 warnings / 0 errors; Application.Tests 1649 passed, 0 failed,
  3 skipped; Cli.Tests 949 passed, 1 known environment-dependent failure, 2 skipped — no new
  failures from the description and 404-message changes.
- Third round after the B8 workspace split: build 0 warnings / 0 errors; Domain.Tests 381/381;
  Application.Tests 1649 passed, 0 failed, 3 skipped; Cli.Tests 957 total (baseline 952 + 5 new
  tests), 954 passed, 1 known environment-dependent failure, 2 skipped; Infrastructure.Tests
  161/161; API.Tests skip lane 261 passed, 0 failed, 120 skipped; Web.Tests skip lane 517 passed,
  0 failed, 3 skipped. No new failures.
- Fourth round after the B9-B15 description audit: full solution build 0 warnings / 0 errors;
  Cli.Tests 957 total, 954 passed, 1 known environment-dependent failure, 2 skipped — the three
  tools/list tests (including the refined `AssertNoShellOrExecTools` guard) pass with the new
  descriptions. Application/API/Web/Infrastructure unchanged by this round (Cli-only edits) and
  green from the third round. New descriptions reach the fleet only after the daemon artifact is
  rebuilt (`pwsh scripts\publish-daemon.ps1 -Rid win-x64`, blocked while PID 15656 runs from it).