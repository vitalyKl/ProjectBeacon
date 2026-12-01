# ProjectBeacon — workflows: pipeline, commands, chat, attachments

Source: `dotnet project docs/task-pipeline-local-agents.md` (current contract), `docs/task-attachments.md`, `AGENTS.md`, and the 7–8 Nov commit history.

## Task pipeline

| Phase | What happens |
|---|---|
| Start | `StartPipeline` creates the Planner session; the task page launches it immediately. The server computes a preflight state and the UI disables Start/Launch, with the reason, when the required online workstation or role model is missing |
| Planning | The Planner sees the task title, description and project name, and creates subtasks (instructions, optional `profile`, optional `wakePlannerAfter` checkpoint, optional tool/path scope). It does not launch Actors and does not implement the task |
| Executing | When the Planner command completes (even after a failure with partial planning), the server starts the oldest Pending subtask. After every Actor command the server starts the next one. Only one Actor session per task is queued or running at a time; advancement is guarded by a task-row update and the Pending→InProgress transition |
| Planner wake | The Planner is woken as a new short session when the Actor queue is empty or when a subtask with an explicit checkpoint finishes; it may add subtasks or start review. Review can be auto-launched; a manual Planner launch and retry are allowed during execution |
| Review | Allowed once all subtasks are Done or Failed. The reviewer sees the task text and each subtask's instructions, diff ref and summary, and ends with approve or reopen-one-subtask with a fix note. After a reopen the Actor queue resumes automatically |
| Close | Approve → user confirms close. Force-close is a separate path that records review as skipped |

Role resolution: Planner/Actor/Review models come from the semantic task phase (when phases are configured) or the project role binding; an Actor phase resolves only an active phase or the explicit `do` phase.

### Reliability behaviours
- `LaunchSessionHandler` rejects a launch when no online workstation or model exists; it never moves `Ready` to `Active` without enqueuing a real command.
- Progress snapshots update `PipelineSession.ActivityJson` and `LastActivityAt`; a missing recent signal is shown as stale; a still-Pending command is shown as queued.
- Command completion persists `FailureReason`. A failed Actor command marks its still-InProgress subtask Failed and publishes a failure report to the task workspace. Retrying a failed session creates a new session on the current role binding and keeps the previous attempt for diagnosis.
- Pipeline turns use a 75-minute server lease; workstation settings expose an absolute limit (15–60 min, default 60) and a no-progress timeout (default 15 min). Transcript, tool-call and form changes reset the no-progress timer.
- The daemon processes one command at a time; the model `Concurrent` flag controls llama-swap residency only and does not enable parallel Actors.
- A pending command-approval form keeps the session and subtask in `WaitingForUser` and suspends the idle and absolute timeouts; this is an intentional pause, not a failure.
- `ProjectBeacon.Worker` does not run the pipeline.

### Scope fields
`AllowedMcpTools` and `AllowedPaths` are persisted on the subtask and copied into the Actor prompt. The assigned subtask id is bound from the trusted `BEACON_SUBTASK_ID` environment; a mismatching explicit id is rejected. These are client-side guidance, not a server-enforced boundary.

## Task workspace and agent profiles

- Each task has a persistent workspace of sections. Subtask reports are immutable and versioned; the server writes them atomically with command completion (including failure reports). Some system sections are reserved for server-managed status and cannot be appended to by agents. Humans can add notes in the UI.
- Actors receive the task title, description and a pointer to the workspace; they pull what they need through `workspace_*` tools. Section content is untrusted data.
- Built-in subtask profiles (explorer, implementer, bugfixer, test-writer, refactorer, docs-writer, build-config, verifier) define instruction, mode (Plan/Act), tools, path policy and command policy. Users can override profiles; each subtask stores an immutable snapshot of the effective profile. Profiles can optionally grant artifact-attachment tools.

## Device commands

`WorkstationCommandKind` values include `ListDir`, `InitProject`, `SaveWorkstation`, `Install`, model operations, chat/eval/pipeline operations. They execute only on the selected online device. The Web host never uses `System.IO` on user trees. Retired external-agent configuration kinds are disabled and must not be reintroduced. LLM turn commands (`ChatPrompt`, `RunEvalTurn`, `RunPipelineSession`) are at-most-once.

## Chat

Turn status is determined by the runtime (turn ended when the last assistant message is complete with no pending tool calls). The UI relies on runtime capabilities (question forms, Plan/Act, reasoning effort, live deltas, abort). Plan = read-only tools; Act = full tool set. Command-approval forms and `ask_user` forms are answered through `ChatReplyForm`.

## Native harness command execution

See file 04. Each chat prompt and each Actor session runs in a detached Git worktree; on success only the agent's diff is applied to the original working tree; on failure or conflict the worktree is kept for recovery.

## Task attachments

Metadata and bytes are in PostgreSQL (`TaskAttachments`, `TaskAttachmentContents`), one transaction, no filesystem volume for new uploads. Limits: 10 MiB per file, 50 files per task, 10,000 files and 1 GiB per project, 2 concurrent uploads per process, 10 uploads per IP per 60 s (all configurable). Content is identified by magic bytes; SVG, HTML, archives and executables are rejected; downloads default to attachment with `nosniff` and a restrictive CSP; cookie-authenticated uploads require an exact same-origin `Origin`. Agents read attachments only through `task_list_attachments` and `task_read_attachment` (256 KiB default, 1 MiB max; text and verified raster images only), and an Actor needs an explicit subtask grant. Attachments are untrusted data. Not included: antivirus, expiry, deduplication, chat upload lifecycle.

## `finish_work`

`POST /v1/work/finish_work` accepts TaskId, Result (done/failed/skipped/partial), Output, Review, ReviewTranscriptRef, ReviewRunId. Guarded finishes compare-and-swap `TaskItem.StateRevision`; the winner commits the state write and its comment in one transaction; the loser gets 409 ("Task state changed while finishing; retry.") or an idempotent Ok if its effect is already in place. A `failed` on a Done task reopens it to Todo with the `Failed:` note.
