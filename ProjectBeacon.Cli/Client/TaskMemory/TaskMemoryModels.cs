namespace ProjectBeacon.Cli.Client.TaskMemory;

using System.Text.Json.Nodes;
using ProjectBeacon.Domain.Enums;

/// <summary>Execution state of one plan item. Mirrors the TZ plan-item status set.</summary>
internal enum TaskPlanItemStatus
{
    Pending,
    InProgress,
    Completed,
    Blocked,
    Cancelled,
    Deferred
}

/// <summary>Whether a knowledge entry or journal event is scoped to the whole task or one subtask.</summary>
internal enum TaskMemoryScope
{
    Task,
    Subtask
}

/// <summary>Knowledge-entry taxonomy from the TZ task knowledge base.</summary>
internal enum KnowledgeEntryType
{
    Fact,
    Architecture,
    Decision,
    Finding,
    Constraint,
    CodeReference,
    TestResult,
    Issue,
    Risk,
    Procedure,
    Summary
}

/// <summary>How a knowledge claim is warranted; a hypothesis is never a verified fact.</summary>
internal enum KnowledgeConfidence
{
    Verified,
    AgentConclusion,
    Hypothesis,
    UserDecision,
    ExternalSource
}

/// <summary>Currency of a knowledge entry. Outdated and archived entries are retained, never deleted.</summary>
internal enum KnowledgeFreshness
{
    Current,
    Outdated,
    Archived
}

/// <summary>What triggered a checkpoint, from the TZ checkpoint-creation moments.</summary>
internal enum CheckpointTrigger
{
    PlanItemCompleted,
    ResearchResult,
    PlanStructureChanged,
    WorktreeChanged,
    BeforeCompaction,
    BeforeHandoff,
    AfterRecovery,
    BeforeFinish,
    Threshold,
    Manual
}

/// <summary>One normalized requirement line of the task contract, versioned so edits never destroy the prior text.</summary>
internal sealed class ContractRequirement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Text { get; set; } = string.Empty;
    public int Revision { get; set; } = 1;
    public Guid? SupersedesId { get; set; }
    public Guid? SourceClarificationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A user clarification captured as an event with its date and source-message reference.</summary>
internal sealed class ContractClarification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Text { get; set; } = string.Empty;
    public string? SourceMessageRef { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>The immutable original assignment plus its normalized, versioned requirements.</summary>
internal sealed class TaskContract
{
    public string OriginalRequest { get; set; } = string.Empty;
    public List<string> AcceptanceCriteria { get; set; } = [];
    public List<string> Constraints { get; set; } = [];
    public List<ContractRequirement> Requirements { get; set; } = [];
    public List<ContractClarification> Clarifications { get; set; } = [];
    public int Revision { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One plan item: what must be done, its dependencies, evidence, and revision.</summary>
internal sealed class TaskPlanItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ParentId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public TaskPlanItemStatus Status { get; set; } = TaskPlanItemStatus.Pending;
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public List<Guid> Dependencies { get; set; } = [];
    public List<string> AcceptanceCriteria { get; set; } = [];
    public List<string> KnowledgeRefs { get; set; } = [];
    public List<string> EvidenceRefs { get; set; } = [];
    public string? StatusReason { get; set; }
    public string? StatusAuthor { get; set; }
    public string? EvidenceVerificationNote { get; set; }
    public int Order { get; set; }
    public int Revision { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}

/// <summary>One prior version of a knowledge entry, retained so superseding never loses history.</summary>
internal sealed class KnowledgeRevision
{
    public int Version { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? Author { get; set; }
    public string? Note { get; set; }
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A durable knowledge-base entry: typed, scoped, sourced, confidence-marked, and versioned.</summary>
internal sealed class KnowledgeEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public TaskMemoryScope Scope { get; set; } = TaskMemoryScope.Task;
    public Guid? SubtaskId { get; set; }
    public KnowledgeEntryType Type { get; set; } = KnowledgeEntryType.Fact;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public string? Author { get; set; }
    public KnowledgeConfidence Confidence { get; set; } = KnowledgeConfidence.AgentConclusion;
    public List<string> Sources { get; set; } = [];
    public List<string> PlanRefs { get; set; } = [];
    public int Version { get; set; } = 1;
    public KnowledgeFreshness Freshness { get; set; } = KnowledgeFreshness.Current;
    public List<KnowledgeRevision> History { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A significant task-execution event recorded in the task journal.</summary>
internal sealed class TaskJournalEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public Guid? SubtaskId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Refs { get; set; } = [];
    public string? Author { get; set; }
    public JsonObject? Data { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>A consistent snapshot of task state at a moment, used to recover after interruption.</summary>
internal sealed class TaskCheckpoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public Guid? SubtaskId { get; set; }
    public int PlanRevision { get; set; }
    public int KnowledgeRevision { get; set; }
    public List<string> CompletedItems { get; set; } = [];
    public string? ActiveItem { get; set; }
    public List<string> RemainingItems { get; set; } = [];
    public List<string> Blockers { get; set; } = [];
    public List<string> RecentResults { get; set; } = [];
    public List<string> ChangedFiles { get; set; } = [];
    public string? WorktreeState { get; set; }
    public List<string> TestResults { get; set; } = [];
    public List<string> KnowledgeRefs { get; set; } = [];
    public List<string> JournalRefs { get; set; } = [];
    public CheckpointTrigger Trigger { get; set; } = CheckpointTrigger.Manual;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Observed git state of one task worktree, captured by the caller-injected probe port so this
/// feature stays free of git plumbing. ChangedFiles holds workspace-relative paths (bounded);
/// HeadSha is the worktree HEAD at capture time or null when the worktree has no commit yet.
/// </summary>
internal sealed record WorktreeStateSnapshot(string? HeadSha, IReadOnlyList<string> ChangedFiles);

/// <summary>The durable aggregate for one (project, task): contract, plan, knowledge, journal, checkpoints.</summary>
internal sealed class TaskMemoryState
{
    public int SchemaVersion { get; set; } = TaskMemoryStore.SchemaVersion;
    public Guid ProjectId { get; set; }
    public Guid TaskId { get; set; }
    public TaskContract? Contract { get; set; }
    public List<TaskPlanItem> Plan { get; set; } = [];
    public List<KnowledgeEntry> Knowledge { get; set; } = [];
    public List<TaskJournalEvent> Journal { get; set; } = [];
    public List<TaskCheckpoint> Checkpoints { get; set; } = [];
    public int PlanRevision { get; set; }
    public int KnowledgeRevision { get; set; }
    public int Revision { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}