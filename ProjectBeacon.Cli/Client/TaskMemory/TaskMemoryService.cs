namespace ProjectBeacon.Cli.Client.TaskMemory;

using System.Text.Json.Nodes;
using ProjectBeacon.Domain.Enums;

/// <summary>What recovery reconstructed from durable task memory, independent of any model transcript.</summary>
internal sealed record TaskMemoryRecovery(
    string? OriginalRequest,
    IReadOnlyList<string> AcceptanceCriteria,
    IReadOnlyList<string> Constraints,
    TaskPlanItem? ActiveItem,
    IReadOnlyList<TaskPlanItem> RemainingItems,
    TaskPlanItem? BlockedItem,
    TaskCheckpoint? LastCheckpoint,
    IReadOnlyList<TaskJournalEvent> RecentJournal,
    int PlanRevision,
    int KnowledgeRevision,
    int Revision);

/// <summary>
/// Behavioral layer over <see cref="TaskMemoryStore"/>: contract, plan, journal, checkpoint, and
/// recovery operations. Every mutation runs as one serialized read-modify-write, bumps the
/// aggregate revision, and appends a journal event. Structural rules (dependency cycles, evidence
/// on completion, revision freshness) are enforced here so both Native and MAF share one contract.
/// The caller (tool layer) supplies the authorized project/task keys; this service never invents them.
/// </summary>
internal sealed class TaskMemoryService(TaskMemoryStore store)
{
    private readonly TaskMemoryStore _store = store;

    // ---- Contract ----

    public async Task<TaskContract> EnsureContractAsync(
        Guid projectId, Guid taskId, string? originalRequest, CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var now = DateTime.UtcNow;
            state.Contract ??= new TaskContract { CreatedAt = now, UpdatedAt = now };
            if (string.IsNullOrWhiteSpace(originalRequest) || !string.IsNullOrEmpty(state.Contract.OriginalRequest))
                return Task.FromResult(state.Contract);

            state.Contract.OriginalRequest = originalRequest.Trim();
            state.Contract.Revision++;
            state.Contract.UpdatedAt = now;
            AppendJournal(state, TaskMemoryJournalKind.ContractUpdated, "original request recorded");
            return Task.FromResult(state.Contract);
        }, ct);
        return result.Value;
    }

    /// <summary>Sets the contract's constraint and acceptance-criteria lists; the original request is immutable.</summary>
    public async Task<TaskContract> UpdateContractAsync(
        Guid projectId,
        Guid taskId,
        IReadOnlyList<string>? acceptanceCriteria,
        IReadOnlyList<string>? constraints,
        CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var now = DateTime.UtcNow;
            state.Contract ??= new TaskContract { CreatedAt = now, UpdatedAt = now };
            if (acceptanceCriteria is not null)
                state.Contract.AcceptanceCriteria =
                    acceptanceCriteria.Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
            if (constraints is not null)
                state.Contract.Constraints = constraints.Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
            state.Contract.Revision++;
            state.Contract.UpdatedAt = now;
            AppendJournal(state, TaskMemoryJournalKind.ContractUpdated, "contract details updated");
            return Task.FromResult(state.Contract);
        }, ct);
        return result.Value;
    }

    public async Task<TaskContract?> ReadContractAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        return state.Contract;
    }

    public async Task<ContractClarification> AddClarificationAsync(
        Guid projectId, Guid taskId, string text, string? sourceMessageRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new TaskMemoryValidationException("A clarification requires text.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var now = DateTime.UtcNow;
            state.Contract ??= new TaskContract { CreatedAt = now, UpdatedAt = now };
            var clarification = new ContractClarification
            {
                Text = text.Trim(),
                SourceMessageRef = sourceMessageRef,
                CreatedAt = now
            };
            state.Contract.Clarifications.Add(clarification);
            state.Contract.Revision++;
            state.Contract.UpdatedAt = now;
            AppendJournal(state, TaskMemoryJournalKind.ClarificationAdded, clarification.Text);
            return Task.FromResult(clarification);
        }, ct);
        return result.Value;
    }

    public async Task<ContractRequirement> UpsertRequirementAsync(
        Guid projectId, Guid taskId, Guid? requirementId, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new TaskMemoryValidationException("A requirement requires text.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var now = DateTime.UtcNow;
            state.Contract ??= new TaskContract { CreatedAt = now, UpdatedAt = now };
            ContractRequirement requirement;
            if (requirementId is { } rid)
            {
                var existing = state.Contract.Requirements.FirstOrDefault(r => r.Id == rid)
                    ?? throw new TaskMemoryValidationException($"Requirement {rid} does not exist.");
                requirement = new ContractRequirement
                {
                    Id = Guid.NewGuid(),
                    Text = text.Trim(),
                    Revision = existing.Revision + 1,
                    SupersedesId = existing.Id,
                    CreatedAt = now,
                    UpdatedAt = now
                };
            }
            else
            {
                requirement = new ContractRequirement { Text = text.Trim(), Revision = 1, CreatedAt = now, UpdatedAt = now };
            }

            state.Contract.Requirements.Add(requirement);
            state.Contract.Revision++;
            state.Contract.UpdatedAt = now;
            AppendJournal(state, TaskMemoryJournalKind.RequirementUpdated, requirement.Text);
            return Task.FromResult(requirement);
        }, ct);
        return result.Value;
    }

    // ---- Plan ----

    public async Task<TaskPlanItem> AddPlanItemAsync(
        Guid projectId,
        Guid taskId,
        string title,
        string? description,
        Guid? parentId,
        TaskPriority? priority,
        IReadOnlyList<Guid>? dependencies,
        IReadOnlyList<string>? acceptanceCriteria,
        int? order,
        string? justification,
        Guid? discoveredBySubtaskId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new TaskMemoryValidationException("A plan item requires a title.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var now = DateTime.UtcNow;
            if (parentId is { } pid && state.Plan.All(p => p.Id != pid))
                throw new TaskMemoryValidationException("Parent plan item does not exist.");
            ValidateDependenciesExist(state, dependencies);

            var item = new TaskPlanItem
            {
                ParentId = parentId,
                Title = title.Trim(),
                Description = description?.Trim() ?? string.Empty,
                Status = TaskPlanItemStatus.Pending,
                Priority = priority ?? TaskPriority.Medium,
                Dependencies = dependencies?.ToList() ?? [],
                AcceptanceCriteria = acceptanceCriteria?.ToList() ?? [],
                Order = order ?? state.Plan.Count,
                CreatedAt = now,
                UpdatedAt = now
            };
            state.Plan.Add(item);
            state.PlanRevision++;
            AppendJournal(
                state,
                TaskMemoryJournalKind.PlanItemAdded,
                item.Title,
                discoveredBySubtaskId,
                refs: [item.Id.ToString()],
                data: string.IsNullOrWhiteSpace(justification)
                    ? null
                    : new JsonObject { ["justification"] = justification.Trim() });
            return Task.FromResult(item);
        }, ct);
        return result.Value;
    }

    public async Task<TaskPlanItem> UpdatePlanItemAsync(
        Guid projectId,
        Guid taskId,
        Guid itemId,
        int? expectedItemRevision,
        string? title,
        string? description,
        TaskPlanItemStatus? status,
        IReadOnlyList<Guid>? dependencies,
        IReadOnlyList<string>? acceptanceCriteria,
        string? statusReason,
        string? statusAuthor,
        TaskPriority? priority,
        CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var item = FindItem(state, itemId);
            if (expectedItemRevision is { } rev && rev != item.Revision)
                throw new TaskMemoryConflictException(item.Revision, $"plan item '{item.Title}'");

            if (title is not null)
            {
                if (string.IsNullOrWhiteSpace(title))
                    throw new TaskMemoryValidationException("A plan item title cannot be empty.");
                item.Title = title.Trim();
            }
            if (description is not null)
                item.Description = description.Trim();
            if (priority is { } pr)
                item.Priority = pr;
            if (acceptanceCriteria is not null)
                item.AcceptanceCriteria = acceptanceCriteria.ToList();

            if (dependencies is not null)
            {
                ValidateDependenciesExist(state, dependencies);
                EnsureNoCycle(state, itemId, dependencies);
                item.Dependencies = dependencies.ToList();
            }

            if (status is { } newStatus)
            {
                if (newStatus == TaskPlanItemStatus.Completed)
                    throw new TaskMemoryValidationException("Mark completion with the complete operation; it requires evidence.");
                if (newStatus is TaskPlanItemStatus.Cancelled or TaskPlanItemStatus.Deferred
                    && string.IsNullOrWhiteSpace(statusReason))
                    throw new TaskMemoryValidationException("Cancelling or deferring an item requires a reason.");
                item.Status = newStatus;
                item.StatusReason = statusReason;
                item.StatusAuthor = statusAuthor;
                if (newStatus != TaskPlanItemStatus.InProgress)
                    item.CompletedAt = null;
            }
            else if (statusReason is not null || statusAuthor is not null)
            {
                item.StatusReason = statusReason;
                item.StatusAuthor = statusAuthor;
            }

            item.Revision++;
            item.UpdatedAt = DateTime.UtcNow;
            state.PlanRevision++;
            AppendJournal(state, TaskMemoryJournalKind.PlanItemUpdated, item.Title, refs: [item.Id.ToString()]);
            return Task.FromResult(item);
        }, ct);
        return result.Value;
    }

    public async Task<TaskPlanItem> CompletePlanItemAsync(
        Guid projectId,
        Guid taskId,
        Guid itemId,
        int? expectedItemRevision,
        IReadOnlyList<string>? evidenceRefs,
        string? verificationNote,
        CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var item = FindItem(state, itemId);
            if (expectedItemRevision is { } rev && rev != item.Revision)
                throw new TaskMemoryConflictException(item.Revision, $"plan item '{item.Title}'");

            foreach (var depId in item.Dependencies)
            {
                var dep = state.Plan.FirstOrDefault(p => p.Id == depId)
                    ?? throw new TaskMemoryValidationException($"Dependency {depId} does not exist.");
                if (dep.Status != TaskPlanItemStatus.Completed)
                    throw new TaskMemoryValidationException(
                        $"Cannot complete '{item.Title}': dependency '{dep.Title}' is not completed.");
            }

            if (evidenceRefs is not { Count: > 0 } && string.IsNullOrWhiteSpace(verificationNote))
                throw new TaskMemoryValidationException(
                    $"Completing '{item.Title}' requires evidence references or an explicit verification note.");

            if (evidenceRefs is not null)
                item.EvidenceRefs = evidenceRefs.ToList();
            item.EvidenceVerificationNote = verificationNote?.Trim();
            item.Status = TaskPlanItemStatus.Completed;
            item.CompletedAt = DateTime.UtcNow;
            item.Revision++;
            item.UpdatedAt = DateTime.UtcNow;
            state.PlanRevision++;
            AppendJournal(state, TaskMemoryJournalKind.PlanItemCompleted, item.Title, refs: item.EvidenceRefs);
            return Task.FromResult(item);
        }, ct);
        return result.Value;
    }

    public async Task<IReadOnlyList<TaskPlanItem>> ReorderPlanAsync(
        Guid projectId, Guid taskId, IReadOnlyList<Guid> orderedIds, CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            if (orderedIds.Count != state.Plan.Count
                || orderedIds.Distinct().Count() != orderedIds.Count
                || orderedIds.Any(id => state.Plan.All(p => p.Id != id)))
                throw new TaskMemoryValidationException("Reorder must list every plan item exactly once.");

            for (var index = 0; index < orderedIds.Count; index++)
                state.Plan.First(p => p.Id == orderedIds[index]).Order = index;

            state.PlanRevision++;
            AppendJournal(state, TaskMemoryJournalKind.PlanReordered, "execution order changed");
            return Task.FromResult(ExecutionOrder(state));
        }, ct);
        return result.Value;
    }

    public async Task<IReadOnlyList<TaskPlanItem>> ReadPlanAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        return ExecutionOrder(state);
    }

    // ---- Journal ----

    public async Task<TaskJournalEvent> AppendJournalAsync(
        Guid projectId,
        Guid taskId,
        string kind,
        string summary,
        Guid? subtaskId,
        string? author,
        IReadOnlyList<string>? refs,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new TaskMemoryValidationException("A journal event requires a kind.");

        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var evt = new TaskJournalEvent
            {
                TaskId = taskId,
                SubtaskId = subtaskId,
                Kind = kind,
                Summary = summary?.Trim() ?? string.Empty,
                Refs = refs?.ToList() ?? [],
                Author = author,
                Timestamp = DateTime.UtcNow
            };
            state.Journal.Add(evt);
            return Task.FromResult(evt);
        }, ct);
        return result.Value;
    }

    public async Task<IReadOnlyList<TaskJournalEvent>> ReadJournalAsync(
        Guid projectId, Guid taskId, int take, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        return take <= 0 ? state.Journal.ToList() : state.Journal.TakeLast(take).ToList();
    }

    // ---- Checkpoint ----

    public async Task<TaskCheckpoint> CreateCheckpointAsync(
        Guid projectId,
        Guid taskId,
        CheckpointTrigger trigger,
        Guid? subtaskId,
        IReadOnlyList<string>? changedFiles,
        string? worktreeState,
        IReadOnlyList<string>? testResults,
        CancellationToken ct)
    {
        var result = await _store.MutateAsync(projectId, taskId, state =>
        {
            var ordered = ExecutionOrder(state);
            var checkpoint = new TaskCheckpoint
            {
                TaskId = taskId,
                SubtaskId = subtaskId,
                PlanRevision = state.PlanRevision,
                KnowledgeRevision = state.KnowledgeRevision,
                CompletedItems = ordered.Where(p => p.Status == TaskPlanItemStatus.Completed).Select(p => p.Title).ToList(),
                ActiveItem = ordered.FirstOrDefault(p => p.Status == TaskPlanItemStatus.InProgress)?.Title,
                RemainingItems = ordered
                    .Where(p => p.Status is TaskPlanItemStatus.Pending or TaskPlanItemStatus.InProgress or TaskPlanItemStatus.Blocked)
                    .Select(p => p.Title)
                    .ToList(),
                Blockers = ordered
                    .Where(p => p.Status == TaskPlanItemStatus.Blocked)
                    .Select(p => string.IsNullOrWhiteSpace(p.StatusReason) ? p.Title : $"{p.Title}: {p.StatusReason}")
                    .ToList(),
                RecentResults = state.Journal.TakeLast(10).Select(j => j.Summary).ToList(),
                ChangedFiles = changedFiles?.ToList() ?? [],
                WorktreeState = worktreeState,
                TestResults = testResults?.ToList() ?? [],
                KnowledgeRefs = state.Knowledge
                    .Where(k => k.Freshness == KnowledgeFreshness.Current)
                    .Select(k => k.Id.ToString())
                    .ToList(),
                JournalRefs = state.Journal.TakeLast(20).Select(j => j.Id.ToString()).ToList(),
                Trigger = trigger,
                CreatedAt = DateTime.UtcNow
            };
            state.Checkpoints.Add(checkpoint);
            AppendJournal(
                state,
                TaskMemoryJournalKind.CheckpointSaved,
                $"checkpoint {checkpoint.Id} ({trigger})",
                subtaskId,
                refs: [checkpoint.Id.ToString()]);
            return Task.FromResult(checkpoint);
        }, ct);
        return result.Value;
    }

    public async Task<TaskCheckpoint?> ReadCheckpointAsync(
        Guid projectId, Guid taskId, Guid? checkpointId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        return checkpointId is { } cid
            ? state.Checkpoints.FirstOrDefault(c => c.Id == cid)
            : LatestCheckpoint(state);
    }

    public async Task<IReadOnlyList<TaskCheckpoint>> CheckpointHistoryAsync(
        Guid projectId, Guid taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        return state.Checkpoints.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).ToList();
    }

    // ---- Recovery ----

    /// <summary>
    /// Reconstructs the working state from durable memory (contract, plan, last checkpoint, journal)
    /// without touching any model transcript. Pure read; the caller decides whether to persist an
    /// AfterRecovery checkpoint.
    /// </summary>
    public async Task<TaskMemoryRecovery> RecoverAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(projectId, taskId, ct);
        var ordered = ExecutionOrder(state);
        var acceptance = state.Contract?.AcceptanceCriteria ?? new List<string>();
        var constraints = state.Contract?.Constraints ?? new List<string>();
        return new TaskMemoryRecovery(
            OriginalRequest: state.Contract?.OriginalRequest,
            AcceptanceCriteria: acceptance,
            Constraints: constraints,
            ActiveItem: ordered.FirstOrDefault(p => p.Status == TaskPlanItemStatus.InProgress),
            RemainingItems: ordered
                .Where(p => p.Status is TaskPlanItemStatus.Pending or TaskPlanItemStatus.InProgress)
                .ToList(),
            BlockedItem: ordered.FirstOrDefault(p => p.Status == TaskPlanItemStatus.Blocked),
            LastCheckpoint: LatestCheckpoint(state),
            RecentJournal: state.Journal.TakeLast(20).ToList(),
            PlanRevision: state.PlanRevision,
            KnowledgeRevision: state.KnowledgeRevision,
            Revision: state.Revision);
    }

    // ---- Helpers ----

    private static TaskPlanItem FindItem(TaskMemoryState state, Guid itemId)
        => state.Plan.FirstOrDefault(p => p.Id == itemId)
            ?? throw new TaskMemoryValidationException($"Plan item {itemId} does not exist.");

    private static IReadOnlyList<TaskPlanItem> ExecutionOrder(TaskMemoryState state)
        => state.Plan.OrderBy(p => p.Order).ThenBy(p => p.CreatedAt).ToList();

    private static TaskCheckpoint? LatestCheckpoint(TaskMemoryState state)
        => state.Checkpoints.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).FirstOrDefault();

    private static void ValidateDependenciesExist(TaskMemoryState state, IEnumerable<Guid>? dependencies)
    {
        if (dependencies is null)
            return;
        foreach (var dep in dependencies)
        {
            if (state.Plan.All(p => p.Id != dep))
                throw new TaskMemoryValidationException($"Dependency plan item {dep} does not exist.");
        }
    }

    private static void EnsureNoCycle(TaskMemoryState state, Guid itemId, IReadOnlyList<Guid> newDependencies)
    {
        var byId = state.Plan.ToDictionary(p => p.Id, p => p.Dependencies);
        var stack = new Stack<Guid>(newDependencies);
        var visited = new HashSet<Guid>();
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == itemId)
                throw new TaskMemoryValidationException("Dependencies would create a cycle.");
            if (!visited.Add(current))
                continue;
            if (byId.TryGetValue(current, out var deps))
                foreach (var dep in deps)
                    stack.Push(dep);
        }
    }

    internal static void AppendJournal(
        TaskMemoryState state,
        string kind,
        string summary,
        Guid? subtaskId = null,
        string? author = null,
        IReadOnlyList<string>? refs = null,
        JsonObject? data = null)
    {
        state.Journal.Add(new TaskJournalEvent
        {
            TaskId = state.TaskId,
            SubtaskId = subtaskId,
            Kind = kind,
            Summary = summary,
            Refs = refs?.ToList() ?? [],
            Author = author,
            Data = data,
            Timestamp = DateTime.UtcNow
        });
    }
}