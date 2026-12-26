namespace ProjectBeacon.Cli.Tests.TaskMemory;

using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class TaskMemoryKnowledgeServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-tmk-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _taskId = Guid.NewGuid();
    private readonly TaskMemoryStore _store;
    private readonly TaskMemoryKnowledgeService _knowledge;

    public TaskMemoryKnowledgeServiceTests()
    {
        _store = new TaskMemoryStore(() => _root);
        _knowledge = new TaskMemoryKnowledgeService(_store);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<KnowledgeEntry> Save(
        KnowledgeEntryType type = KnowledgeEntryType.Fact,
        string title = "T",
        string content = "C",
        IReadOnlyList<string>? tags = null,
        TaskMemoryScope scope = TaskMemoryScope.Task,
        Guid? subtaskId = null,
        KnowledgeConfidence confidence = KnowledgeConfidence.AgentConclusion,
        IReadOnlyList<string>? sources = null,
        IReadOnlyList<string>? planRefs = null)
        => _knowledge.SaveKnowledgeAsync(
            _projectId, _taskId, type, title, content, tags, scope, subtaskId, confidence, sources, planRefs, null, Ct);

    [Fact]
    public async Task SaveCreatesTypedEntryAndJournals()
    {
        var entry = await Save(type: KnowledgeEntryType.Decision, title: "Chose X", content: "Because Y.");

        Assert.Equal(KnowledgeEntryType.Decision, entry.Type);
        Assert.Equal(1, entry.Version);
        Assert.Equal(KnowledgeFreshness.Current, entry.Freshness);

        var journal = await new TaskMemoryService(_store).ReadJournalAsync(_projectId, _taskId, take: 0, Ct);
        Assert.Contains(journal, j => j.Kind == TaskMemoryJournalKind.KnowledgeCreated);
    }

    [Fact]
    public async Task SaveRejectsEmptyTitleOrContentAndBadScope()
    {
        await Assert.ThrowsAsync<TaskMemoryValidationException>(() => Save(title: "   "));
        await Assert.ThrowsAsync<TaskMemoryValidationException>(() => Save(content: ""));
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => Save(scope: TaskMemoryScope.Subtask, subtaskId: null));
    }

    [Fact]
    public async Task UpdateSupersedesToNewVersionAndRetainsHistory()
    {
        var entry = await Save(title: "Original", content: "Old content");
        var originalVersion = entry.Version;

        var updated = await _knowledge.UpdateKnowledgeAsync(
            _projectId, _taskId, entry.Id, null, null, "New content", null, null, null, null, null, Ct);

        Assert.Equal(originalVersion + 1, updated.Version);
        Assert.Equal("New content", updated.Content);
        Assert.Single(updated.History);
        Assert.Equal(originalVersion, updated.History[0].Version);
        Assert.Equal("Old content", updated.History[0].Content);
    }

    [Fact]
    public async Task UpdateEnforcesVersionFreshness()
    {
        var entry = await Save(title: "T", content: "C");
        var version = entry.Version;

        await Assert.ThrowsAsync<TaskMemoryConflictException>(
            () => _knowledge.UpdateKnowledgeAsync(_projectId, _taskId, entry.Id, 99, "x", null, null, null, null, null, null, Ct));

        var updated = await _knowledge.UpdateKnowledgeAsync(
            _projectId, _taskId, entry.Id, version, null, "C2", null, null, null, null, null, Ct);
        Assert.Equal(version + 1, updated.Version);
    }

    [Fact]
    public async Task SearchFiltersByTypeAndQuery()
    {
        await Save(type: KnowledgeEntryType.Fact, title: "Alpha fact", content: "...");
        await Save(type: KnowledgeEntryType.Issue, title: "Beta issue", content: "...");

        var facts = await _knowledge.SearchKnowledgeAsync(
            _projectId, _taskId, null, KnowledgeEntryType.Fact, null, null, false, null, Ct);
        Assert.Single(facts);
        Assert.Equal("Alpha fact", facts[0].Title);

        var byQuery = await _knowledge.SearchKnowledgeAsync(
            _projectId, _taskId, "beta", null, null, null, false, null, Ct);
        Assert.Single(byQuery);
        Assert.Equal("Beta issue", byQuery[0].Title);
    }

    [Fact]
    public async Task SearchReturnsCompactResultsAndReadReturnsFullContent()
    {
        await Save(title: "T", content: "Full content here");
        var entry = (await _knowledge.SearchKnowledgeAsync(_projectId, _taskId, null, null, null, null, false, null, Ct)).Single();

        var read = await _knowledge.ReadKnowledgeAsync(_projectId, _taskId, entry.Id, Ct);
        Assert.Equal("Full content here", read.Content);
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => _knowledge.ReadKnowledgeAsync(_projectId, _taskId, Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task LinkMergesPlanRefsSourcesAndTagsDeduplicated()
    {
        var entry = await Save(title: "T", content: "C", planRefs: ["p1"], sources: ["s1"], tags: ["t1"]);

        var linked = await _knowledge.LinkKnowledgeAsync(
            _projectId, _taskId, entry.Id, ["p2", "p1"], ["s2"], ["t2", "t1"], Ct);

        Assert.Equal(2, linked.PlanRefs.Count);
        Assert.Contains("p1", linked.PlanRefs);
        Assert.Contains("p2", linked.PlanRefs);
        Assert.Equal(2, linked.Sources.Count);
        Assert.Equal(2, linked.Tags.Count);
    }

    [Fact]
    public async Task LinkRequiresSomethingToLink()
    {
        var entry = await Save(title: "T", content: "C");
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => _knowledge.LinkKnowledgeAsync(_projectId, _taskId, entry.Id, null, null, null, Ct));
    }

    [Fact]
    public async Task ArchiveMarksOutdatedWithoutDeletingAndIsExcludedByDefault()
    {
        var entry = await Save(title: "Fact", content: "...");

        var archived = await _knowledge.ArchiveKnowledgeAsync(
            _projectId, _taskId, entry.Id, KnowledgeFreshness.Archived, Ct);
        Assert.Equal(KnowledgeFreshness.Archived, archived.Freshness);

        var state = await _store.LoadAsync(_projectId, _taskId, Ct);
        Assert.Single(state.Knowledge);

        var defaultSearch = await _knowledge.SearchKnowledgeAsync(
            _projectId, _taskId, null, null, null, null, false, null, Ct);
        Assert.Empty(defaultSearch);

        var allSearch = await _knowledge.SearchKnowledgeAsync(
            _projectId, _taskId, null, null, null, null, true, null, Ct);
        Assert.Single(allSearch);
    }

    [Fact]
    public async Task ArchiveRejectsCurrentAsTarget()
    {
        var entry = await Save(title: "T", content: "C");
        await Assert.ThrowsAsync<TaskMemoryValidationException>(
            () => _knowledge.ArchiveKnowledgeAsync(_projectId, _taskId, entry.Id, KnowledgeFreshness.Current, Ct));
    }

    [Fact]
    public async Task SearchHonoursSubtaskScopeSeparation()
    {
        await Save(title: "shared", scope: TaskMemoryScope.Task);
        var subA = Guid.NewGuid();
        var subB = Guid.NewGuid();
        await Save(title: "for-A", scope: TaskMemoryScope.Subtask, subtaskId: subA);
        await Save(title: "for-B", scope: TaskMemoryScope.Subtask, subtaskId: subB);

        var forA = await _knowledge.SearchKnowledgeAsync(
            _projectId, _taskId, null, null, null, subA, false, null, Ct);

        Assert.Contains("shared", forA.Select(r => r.Title).ToArray());
        Assert.Contains("for-A", forA.Select(r => r.Title).ToArray());
        Assert.DoesNotContain("for-B", forA.Select(r => r.Title).ToArray());
    }

    [Fact]
    public async Task SearchWithoutSubtaskIdSeesAllScopes()
    {
        var subA = Guid.NewGuid();
        await Save(title: "shared", scope: TaskMemoryScope.Task);
        await Save(title: "for-A", scope: TaskMemoryScope.Subtask, subtaskId: subA);

        var all = await _knowledge.SearchKnowledgeAsync(
            _projectId, _taskId, null, null, null, null, false, null, Ct);

        Assert.Equal(2, all.Count);
    }
}