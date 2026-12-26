namespace ProjectBeacon.Cli.Tests.TaskMemory;

using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class TaskMemoryContractTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-tmc-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _taskId = Guid.NewGuid();
    private readonly TaskMemoryStore _store;
    private readonly TaskMemoryService _service;

    public TaskMemoryContractTests()
    {
        _store = new TaskMemoryStore(() => _root);
        _service = new TaskMemoryService(_store);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadContractIsNullBeforeCreation()
    {
        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);

        Assert.Null(contract);
    }

    [Fact]
    public async Task EnsureContractPreservesOriginalRequestAcrossUpdates()
    {
        await _service.EnsureContractAsync(_projectId, _taskId, "Original ask", Ct);
        await _service.EnsureContractAsync(_projectId, _taskId, "Different ask", Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Equal("Original ask", contract!.OriginalRequest);
    }

    [Fact]
    public async Task UpdateContractSetsConstraintsAndAcceptanceCriteria()
    {
        await _service.EnsureContractAsync(_projectId, _taskId, "Ask", Ct);

        await _service.UpdateContractAsync(
            _projectId, _taskId,
            ["criterion one", "criterion two"],
            ["constraint one"],
            Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Equal(2, contract!.AcceptanceCriteria.Count);
        Assert.Contains("criterion one", contract.AcceptanceCriteria);
        Assert.Single(contract.Constraints);
        Assert.Equal("Ask", contract.OriginalRequest);
    }

    [Fact]
    public async Task UpdateContractTrimsAndDropsEmptyEntries()
    {
        await _service.EnsureContractAsync(_projectId, _taskId, "Ask", Ct);

        await _service.UpdateContractAsync(
            _projectId, _taskId,
            ["  criterion  ", "", "   "],
            null,
            Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Single(contract!.AcceptanceCriteria);
        Assert.Equal("criterion", contract.AcceptanceCriteria[0]);
        Assert.Empty(contract.Constraints);
    }

    [Fact]
    public async Task UpdateContractBumpsRevisionAndJournals()
    {
        await _service.EnsureContractAsync(_projectId, _taskId, "Ask", Ct);
        var before = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        var beforeRevision = before!.Revision;

        await _service.UpdateContractAsync(_projectId, _taskId, null, ["a constraint"], Ct);

        var after = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.True(after!.Revision > beforeRevision);
        var journal = await _service.ReadJournalAsync(_projectId, _taskId, 0, Ct);
        Assert.Contains(journal, j => j.Kind == TaskMemoryJournalKind.ContractUpdated);
    }
}