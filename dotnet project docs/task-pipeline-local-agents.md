# Task pipeline (current contract)

The implementation log is historical: `archive/docs/task-pipeline-local-agents-log.md`. Do not implement from it. Architecture: `ProjectBeacon-design-doc-v3.md`.

## Phases

Each role is a new session. Prompt text is `SessionPrompts`.

1. **Planning.** The planner sees the task title, description, and project name. It creates subtasks with instructions and optional `AllowedMcpTools` / `AllowedPaths`. It does not implement the task.
2. **Executing.** The actor sees only that subtask's ID and instructions, plus the allowed-tool and allowed-path lists when they are non-empty. It does not see the planner transcript or the parent task. It reports a diff reference and a summary.
3. **Review.** The reviewer sees the task text and, for each subtask, the instructions, diff ref, and summary. It does not see the other transcripts. The verdict is approve, or reopen one subtask with a fix note.
4. **Close.** Approve moves the task to approved; the user confirms close. Force-close is a separate path and records that review was skipped.

## Execution

Pipeline execution runs on a project-attached, online workstation through the runtime selected in that workstation's settings. Native is the default and stable runtime; `MafAgentRuntime` is an opt-in experimental alternative. The selected workstation must declare a supported runtime (`native` or `maf`), and the relevant pipeline role must resolve to an existing model backend (the semantic task phase when phases are configured, otherwise the project role binding). Beacon selects implicitly only when exactly one attached supported workstation is online; multiple online choices require explicit selection. Legacy workstation settings without a runtime value resolve to Native; unsupported or ambiguous values fail closed. Old transcript-directory settings are read only as a migration alias.

`ManualSessionSpawner` is the `ISessionSpawner` registered for pipeline sessions. It resolves the role model and prepares the launch spec; it does not spawn a process. `StartPipeline` creates the planner session and the task page immediately launches it. The workstation command `RunPipelineSession` is then claimed and executed by the daemon's selected runtime (`NativeAgentRuntime` by default, `MafAgentRuntime` when the workstation explicitly opts in). Planner, Actor and Review use the same command path. Each command pins its runtime; server launch, Harness-token issuance and daemon dispatch reject a configured/active mismatch before the command can execute in a worktree.

`LaunchSessionHandler` must reject a session if no online workstation executor or model is available, or if the selected runtime does not match the runtime reported by the active heartbeat. It must never change `Ready` to `Active` without enqueuing a real workstation command. Native remains the stable/default runtime; MAF is experimental and is not production-approved until live acceptance and the paired performance benchmark are complete.

The task pipeline query exposes server-computed preflight state. The UI disables Start/Launch actions when the required workstation or role model is missing and displays the reason. Legacy workstation settings are migrated to the Native runtime.

### Reasoning effort dispatch

Agent profile reasoning effort is an optional preference, not a mandatory API default. Pipeline launch forwards only explicit `low`, `high` or `xhigh`. Empty/Default, built-in semantic values such as `medium` or `low-medium`, and unsupported legacy snapshot values omit `reasoning_effort`, allowing the selected model/chat template to choose its default. The workstation daemon validates the payload again and discards every value outside that same allowlist before constructing `AgentPromptControls`. The profile editor exposes Default, low, high and xhigh; existing saved subtasks retain their snapshot, but unsupported legacy values are treated as Default at dispatch.

Progress snapshots are posted by the daemon while an agent turn runs. They update `PipelineSession.ActivityJson` and `LastActivityAt`; a missing recent signal is displayed as stale rather than as active work. A command that is still Pending is shown as queued, not as an agent actively generating. Command completion persists `FailureReason`. A failed Actor command also marks its still-InProgress subtask Failed, so review and retry logic cannot be blocked by an orphaned status. Retrying a failed session creates a new session using the current role binding and preserves the previous attempt for diagnosis.

## Actor queue and timeouts

The Planner creates subtasks only; it does not launch Actors. When the Planner command completes (including a failure after partial planning), the server starts the oldest Pending subtask. After each Actor command completes, the server starts the next Pending subtask. Only one Actor session per task may be queued or running at a time. Queue advancement is guarded by a task-row update and the Pending-to-InProgress subtask transition, so duplicate completion callbacks or concurrent dispatchers converge on the same open session. Review remains manual after all subtasks are Done or Failed.

The workstation daemon processes one command at a time. The model `Concurrent` setting controls llama-swap residency groups; it does not opt a task pipeline into parallel Actor execution. Actor sessions for a task are serialized independently of that setting.

Pipeline turns use a 75-minute server lease. Workstation settings expose a 15–60 minute absolute limit (default 60) and a no-progress timeout (default 15 minutes). Transcript, tool-call, and form changes reset the no-progress timer; periodic polling and elapsed-duration counters do not. The absolute limit remains the final safety cap.

## Scope fields

`AllowedMcpTools` and `AllowedPaths` are persisted on the subtask and copied into the actor prompt. The assigned subtask ID is also included in the prompt and bound from the trusted `BEACON_SUBTASK_ID` environment for actor lifecycle calls. If the model omits `subtaskId` when reporting success or failure, the MCP host supplies the assigned ID; an explicitly supplied different ID is rejected. These lifecycle tools remain limited to the actor's own in-progress subtask.

## What does not run the pipeline

`ProjectBeacon.Worker` only expires sessions, API tokens, password-reset tokens, and invites. It does not launch planner, actor, or review sessions. The workstation daemon executes `RunPipelineSession` commands; the API only prepares, queues, and tracks those commands.

## Not the same as cold diff review

Pipeline review is the product's reviewer session and verdict. `Skills/cold-diff-review.md` is an isolated reading of a git diff before push. One does not substitute for the other.


### Completed task and delivery proof lifecycle

- `RestartPipeline` is for an incomplete pipeline run. The server rejects the request when the task is `Done`, the pipeline is `Closed`, or an immutable `RemoteLandingProof` exists for that project/task.
- A successful external GitHub merge creates a proof unique to the project/task and closes the pipeline. That proof is historical delivery evidence; it is not cleared or relabeled as evidence for a later run.
- Continue work after a verified delivery in a follow-up task or hotfix flow. Do not restart/reset a completed task to erase its delivery identity.


### Local eval and review-check cancellation

- Eval and review-check subprocesses receive the caller's cancellation token. On cancellation, `ProcessRunner` kills the complete child process tree, waits for the direct process to exit and drains redirected output before the caller can clean up its isolated worktree.
- This is distinct from Pipeline agent Stop/Ack: it applies to the bounded local eval/review-check process, not to an interactive Planner/Actor model turn.


### Pipeline retry attempt lineage

- Every Planner, Actor and Review session is a durable attempt row. The first attempt is numbered 1; each explicit retry increments its parent session's attempt number and records the immediately preceding PipelineSession ID; independent Planner/Actor turns form separate chains.
- Retrying never overwrites the failed/closed session. `Subtask.ReopenCount` remains a separate subtask lifecycle value and is not used as the Pipeline attempt number.
- API and Task UI expose the attempt number; `RetryOfSessionId` remains a safe session identifier for history navigation and future analytics.
