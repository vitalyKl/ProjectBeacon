namespace ProjectBeacon.Cli.Tests.TaskMemory;

using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class TaskMemoryToolExecutorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-tmt-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _taskId = Guid.NewGuid();
    private readonly TaskMemoryStore _store;
    private readonly TaskMemoryService _plan;
    private readonly TaskMemoryKnowledgeService _knowledge;
    private readonly TaskMemoryToolExecutor _executor;

    public TaskMemoryToolExecutorTests()
    {
        _store = new TaskMemoryStore(() => _root);
        _plan = new TaskMemoryService(_store);
        _knowledge = new TaskMemoryKnowledgeService(_store);
        _executor = new TaskMemoryToolExecutor(_plan, _knowledge);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorktreeStateSnapshot? _probeSnapshot;
    private Exception? _probeFailure;
    private int _probeCalls;

    private TaskMemoryToolExecutor CreateExecutorWithProbe()
        => new(_plan, _knowledge, worktreeProbe: CaptureFakeProbeAsync);

    private async Task<WorktreeStateSnapshot?> CaptureFakeProbeAsync(string root, CancellationToken ct)
    {
        _probeCalls++;
        if (_probeFailure is { } failure)
            throw failure;
        return _probeSnapshot;
    }

    private Task<TaskMemoryToolResult> Execute(
        string toolName,
        JsonObject? args = null,
        Guid? subtaskId = null,
        string? worktreeRoot = null,
        TaskMemoryToolExecutor? executor = null)
        => (executor ?? _executor).ExecuteAsync(
            _projectId, _taskId, subtaskId, toolName, args ?? new JsonObject(), Ct, worktreeRoot);

    private static JsonObject Args(params (string Key, JsonNode? Value)[] pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs)
            obj[key] = value;
        return obj;
    }

    private static JsonNode Arr(params string[] values) => new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    [Fact]
    public async Task PlanCreatePersistsContract()
    {
        var result = await Execute(TaskMemoryToolCatalog.PlanCreate, Args(
            ("originalRequest", JsonValue.Create("Build the widget")),
            ("constraints", Arr("no external services")),
            ("acceptanceCriteria", Arr("widget works")),
            ("requirements", Arr("Req A", "Req B")),
            ("clarifications", Arr("Which color?"))));

        Assert.False(result.IsError);
        var contract = await _plan.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.NotNull(contract);
        Assert.Equal("Build the widget", contract!.OriginalRequest);
        Assert.Equal(2, contract.Requirements.Count);
        Assert.Single(contract.Clarifications);
        Assert.Contains("no external services", contract.Constraints);
        Assert.Contains("widget works", contract.AcceptanceCriteria);
    }

    [Fact]
    public async Task PlanReadReturnsItemsAndContract()
    {
        await Execute(TaskMemoryToolCatalog.PlanCreate, Args(("originalRequest", JsonValue.Create("Do it"))));
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("First"))));
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Second"))));

        var result = await Execute(TaskMemoryToolCatalog.PlanRead);

        Assert.False(result.IsError);
        Assert.Contains("First", result.Content);
        Assert.Equal(2, (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Count);
    }

    [Fact]
    public async Task PlanAddItemMissingTitleErrors()
    {
        var result = await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("description", JsonValue.Create("no title"))));

        Assert.True(result.IsError);
        Assert.Contains("validation", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlanCompleteWithoutEvidenceErrors()
    {
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Task"))));
        var item = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Single();

        var result = await Execute(TaskMemoryToolCatalog.PlanComplete, Args(
            ("itemId", JsonValue.Create(item.Id.ToString()))));

        Assert.True(result.IsError);
        Assert.Contains("evidence", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlanCompleteWithNoteSucceeds()
    {
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Task"))));
        var item = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Single();

        var result = await Execute(TaskMemoryToolCatalog.PlanComplete, Args(
            ("itemId", JsonValue.Create(item.Id.ToString())),
            ("verificationNote", JsonValue.Create("verified by test"))));

        Assert.False(result.IsError);
        var updated = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Single();
        Assert.Equal(TaskPlanItemStatus.Completed, updated.Status);
    }

    [Fact]
    public async Task PlanUpdateStaleRevisionConflicts()
    {
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Task"))));
        var item = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Single();

        var result = await Execute(TaskMemoryToolCatalog.PlanUpdate, Args(
            ("itemId", JsonValue.Create(item.Id.ToString())),
            ("expectedRevision", JsonValue.Create(99)),
            ("title", JsonValue.Create("Renamed"))));

        Assert.True(result.IsError);
        Assert.Contains("conflict", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KnowledgeSaveSearchReadRoundTrip()
    {
        var save = await Execute(TaskMemoryToolCatalog.KnowledgeSave, Args(
            ("type", JsonValue.Create("Decision")),
            ("title", JsonValue.Create("Chose X")),
            ("content", JsonValue.Create("Because Y.")),
            ("tags", Arr("arch"))));
        Assert.False(save.IsError);

        var search = await Execute(TaskMemoryToolCatalog.KnowledgeSearch, Args(("query", JsonValue.Create("Chose"))));
        Assert.False(search.IsError);
        Assert.Contains("Chose X", search.Content);

        var entry = (await _knowledge.SearchKnowledgeAsync(_projectId, _taskId, null, null, null, null, false, null, Ct)).Single();
        var read = await Execute(TaskMemoryToolCatalog.KnowledgeRead, Args(("entryId", JsonValue.Create(entry.Id.ToString()))));
        Assert.False(read.IsError);
        Assert.Contains("Because Y.", read.Content);
    }

    [Fact]
    public async Task KnowledgeSearchHonoursSubtaskScope()
    {
        var subA = Guid.NewGuid();
        await Execute(TaskMemoryToolCatalog.KnowledgeSave, Args(
            ("type", JsonValue.Create("Fact")), ("title", JsonValue.Create("shared")), ("content", JsonValue.Create("c"))));
        await Execute(TaskMemoryToolCatalog.KnowledgeSave, Args(
            ("type", JsonValue.Create("Fact")), ("title", JsonValue.Create("for-A")), ("content", JsonValue.Create("c")),
            ("scope", JsonValue.Create("Subtask")), ("subtaskId", JsonValue.Create(subA.ToString()))));
        await Execute(TaskMemoryToolCatalog.KnowledgeSave, Args(
            ("type", JsonValue.Create("Fact")), ("title", JsonValue.Create("for-B")), ("content", JsonValue.Create("c")),
            ("scope", JsonValue.Create("Subtask")), ("subtaskId", JsonValue.Create(Guid.NewGuid().ToString()))));

        var result = await Execute(TaskMemoryToolCatalog.KnowledgeSearch, Args(
            ("subtaskId", JsonValue.Create(subA.ToString()))));

        Assert.False(result.IsError);
        Assert.Contains("shared", result.Content);
        Assert.Contains("for-A", result.Content);
        Assert.DoesNotContain("for-B", result.Content);
    }

    [Fact]
    public async Task KnowledgeArchiveExcludedFromDefaultSearch()
    {
        await Execute(TaskMemoryToolCatalog.KnowledgeSave, Args(
            ("type", JsonValue.Create("Fact")), ("title", JsonValue.Create("Temp")), ("content", JsonValue.Create("c"))));
        var entry = (await _knowledge.SearchKnowledgeAsync(_projectId, _taskId, null, null, null, null, false, null, Ct)).Single();

        var archive = await Execute(TaskMemoryToolCatalog.KnowledgeArchive, Args(
            ("entryId", JsonValue.Create(entry.Id.ToString())),
            ("target", JsonValue.Create("Archived"))));
        Assert.False(archive.IsError);

        var defaultSearch = await Execute(TaskMemoryToolCatalog.KnowledgeSearch);
        Assert.DoesNotContain("Temp", defaultSearch.Content);

        var allSearch = await Execute(TaskMemoryToolCatalog.KnowledgeSearch, Args(("includeArchived", JsonValue.Create(true))));
        Assert.Contains("Temp", allSearch.Content);
    }

    [Fact]
    public async Task CheckpointDerivesStateFromPlan()
    {
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Done"))));
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Active"))));
        var items = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).ToList();
        var done = items.First(i => i.Title == "Done");
        var active = items.First(i => i.Title == "Active");

        await Execute(TaskMemoryToolCatalog.PlanComplete, Args(
            ("itemId", JsonValue.Create(done.Id.ToString())),
            ("verificationNote", JsonValue.Create("ok"))));
        await Execute(TaskMemoryToolCatalog.PlanUpdate, Args(
            ("itemId", JsonValue.Create(active.Id.ToString())),
            ("status", JsonValue.Create("InProgress"))));

        var checkpoint = await Execute(TaskMemoryToolCatalog.Checkpoint, Args(
            ("trigger", JsonValue.Create("Manual")),
            ("changedFiles", Arr("a.cs"))));
        Assert.False(checkpoint.IsError);

        var history = await _plan.CheckpointHistoryAsync(_projectId, _taskId, Ct);
        Assert.Contains(history, c => c.Trigger == CheckpointTrigger.PlanItemCompleted);
        var saved = history.Single(c => c.Trigger == CheckpointTrigger.Manual);
        Assert.Contains("Done", saved.CompletedItems);
        Assert.Equal("Active", saved.ActiveItem);
        Assert.Contains("a.cs", saved.ChangedFiles);
    }

    [Fact]
    public async Task CheckpointReadAndHistory()
    {
        await Execute(TaskMemoryToolCatalog.Checkpoint, Args(("trigger", JsonValue.Create("Manual"))));

        var read = await Execute(TaskMemoryToolCatalog.CheckpointRead);
        var history = await Execute(TaskMemoryToolCatalog.CheckpointHistory);

        Assert.False(read.IsError);
        Assert.False(history.IsError);
        Assert.NotEqual("No checkpoint has been saved for this task yet.", read.Content);
    }

    [Fact]
    public async Task RecoverReturnsContractState()
    {
        await Execute(TaskMemoryToolCatalog.PlanCreate, Args(
            ("originalRequest", JsonValue.Create("Original ask")),
            ("acceptanceCriteria", Arr("criterion"))));

        var result = await Execute(TaskMemoryToolCatalog.Recover);

        Assert.False(result.IsError);
        Assert.Contains("Original ask", result.Content);
    }

    [Fact]
    public async Task PlanCompleteCheckpointCapturesObservedWorktreeState()
    {
        _probeSnapshot = new WorktreeStateSnapshot("abc1234", ["src/a.cs", "src/b.cs"]);
        var executor = CreateExecutorWithProbe();
        await Execute(TaskMemoryToolCatalog.PlanAddItem, Args(("title", JsonValue.Create("Task"))), executor: executor);
        var item = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Single();

        var result = await Execute(
            TaskMemoryToolCatalog.PlanComplete,
            Args(("itemId", JsonValue.Create(item.Id.ToString())), ("verificationNote", JsonValue.Create("ok"))),
            worktreeRoot: "/task/worktree",
            executor: executor);

        Assert.False(result.IsError);
        var checkpoint = await _plan.ReadCheckpointAsync(_projectId, _taskId, null, Ct);
        Assert.NotNull(checkpoint);
        Assert.Equal("head=abc1234", checkpoint!.WorktreeState);
        Assert.Equal(new[] { "src/a.cs", "src/b.cs" }, checkpoint.ChangedFiles);
    }

    [Fact]
    public async Task CheckpointToolPrefersModelValuesAndCompletesTheBaselineFromTheProbe()
    {
        _probeSnapshot = new WorktreeStateSnapshot("def5678", ["probe.cs"]);
        var executor = CreateExecutorWithProbe();

        var result = await Execute(
            TaskMemoryToolCatalog.Checkpoint,
            Args(("trigger", JsonValue.Create("Manual")), ("changedFiles", Arr("model.cs"))),
            worktreeRoot: "/task/worktree",
            executor: executor);

        Assert.False(result.IsError);
        var saved = (await _plan.CheckpointHistoryAsync(_projectId, _taskId, Ct)).Single();
        Assert.Equal(new[] { "model.cs" }, saved.ChangedFiles);
        Assert.Equal("head=def5678", saved.WorktreeState);
    }

    [Fact]
    public async Task RecoverReportsWorktreeDriftAgainstTheCheckpointBaseline()
    {
        _probeSnapshot = new WorktreeStateSnapshot("head1", ["a.cs"]);
        var executor = CreateExecutorWithProbe();
        await Execute(
            TaskMemoryToolCatalog.Checkpoint,
            Args(("trigger", JsonValue.Create("Manual"))),
            worktreeRoot: "/task/worktree",
            executor: executor);

        // The worktree moved on after the checkpoint: a new commit and two new files.
        _probeSnapshot = new WorktreeStateSnapshot("head2", ["a.cs", "b.cs", "c.cs"]);
        var result = await Execute(
            TaskMemoryToolCatalog.Recover,
            worktreeRoot: "/task/worktree",
            executor: executor);

        Assert.False(result.IsError);
        Assert.Contains("worktree drift detected", result.Content, StringComparison.Ordinal);
        Assert.Contains("head moved", result.Content, StringComparison.Ordinal);
        Assert.Contains("head1", result.Content, StringComparison.Ordinal);
        Assert.Contains("head2", result.Content, StringComparison.Ordinal);
        Assert.Contains("b.cs", result.Content, StringComparison.Ordinal);
        Assert.Contains("c.cs", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecoverOmitsDriftWhenTheWorktreeMatchesTheCheckpointBaseline()
    {
        _probeSnapshot = new WorktreeStateSnapshot("head1", ["a.cs"]);
        var executor = CreateExecutorWithProbe();
        await Execute(
            TaskMemoryToolCatalog.Checkpoint,
            Args(("trigger", JsonValue.Create("Manual"))),
            worktreeRoot: "/task/worktree",
            executor: executor);

        var result = await Execute(
            TaskMemoryToolCatalog.Recover,
            worktreeRoot: "/task/worktree",
            executor: executor);

        Assert.False(result.IsError);
        Assert.DoesNotContain("drift detected", result.Content, StringComparison.OrdinalIgnoreCase);
        var payload = JsonNode.Parse(result.Content);
        Assert.True(payload!["worktreeDrift"] is null);
    }

    [Fact]
    public async Task RecoverSkipsDriftWhenTheCheckpointHasNoWorktreeBaseline()
    {
        _probeSnapshot = new WorktreeStateSnapshot("head9", ["z.cs"]);
        var executor = CreateExecutorWithProbe();

        // A checkpoint saved without a worktree root carries no baseline at all.
        await Execute(
            TaskMemoryToolCatalog.Checkpoint,
            Args(("trigger", JsonValue.Create("Manual"))),
            executor: executor);
        _probeCalls = 0;

        var result = await Execute(
            TaskMemoryToolCatalog.Recover,
            worktreeRoot: "/task/worktree",
            executor: executor);

        Assert.False(result.IsError);
        var payload = JsonNode.Parse(result.Content);
        Assert.True(payload!["worktreeDrift"] is null);
        Assert.Equal(0, _probeCalls);
    }

    [Fact]
    public async Task CheckpointAndRecoverSurviveAProbeFailure()
    {
        _probeSnapshot = new WorktreeStateSnapshot("head1", ["a.cs"]);
        var executor = CreateExecutorWithProbe();
        await Execute(
            TaskMemoryToolCatalog.PlanAddItem,
            Args(("title", JsonValue.Create("Task"))),
            executor: executor);
        var item = (await _plan.ReadPlanAsync(_projectId, _taskId, Ct)).Single();

        // Checkpoint capture with a failing probe: the checkpoint is still saved, without a baseline.
        _probeFailure = new InvalidOperationException("git exploded");
        var complete = await Execute(
            TaskMemoryToolCatalog.PlanComplete,
            Args(("itemId", JsonValue.Create(item.Id.ToString())), ("verificationNote", JsonValue.Create("ok"))),
            worktreeRoot: "/task/worktree",
            executor: executor);
        Assert.False(complete.IsError);
        var checkpoint = await _plan.ReadCheckpointAsync(_projectId, _taskId, null, Ct);
        Assert.Null(checkpoint!.WorktreeState);

        // Recovery drift check with a failing probe: a baseline exists, but the observation
        // fails, so the recovery payload stays valid and simply reports no drift.
        _probeFailure = null;
        await Execute(
            TaskMemoryToolCatalog.Checkpoint,
            Args(("trigger", JsonValue.Create("Manual"))),
            worktreeRoot: "/task/worktree",
            executor: executor);
        _probeFailure = new InvalidOperationException("git exploded");
        var recover = await Execute(
            TaskMemoryToolCatalog.Recover,
            worktreeRoot: "/task/worktree",
            executor: executor);
        Assert.False(recover.IsError);
        var payload = JsonNode.Parse(recover.Content);
        Assert.True(payload!["worktreeDrift"] is null);
    }

    [Fact]
    public async Task UnknownToolErrors()
    {
        var result = await Execute("not_a_real_tool");

        Assert.True(result.IsError);
        Assert.Contains("Unknown Task Memory tool", result.Content);
    }

    [Fact]
    public async Task MissingRequiredArgumentErrors()
    {
        var result = await Execute(TaskMemoryToolCatalog.PlanUpdate, Args(("title", JsonValue.Create("x"))));

        Assert.True(result.IsError);
        Assert.Contains("validation", result.Content, StringComparison.OrdinalIgnoreCase);
    }
}