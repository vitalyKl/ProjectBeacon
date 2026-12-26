namespace ProjectBeacon.Cli.Tests.TaskMemory;

using System.Text.Json;
using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class TaskMemoryStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-tm-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private TaskMemoryStore CreateStore() => new(() => _root);

    [Fact]
    public async Task LoadCreatesEmptyStateForUnknownTask()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        var state = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);

        Assert.Equal(projectId, state.ProjectId);
        Assert.Equal(taskId, state.TaskId);
        Assert.Equal(0, state.Revision);
        Assert.Equal(TaskMemoryStore.SchemaVersion, state.SchemaVersion);
        Assert.Null(state.Contract);
        Assert.Empty(state.Plan);
        Assert.Empty(state.Knowledge);
    }

    [Fact]
    public async Task MutateBumpsRevisionAndPersistsAcrossReload()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        var result = await store.MutateAsync(projectId, taskId, state =>
        {
            state.Contract = new TaskContract { OriginalRequest = "Build it." };
            state.Plan.Add(new TaskPlanItem { Title = "Step 1", Status = TaskPlanItemStatus.Pending });
            return Task.FromResult(0);
        }, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Revision);

        store.Invalidate(projectId, taskId);
        var reloaded = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);
        Assert.Equal(1, reloaded.Revision);
        Assert.Equal("Build it.", reloaded.Contract!.OriginalRequest);
        Assert.Single(reloaded.Plan);
        Assert.Equal("Step 1", reloaded.Plan[0].Title);
    }

    [Fact]
    public async Task SaveWithCurrentRevisionSucceedsAndPersists()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var state = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);

        state.Contract = new TaskContract { OriginalRequest = "X" };
        var result = await store.SaveAsync(state, expectedRevision: 0, TestContext.Current.CancellationToken);

        Assert.False(result.IsConflict);
        Assert.Equal(1, result.Revision);

        store.Invalidate(projectId, taskId);
        var reloaded = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);
        Assert.Equal("X", reloaded.Contract!.OriginalRequest);
    }

    [Fact]
    public async Task SaveWithStaleRevisionConflicts()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var state = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);

        await store.MutateAsync(projectId, taskId, s =>
        {
            s.Journal.Add(new TaskJournalEvent { Kind = "rival" });
            return Task.FromResult(0);
        }, TestContext.Current.CancellationToken);

        var result = await store.SaveAsync(state, expectedRevision: 0, TestContext.Current.CancellationToken);

        Assert.True(result.IsConflict);
        Assert.Equal(1, result.Revision);
    }

    [Fact]
    public async Task SaveAgainstNonCachedInstanceConflicts()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);

        var detached = TaskMemoryStore.CreateEmpty(projectId, taskId);
        var result = await store.SaveAsync(detached, expectedRevision: 0, TestContext.Current.CancellationToken);

        Assert.True(result.IsConflict);
    }

    [Fact]
    public async Task EnumsSerializeAsStringsAndRoundTrip()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        await store.MutateAsync(projectId, taskId, state =>
        {
            state.Knowledge.Add(new KnowledgeEntry
            {
                TaskId = taskId,
                Type = KnowledgeEntryType.Decision,
                Confidence = KnowledgeConfidence.Verified,
                Freshness = KnowledgeFreshness.Current,
                Title = "Chosen approach"
            });
            return Task.FromResult(0);
        }, TestContext.Current.CancellationToken);

        var raw = await File.ReadAllTextAsync(
            TaskMemoryStore.ResolvePath(_root, projectId, taskId),
            TestContext.Current.CancellationToken);
        Assert.Contains("\"Decision\"", raw);
        Assert.Contains("\"Verified\"", raw);

        store.Invalidate(projectId, taskId);
        var reloaded = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);
        Assert.Equal(KnowledgeEntryType.Decision, reloaded.Knowledge[0].Type);
        Assert.Equal(KnowledgeConfidence.Verified, reloaded.Knowledge[0].Confidence);
    }

    [Fact]
    public async Task FullAggregateRoundTrips()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();

        await store.MutateAsync(projectId, taskId, state =>
        {
            state.Contract = new TaskContract
            {
                OriginalRequest = "Original ask.",
                AcceptanceCriteria = ["builds", "tested"],
                Constraints = ["no new deps"],
                Requirements = { new ContractRequirement { Text = "normalized req", SourceClarificationId = null } },
                Clarifications = { new ContractClarification { Text = "clarify X", SourceMessageRef = "msg-1" } }
            };
            state.Plan.Add(new TaskPlanItem { Title = "Plan A", Status = TaskPlanItemStatus.InProgress, Dependencies = [Guid.NewGuid()] });
            state.Knowledge.Add(new KnowledgeEntry { TaskId = taskId, Scope = TaskMemoryScope.Subtask, SubtaskId = subtaskId, Type = KnowledgeEntryType.Finding, Title = "K", History = { new KnowledgeRevision { Version = 1, Content = "old" } } });
            state.Journal.Add(new TaskJournalEvent { TaskId = taskId, Kind = "plan_updated", Summary = "s" });
            state.Checkpoints.Add(new TaskCheckpoint { TaskId = taskId, Trigger = CheckpointTrigger.PlanItemCompleted, CompletedItems = ["Plan A"] });
            state.PlanRevision = 3;
            state.KnowledgeRevision = 2;
            return Task.FromResult(0);
        }, TestContext.Current.CancellationToken);

        store.Invalidate(projectId, taskId);
        var reloaded = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);

        Assert.Equal("Original ask.", reloaded.Contract!.OriginalRequest);
        Assert.Equal(2, reloaded.Contract.AcceptanceCriteria.Count);
        Assert.Single(reloaded.Contract.Clarifications);
        Assert.Equal("msg-1", reloaded.Contract.Clarifications[0].SourceMessageRef);
        Assert.Single(reloaded.Plan);
        Assert.Equal(TaskPlanItemStatus.InProgress, reloaded.Plan[0].Status);
        Assert.Single(reloaded.Plan[0].Dependencies);
        Assert.Equal(TaskMemoryScope.Subtask, reloaded.Knowledge[0].Scope);
        Assert.Equal(subtaskId, reloaded.Knowledge[0].SubtaskId);
        Assert.Single(reloaded.Knowledge[0].History);
        Assert.Single(reloaded.Journal);
        Assert.Equal(CheckpointTrigger.PlanItemCompleted, reloaded.Checkpoints[0].Trigger);
        Assert.Equal(3, reloaded.PlanRevision);
        Assert.Equal(2, reloaded.KnowledgeRevision);
    }

    [Fact]
    public void ResolvePathDerivesTheTaskMemoryLayout()
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        var path = TaskMemoryStore.ResolvePath(_root, projectId, taskId);

        Assert.Equal(
            Path.Combine(_root, "task-memory", projectId.ToString("N"), taskId.ToString("N") + ".json"),
            path);
    }

    [Fact]
    public void EmptyIdsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => TaskMemoryStore.ResolvePath(_root, Guid.Empty, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => TaskMemoryStore.ResolvePath(_root, Guid.NewGuid(), Guid.Empty));
        Assert.Throws<ArgumentException>(() => TaskMemoryStore.CreateEmpty(Guid.Empty, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => TaskMemoryStore.CreateEmpty(Guid.NewGuid(), Guid.Empty));
    }

    [Fact]
    public async Task SaveWritesASingleJsonAndNoTempFiles()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        await store.MutateAsync(projectId, taskId, s =>
        {
            s.Journal.Add(new TaskJournalEvent { Kind = "k" });
            return Task.FromResult(0);
        }, TestContext.Current.CancellationToken);

        var dir = Path.Combine(_root, "task-memory", projectId.ToString("N"));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        Assert.Single(Directory.GetFiles(dir, "*.json"));
    }

    [Fact]
    public async Task NewerSchemaVersionIsRejected()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var state = TaskMemoryStore.CreateEmpty(projectId, taskId);
        state.SchemaVersion = TaskMemoryStore.SchemaVersion + 1;

        var path = TaskMemoryStore.ResolvePath(_root, projectId, taskId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(state, TaskMemoryStore.JsonOptions), TestContext.Current.CancellationToken);

        store.Invalidate(projectId, taskId);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MismatchedIdentityFileIsRejected()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var state = TaskMemoryStore.CreateEmpty(projectId, Guid.NewGuid());

        var path = TaskMemoryStore.ResolvePath(_root, projectId, taskId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(state, TaskMemoryStore.JsonOptions), TestContext.Current.CancellationToken);

        store.Invalidate(projectId, taskId);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ThrowingMutationDoesNotPersist()
    {
        var store = CreateStore();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MutateAsync<int>(projectId, taskId, state =>
        {
            state.Plan.Add(new TaskPlanItem { Title = "doomed" });
            throw new InvalidOperationException("boom");
        }, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(TaskMemoryStore.ResolvePath(_root, projectId, taskId)));

        store.Invalidate(projectId, taskId);
        var reloaded = await store.LoadAsync(projectId, taskId, TestContext.Current.CancellationToken);
        Assert.Equal(0, reloaded.Revision);
        Assert.Empty(reloaded.Plan);
    }
}