namespace ProjectBeacon.Cli.Tests.TaskMemory;

using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class TaskMemoryContextSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-tmc-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _taskId = Guid.NewGuid();
    private readonly TaskMemoryStore _store;
    private readonly TaskMemoryService _service;

    public TaskMemoryContextSyncTests()
    {
        _store = new TaskMemoryStore(() => _root);
        _service = new TaskMemoryService(_store);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private AgentHarnessAuthorization Authorization(Guid? taskId) => new(
        "https://beacon.test", "token", _projectId, taskId, Guid.NewGuid(),
        1, Path.GetTempPath(), DateTime.UtcNow.AddMinutes(2));

    private static NativeAgentSessionState Session(params string[] userPrompts)
    {
        var session = new NativeAgentSessionState();
        session.Messages.Add(new JsonObject { ["role"] = "system", ["content"] = "system prompt" });
        foreach (var prompt in userPrompts)
            session.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = prompt });
        return session;
    }

    [Fact]
    public async Task CreatesContractFromFirstUserPrompt()
    {
        var auth = Authorization(_taskId);
        var session = Session("original task request");

        await TaskMemoryContextSync.EnsureContractAsync(_service, auth, session, null, Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Equal("original task request", contract?.OriginalRequest);
    }

    [Fact]
    public async Task UsesFirstUserPromptNotLaterOnes()
    {
        var auth = Authorization(_taskId);
        var session = Session("first original request", "a follow-up question");

        await TaskMemoryContextSync.EnsureContractAsync(_service, auth, session, null, Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Equal("first original request", contract?.OriginalRequest);
    }

    [Fact]
    public async Task IsNoOpWhenContractAlreadyInitialized()
    {
        var auth = Authorization(_taskId);
        await _service.EnsureContractAsync(_projectId, _taskId, "durable original", Ct);
        var revisionBefore = (await _store.LoadAsync(_projectId, _taskId, Ct)).Revision;

        await TaskMemoryContextSync.EnsureContractAsync(_service, auth, Session("a different prompt"), null, Ct);

        var state = await _store.LoadAsync(_projectId, _taskId, Ct);
        Assert.Equal(revisionBefore, state.Revision);
        Assert.Equal("durable original", state.Contract?.OriginalRequest);
    }

    [Fact]
    public async Task SkipsWhenTaskIdIsNull()
    {
        var auth = Authorization(null);

        await TaskMemoryContextSync.EnsureContractAsync(_service, auth, Session("original task"), null, Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Null(contract);
    }

    [Fact]
    public async Task SkipsWhenServiceIsNull()
    {
        await TaskMemoryContextSync.EnsureContractAsync(null, Authorization(_taskId), Session("original task"), null, Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Null(contract);
    }

    [Fact]
    public async Task SkipsWhenAuthorizationIsNull()
    {
        await TaskMemoryContextSync.EnsureContractAsync(_service, null, Session("original task"), null, Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Null(contract);
    }

    [Fact]
    public async Task SkipsWhenSessionHasNoUserMessage()
    {
        var session = new NativeAgentSessionState();
        session.Messages.Add(new JsonObject { ["role"] = "system", ["content"] = "system prompt" });

        await TaskMemoryContextSync.EnsureContractAsync(_service, Authorization(_taskId), session, null, Ct);

        var contract = await _service.ReadContractAsync(_projectId, _taskId, Ct);
        Assert.Null(contract);
    }

    [Fact]
    public async Task SwallowsStoreFailuresAndLogs()
    {
        var logs = new List<string>();
        var throwingStore = new TaskMemoryStore(() => throw new InvalidOperationException("root boom"));
        var throwingService = new TaskMemoryService(throwingStore);

        await TaskMemoryContextSync.EnsureContractAsync(
            throwingService, Authorization(_taskId), Session("original task"), logs.Add, Ct);

        Assert.Contains(logs, entry => entry.Contains("auto-init skipped", StringComparison.Ordinal));
    }
}