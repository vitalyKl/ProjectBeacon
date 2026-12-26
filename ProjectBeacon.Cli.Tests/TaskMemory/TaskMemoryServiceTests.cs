namespace ProjectBeacon.Cli.Tests.TaskMemory;

using ProjectBeacon.Cli.Client.TaskMemory;
using ProjectBeacon.Domain.Enums;

public sealed class TaskMemoryServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-tms-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _taskId = Guid.NewGuid();
    private readonly TaskMemoryStore _store;
    private readonly TaskMemoryService _service;

    public TaskMemoryServiceTests()
    {
        _store = new TaskMemoryStore(() => _root);
        _service = new TaskMemoryService(_store);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<TaskPlanItem> AddItem(
        string title,
        Guid? parentId = null,
        IReadOnlyList<Guid>? deps = null,
        int? order = null,
        string? justification = null)
        => _service.AddPlanItemAsync(_projectId, _taskId, title, null, parentId, null, deps, null, order, justification, null, Ct);

    private Task<TaskPlanItem> UpdateItem(
        Guid itemId,
        int? expectedRev = null,
        string? title = null,
        TaskPlanItemStatus? status = null,
        string? reason = null,
        IReadOnlyList<Guid>? deps = null)
        => _service.UpdatePlanItemAsync(_projectId, _taskId, itemId, expectedRev, title, null, status, deps, null, reason, null, null, Ct);

    // ---- Contract ----

    [Fact]
    public async Task EnsureContractKeepsTheFirstOriginalRequest()
    {
        var first = await _service.EnsureContractAsync(_projectId, _taskId, "Original ask.", Ct);
        var second = await _service.EnsureContractAsync(_projectId, _taskId, "A different ask.", Ct);

        Assert.Equal("Original ask.", first.OriginalRequest);
        Assert.Equal("Original ask.", second.OriginalRequest);
    }

    [Fact]
    public async Task AddClarificationAppendsJournalEvent()
    {
        await _service.AddClarificationAsync(_projectId, _taskId, "Use .NET 11.", "msg-7", Ct);

        var journal = await _service.ReadJournalAsync(_projectId, _taskId, take: 0, Ct);
        Assert.Contains(journal, j => j.Kind == TaskMemoryJournalKind.ClarificationAdded && j.Summary == "Use .NET 11.");
    }

    [Fact]
    public async Task UpsertRequirementCreatesNewRevisionAndPreservesOld()
    {
        var initial = await _service.UpsertRequirementAsync(_projectId, _taskId, null, "Ship it.", Ct);
        var revised = await _service.UpsertRequirementAsync(_projectId, _taskId, initial.Id, "Ship it fast.", Ct);

        Assert.Equal(1, initial.Revision);
        Assert.Equal(2, revised.Revision);
        Assert.Equal(initial.Id, revised.SupersedesId);

        var state = await _store.LoadAsync(_projectId, _taskId, Ct);
        Assert.Equal(2, state.Contract!.Requirements.Count);
        Assert.Contains(state.Contract.Requirements, r => r.Id == initial.Id && r.Text == "Ship it.");
    }

    // ---- Plan: add / update ----

    [Fact]
    public async Task AddPlanItemAppendsAndJournals()
    {
        var item = await AddItem("Step one", justification: "required by the brief");

        var plan = await _service.ReadPlanAsync(_projectId, _taskId, Ct);
        Assert.Single(plan);
        Assert.Equal("Step one", plan[0].Title);
        Assert.Equal(TaskPlanItemStatus.Pending, plan[0].Status);

        var journal = await _service.ReadJournalAsync(_projectId, _taskId, take: 0, Ct);
        Assert.Contains(journal, j => j.Kind == TaskMemoryJournalKind.PlanItemAdded);
    }

    [Fact]
    public async Task AddPlanItemRejectsUnknownParentAndDependency()
    {
        await Assert.ThrowsAsync<TaskMemoryValidationException>(() => AddItem("x", parentId: Guid.NewGuid()));
        await Assert.ThrowsAsync<TaskMemoryValidationException>(() => AddItem("x", deps: [Guid.NewGuid()]));
    }

    [Fact]
    public async Task UpdatePlanItemEnforcesRevisionFreshness()
    {
        var item = await AddItem("Step");
        var originalRevision = item.Revision;
        await Assert.ThrowsAsync<TaskMemoryConflictException>(
            () => UpdateItem(item.Id, expectedRev: 99, title: "nope"));

        var updated = await UpdateItem(item.Id, expectedRev: originalRevision, title: "Renamed");
        Assert.Equal("Renamed", updated.Title);
        Assert.Equal(originalRevision + 1, updated.Revision);
    }

    [Fact]
    public async Task CancelOrDeferRequiresAReason()
    {
        var item = await AddItem("Step");
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => UpdateItem(item.Id, status: TaskPlanItemStatus.Cancelled));

        var cancelled = await UpdateItem(item.Id, status: TaskPlanItemStatus.Cancelled, reason: "out of scope");
        Assert.Equal(TaskPlanItemStatus.Cancelled, cancelled.Status);
        Assert.Equal("out of scope", cancelled.StatusReason);
    }

    [Fact]
    public async Task UpdateToCompletedIsRejectedOutsideTheCompleteOperation()
    {
        var item = await AddItem("Step");
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => UpdateItem(item.Id, status: TaskPlanItemStatus.Completed));
    }

    [Fact]
    public async Task DependencyCycleIsRejected()
    {
        var a = await AddItem("A");
        var b = await AddItem("B", deps: [a.Id]);

        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => UpdateItem(a.Id, deps: [b.Id]));
    }

    // ---- Plan: complete ----

    [Fact]
    public async Task CompleteRequiresEvidenceOrAnExplicitNote()
    {
        var item = await AddItem("Step");
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => _service.CompletePlanItemAsync(_projectId, _taskId, item.Id, null, null, null, Ct));

        var withNote = await _service.CompletePlanItemAsync(
            _projectId, _taskId, item.Id, null, null, "objective check not possible", Ct);
        Assert.Equal(TaskPlanItemStatus.Completed, withNote.Status);
        Assert.NotNull(withNote.CompletedAt);
    }

    [Fact]
    public async Task CompleteAcceptsEvidenceReferences()
    {
        var item = await AddItem("Step");
        var completed = await _service.CompletePlanItemAsync(
            _projectId, _taskId, item.Id, null, ["file:abc123", "test:passed"], null, Ct);

        Assert.Equal(TaskPlanItemStatus.Completed, completed.Status);
        Assert.Equal(2, completed.EvidenceRefs.Count);
    }

    [Fact]
    public async Task CompleteWaitsForDependencies()
    {
        var a = await AddItem("A");
        var b = await AddItem("B", deps: [a.Id]);

        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => _service.CompletePlanItemAsync(_projectId, _taskId, b.Id, null, ["e"], null, Ct));

        await _service.CompletePlanItemAsync(_projectId, _taskId, a.Id, null, ["e"], null, Ct);
        var completed = await _service.CompletePlanItemAsync(_projectId, _taskId, b.Id, null, ["e"], null, Ct);
        Assert.Equal(TaskPlanItemStatus.Completed, completed.Status);
    }

    // ---- Plan: reorder / read ----

    [Fact]
    public async Task ReorderRequiresAFullPermutation()
    {
        var a = await AddItem("A");
        var b = await AddItem("B");
        await AddItem("C");

        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => _service.ReorderPlanAsync(_projectId, _taskId, [a.Id, b.Id], Ct));
    }

    [Fact]
    public async Task ReadPlanReturnsExecutionOrder()
    {
        var a = await AddItem("A");
        var b = await AddItem("B");
        var c = await AddItem("C");

        await _service.ReorderPlanAsync(_projectId, _taskId, [c.Id, a.Id, b.Id], Ct);
        var plan = await _service.ReadPlanAsync(_projectId, _taskId, Ct);

        Assert.Equal(new[] { "C", "A", "B" }, plan.Select(p => p.Title).ToArray());
    }

    // ---- Checkpoint ----

    [Fact]
    public async Task CheckpointSnapshotsPlanState()
    {
        var a = await AddItem("A");
        var b = await AddItem("B");
        await AddItem("C");
        await UpdateItem(b.Id, status: TaskPlanItemStatus.InProgress);
        await _service.CompletePlanItemAsync(_projectId, _taskId, a.Id, null, ["e"], null, Ct);

        var checkpoint = await _service.CreateCheckpointAsync(
            _projectId, _taskId, CheckpointTrigger.PlanItemCompleted, null, null, null, null, Ct);

        Assert.Contains("A", checkpoint.CompletedItems);
        Assert.Equal("B", checkpoint.ActiveItem);
        Assert.DoesNotContain("A", checkpoint.RemainingItems);
        Assert.Contains("B", checkpoint.RemainingItems);
        Assert.Contains("C", checkpoint.RemainingItems);
        Assert.DoesNotContain("C", checkpoint.CompletedItems);
        Assert.True(checkpoint.PlanRevision > 0);
    }

    [Fact]
    public async Task ReadCheckpointReturnsTheLatestAndHistoryIsOrdered()
    {
        var first = await _service.CreateCheckpointAsync(
            _projectId, _taskId, CheckpointTrigger.Manual, null, null, null, null, Ct);
        await Task.Delay(10, Ct);
        var second = await _service.CreateCheckpointAsync(
            _projectId, _taskId, CheckpointTrigger.BeforeFinish, null, null, null, null, Ct);

        var latest = await _service.ReadCheckpointAsync(_projectId, _taskId, null, Ct);
        Assert.Equal(second.Id, latest!.Id);

        var history = await _service.CheckpointHistoryAsync(_projectId, _taskId, Ct);
        Assert.Equal(second.Id, history[0].Id);
        Assert.Equal(first.Id, history[1].Id);
    }

    // ---- Recovery ----

    [Fact]
    public async Task RecoverReconstructsFromDurableMemory()
    {
        await _service.EnsureContractAsync(_projectId, _taskId, "Original ask.", Ct);
        await AddItem("A");
        var b = await AddItem("B");
        await UpdateItem(b.Id, status: TaskPlanItemStatus.InProgress);
        await _service.CreateCheckpointAsync(
            _projectId, _taskId, CheckpointTrigger.Manual, null, null, null, null, Ct);

        var recovery = await _service.RecoverAsync(_projectId, _taskId, Ct);

        Assert.Equal("Original ask.", recovery.OriginalRequest);
        Assert.Equal("B", recovery.ActiveItem?.Title);
        Assert.Contains(recovery.RemainingItems, p => p.Title == "A");
        Assert.Contains(recovery.RemainingItems, p => p.Title == "B");
        Assert.NotNull(recovery.LastCheckpoint);
        Assert.True(recovery.Revision > 0);
    }

    [Fact]
    public async Task RecoverOnUnknownTaskIsEmptyButValid()
    {
        var recovery = await _service.RecoverAsync(_projectId, Guid.NewGuid(), Ct);

        Assert.Null(recovery.OriginalRequest);
        Assert.Null(recovery.ActiveItem);
        Assert.Empty(recovery.RemainingItems);
        Assert.Null(recovery.LastCheckpoint);
    }
}