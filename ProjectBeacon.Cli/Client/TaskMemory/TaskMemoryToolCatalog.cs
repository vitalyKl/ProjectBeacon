namespace ProjectBeacon.Cli.Client.TaskMemory;

using System.Text.Json.Nodes;

/// <summary>
/// The Task Memory tool definitions exposed to pipeline agents, plus the name set the executor
/// dispatches on. Project/task/subtask identity is never a tool argument: it comes from the
/// authorized <c>AgentHarnessAuthorization</c>, so a session cannot address another task's memory.
/// </summary>
internal static class TaskMemoryToolCatalog
{
    public const string PlanCreate = "task_plan_create";
    public const string PlanRead = "task_plan_read";
    public const string PlanAddItem = "task_plan_add_item";
    public const string PlanUpdate = "task_plan_update";
    public const string PlanReorder = "task_plan_reorder";
    public const string PlanComplete = "task_plan_complete";
    public const string KnowledgeSave = "knowledge_save";
    public const string KnowledgeUpdate = "knowledge_update";
    public const string KnowledgeSearch = "knowledge_search";
    public const string KnowledgeRead = "knowledge_read";
    public const string KnowledgeLink = "knowledge_link";
    public const string KnowledgeArchive = "knowledge_archive";
    public const string Checkpoint = "task_checkpoint";
    public const string CheckpointRead = "task_checkpoint_read";
    public const string CheckpointHistory = "task_checkpoint_history";
    public const string Recover = "task_recover";

    private static readonly HashSet<string> AllNames = new(StringComparer.Ordinal)
    {
        PlanCreate, PlanRead, PlanAddItem, PlanUpdate, PlanReorder, PlanComplete,
        KnowledgeSave, KnowledgeUpdate, KnowledgeSearch, KnowledgeRead, KnowledgeLink, KnowledgeArchive,
        Checkpoint, CheckpointRead, CheckpointHistory, Recover
    };

    public static bool IsTaskMemoryTool(string? name) => name is not null && AllNames.Contains(name);

    public static IReadOnlyList<JsonObject> Definitions() =>
    [
        Tool(PlanCreate,
            "Create or reset the task contract: the verbatim original request, plus constraints, acceptance criteria, requirements, and clarifications. The original request is preserved and never overwritten by later updates.",
            new JsonObject
            {
                ["originalRequest"] = Str("The user's original request, verbatim."),
                ["constraints"] = StrArr("Hard constraints that must not be violated."),
                ["acceptanceCriteria"] = StrArr("Objective criteria that prove completion."),
                ["requirements"] = StrArr("Requirement statements the contract must satisfy."),
                ["clarifications"] = StrArr("Clarification questions or answers recorded against the contract.")
            },
            "originalRequest"),

        Tool(PlanRead,
            "Read the current task contract and plan items (ids, titles, statuses, order, dependencies, revisions) in execution order. Use before planning or resuming work.",
            new JsonObject { }),

        Tool(PlanAddItem,
            "Add a plan item to the task plan. Dependencies reference existing item ids; the service rejects cycles and missing parents.",
            new JsonObject
            {
                ["title"] = Str("Short imperative title of the work item."),
                ["description"] = Str("Detailed description of what the item covers."),
                ["parentId"] = Str("Guid of the parent plan item, when this is a sub-step."),
                ["dependencies"] = Arr(new JsonObject { ["type"] = "string" }, "Guids of plan items that must complete first."),
                ["acceptanceCriteria"] = StrArr("Criteria that prove this item is done."),
                ["order"] = Int("Explicit execution order within the plan."),
                ["justification"] = Str("Why this item is needed.")
            },
            "title"),

        Tool(PlanUpdate,
            "Update a plan item (title, description, status, dependencies). Supply expectedRevision to avoid lost updates. Completion must go through task_plan_complete with evidence; cancelling or deferring requires a justification.",
            new JsonObject
            {
                ["itemId"] = Str("Guid of the plan item to update."),
                ["expectedRevision"] = Int("The revision the item must currently have."),
                ["title"] = Str("New title."),
                ["description"] = Str("New description."),
                ["status"] = Str("pending, in_progress, blocked, cancelled, or deferred."),
                ["dependencies"] = Arr(new JsonObject { ["type"] = "string" }, "New dependency item ids."),
                ["justification"] = Str("Reason for a status change such as cancellation or deferral.")
            },
            "itemId"),

        Tool(PlanReorder,
            "Reorder plan items. Provide the complete ordered list of item ids exactly once; a partial or duplicated ordering is rejected.",
            new JsonObject
            {
                ["orderedItemIds"] = Arr(new JsonObject { ["type"] = "string" }, "Every plan item id in the new execution order.")
            },
            "orderedItemIds"),

        Tool(PlanComplete,
            "Mark a plan item completed. Requires every dependency to be completed and either verification evidence references or a verification note. Supply expectedRevision to avoid lost updates.",
            new JsonObject
            {
                ["itemId"] = Str("Guid of the plan item to complete."),
                ["expectedRevision"] = Int("The revision the item must currently have."),
                ["verificationNote"] = Str("How completion was verified."),
                ["evidenceRefs"] = StrArr("References (files, tests, commits, knowledge ids) proving completion.")
            },
            "itemId"),

        Tool(KnowledgeSave,
            "Save a typed knowledge entry with tags, sources, confidence, and task or subtask scope.",
            new JsonObject
            {
                ["type"] = Str("One of: Fact, Architecture, Decision, Finding, Constraint, CodeReference, TestResult, Issue, Risk, Procedure, Summary."),
                ["title"] = Str("Short title of the knowledge."),
                ["content"] = Str("Full knowledge content."),
                ["tags"] = StrArr("Search tags."),
                ["scope"] = Str("Task (shared) or Subtask (scoped to one subtask). Default: Task."),
                ["subtaskId"] = Str("Subtask guid; required when scope is Subtask."),
                ["confidence"] = Str("One of: Verified, AgentConclusion, Hypothesis, UserDecision, ExternalSource. Default: AgentConclusion."),
                ["sources"] = StrArr("Source references (files, URLs, commits)."),
                ["planRefs"] = StrArr("Plan item ids this knowledge relates to.")
            },
            "type", "title", "content"),

        Tool(KnowledgeUpdate,
            "Update a knowledge entry. Supersedes it into a new version and retains the previous version in history. Supply expectedVersion to avoid lost updates.",
            new JsonObject
            {
                ["entryId"] = Str("Guid of the knowledge entry to update."),
                ["expectedVersion"] = Int("The version the entry must currently have."),
                ["title"] = Str("New title."),
                ["content"] = Str("New content."),
                ["tags"] = StrArr("Replacement tags."),
                ["confidence"] = Str("New confidence level."),
                ["sources"] = StrArr("Replacement sources."),
                ["planRefs"] = StrArr("Replacement plan references.")
            },
            "entryId"),

        Tool(KnowledgeSearch,
            "Search task knowledge. Returns compact results (id, type, title, tags, confidence, version) without full content; read an entry with knowledge_read. Honours subtask scope separation.",
            new JsonObject
            {
                ["query"] = Str("Keyword matched against title, content, and tags."),
                ["type"] = Str("Restrict to one knowledge type."),
                ["tags"] = StrArr("Restrict to entries carrying any of these tags."),
                ["subtaskId"] = Str("Scope to shared task knowledge plus this subtask's knowledge."),
                ["includeArchived"] = Bool("Include outdated/archived entries (default: false)."),
                ["take"] = Int("Maximum results (default: 50).")
            }),

        Tool(KnowledgeRead,
            "Read the full content and version history of one knowledge entry.",
            new JsonObject
            {
                ["entryId"] = Str("Guid of the knowledge entry to read.")
            },
            "entryId"),

        Tool(KnowledgeLink,
            "Link a knowledge entry to plan items, sources, or tags. Merges without duplicating existing references.",
            new JsonObject
            {
                ["entryId"] = Str("Guid of the knowledge entry to link."),
                ["planRefs"] = StrArr("Plan item ids to link."),
                ["sources"] = StrArr("Source references to link."),
                ["tags"] = StrArr("Tags to link.")
            },
            "entryId"),

        Tool(KnowledgeArchive,
            "Mark a knowledge entry Outdated or Archived without deleting it. Archived entries are excluded from default search.",
            new JsonObject
            {
                ["entryId"] = Str("Guid of the knowledge entry to archive."),
                ["target"] = Str("Outdated or Archived.")
            },
            "entryId", "target"),

        Tool(Checkpoint,
            "Save a checkpoint snapshot of the current task state for recovery after an interruption. Completed/active/remaining items and blockers are derived from the plan automatically; supply worktree facts.",
            new JsonObject
            {
                ["trigger"] = Str("One of: PlanItemCompleted, ResearchResult, PlanStructureChanged, WorktreeChanged, BeforeCompaction, BeforeHandoff, AfterRecovery, BeforeFinish, Threshold, Manual."),
                ["changedFiles"] = StrArr("Files changed in the worktree."),
                ["worktreeState"] = Str("Git worktree state description."),
                ["testResults"] = StrArr("Summary lines of test results.")
            }),

        Tool(CheckpointRead,
            "Read the most recent checkpoint for this task, if any.",
            new JsonObject { }),

        Tool(CheckpointHistory,
            "Read all checkpoints for this task, newest first.",
            new JsonObject { }),

        Tool(Recover,
            "Recover task state after an interruption: returns the contract, plan, recent journal, latest checkpoint, and whether recovery is needed. Does not mutate state.",
            new JsonObject { })
    ];

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
                ["additionalProperties"] = false
            }
        }
    };

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject StrArr(string description) =>
        new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = description };

    private static JsonObject Int(string description) => new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject Arr(JsonObject items, string description) =>
        new() { ["type"] = "array", ["items"] = items, ["description"] = description };
}