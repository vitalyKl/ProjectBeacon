namespace ProjectBeacon.Cli.Client.TaskMemory;

/// <summary>Stable kinds for task-journal events. Context-overflow events are harness telemetry, not journal entries.</summary>
internal static class TaskMemoryJournalKind
{
    public const string ContractUpdated = "contract_updated";
    public const string ClarificationAdded = "clarification_added";
    public const string RequirementUpdated = "requirement_updated";
    public const string PlanItemAdded = "plan_item_added";
    public const string PlanItemUpdated = "plan_item_updated";
    public const string PlanItemCompleted = "plan_item_completed";
    public const string PlanReordered = "plan_reordered";
    public const string KnowledgeCreated = "knowledge_created";
    public const string KnowledgeUpdated = "knowledge_updated";
    public const string KnowledgeLinked = "knowledge_linked";
    public const string KnowledgeArchived = "knowledge_archived";
    public const string CheckpointSaved = "checkpoint_saved";
    public const string TaskRecovered = "task_recovered";
}