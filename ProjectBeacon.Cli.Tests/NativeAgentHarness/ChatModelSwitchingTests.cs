namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Runtime.CompilerServices;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// TZ §9.1/§9.2 contract: one shared history across turns, each turn pinned to the model it
/// started with, and no provider switch inside an already started turn. Pinned for both the
/// native and the MAF runtime through the shared execution gateway.
/// </summary>
public sealed class ChatModelSwitchingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingModelsBetweenTurns_KeepsOneSharedHistory(bool useMaf)
    {
        var provider = new TextOnlyProvider();
        await using var harness = new Harness(useMaf, provider);
        var runtime = harness.Runtime;
        var session = await runtime.CreateSessionAsync("switching", CancellationToken.None);

        await runtime.SendPromptAsync(session, "first question", "beacon-local/model-a", CancellationToken.None);
        await FinishTurnAsync(runtime, session);
        var afterFirst = provider.Requests.Count;

        await runtime.SendPromptAsync(session, "second question", "beacon-local/model-b", CancellationToken.None);
        await FinishTurnAsync(runtime, session);
        var afterSecond = provider.Requests.Count;

        // A remote provider/model definition: the provider id resolves through the workstation's
        // provider connections, the model id travels to the provider.
        await runtime.SendPromptAsync(session, "third question", "openai/gpt-5-mini", CancellationToken.None);
        await FinishTurnAsync(runtime, session);

        // Every request a turn made carries that turn's model — the selection cannot drift
        // inside the turn. Local requests reach the provider with the bare model name: the
        // beacon-local/ prefix names the workstation slot, not the provider model.
        Assert.All(provider.Requests.Take(afterFirst), request => Assert.Equal("model-a", request.Model));
        Assert.All(provider.Requests.Skip(afterFirst).Take(afterSecond - afterFirst),
            request => Assert.Equal("model-b", request.Model));
        Assert.All(provider.Requests.Skip(afterSecond), request => Assert.Equal("gpt-5-mini", request.Model));

        var lastRequest = provider.Requests[^1];
        var contents = ReadContents(lastRequest);
        Assert.Contains("first question", contents);
        Assert.Contains("second question", contents);
        Assert.Contains("third question", contents);

        // The session remembers its last model: a prompt without an explicit model reuses it
        // and still sees the whole history.
        await runtime.SendPromptAsync(session, "fourth question", null, CancellationToken.None);
        await FinishTurnAsync(runtime, session);
        var followUp = provider.Requests[^1];
        Assert.Equal("gpt-5-mini", followUp.Model);
        var followUpContents = ReadContents(followUp);
        Assert.Contains("first question", followUpContents);
        Assert.Contains("third question", followUpContents);
        Assert.Contains("fourth question", followUpContents);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MidTurnPrompt_IsRejectedAndTheRunningTurnKeepsItsModel(bool useMaf)
    {
        var provider = new GatedProvider();
        await using var harness = new Harness(useMaf, provider);
        var runtime = harness.Runtime;
        var session = await runtime.CreateSessionAsync("pinned", CancellationToken.None);

        var running = runtime.SendPromptAsync(session, "hold", "beacon-local/model-a", CancellationToken.None);
        await WaitForConditionAsync(() => provider.Requests.Count == 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.SendPromptAsync(session, "switch mid-turn", "beacon-local/model-b", CancellationToken.None));

        // Release the gate before asserting so a failed assertion can never leave a gated turn
        // behind for the runtime disposal to wait on.
        provider.Gate.TrySetResult();
        await running;
        await FinishTurnAsync(runtime, session);
        Assert.Equal("model-a", provider.Requests[0].Model);
        Assert.Equal("model-a", provider.Requests[^1].Model);
    }

    private static List<string> ReadContents(ChatProviderRequest request) =>
        request.Messages
            .Select(message => message?["content"]?.GetValue<string>())
            .Where(content => content is not null)
            .Select(content => content!)
            .ToList();

    private static async Task FinishTurnAsync(IBeaconAgentRuntime runtime, string sessionId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        AgentTurnStatus? status = null;
        while (DateTime.UtcNow < deadline)
        {
            status = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            if (status is { Ended: true })
                break;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        if (status is not { Ended: true })
            throw new TimeoutException("The agent turn did not finish before the test deadline.");
        if (!string.Equals(status.Finish, "stop", StringComparison.Ordinal))
            throw new InvalidOperationException($"The turn did not complete: finish={status.Finish}, error={status.Error}.");
    }

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The condition was not met before the test deadline.");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _temp = Path.Combine(
            Path.GetTempPath(), "beacon-switching-" + Guid.NewGuid().ToString("N"));
        private readonly HttpClient _control = new(new ConnectionStubHandler())
        { BaseAddress = new Uri("https://beacon.test/") };
        private readonly ClientModelRuntime _modelRuntime = new() { SkipRealProcess = true };

        internal Harness(bool useMaf, IChatProvider provider)
        {
            Runtime = useMaf
                ? new MafAgentRuntime(_control, _modelRuntime, new CompletingModelSync(), LoadSettings,
                    providerFactory: (_, _, _) => provider)
                : new NativeAgentRuntime(_control, _modelRuntime, new CompletingModelSync(), LoadSettings,
                    providerFactory: (_, _, _) => provider);
        }

        internal IBeaconAgentRuntime Runtime { get; }

        private WorkstationSettings LoadSettings() => new()
        {
            AgentDataDir = Path.Combine(_temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            _control.Dispose();
            await _modelRuntime.DisposeAsync();
            try { Directory.Delete(_temp, true); } catch { }
        }
    }

    /// <summary>Answers the provider-connections lookup so a remote provider/model resolves in tests.</summary>
    private sealed class ConnectionStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = """{"value":[{"providerId":"openai","baseUrl":"https://provider.test/v1","apiKey":"test-key"}]}""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class CompletingModelSync : IDaemonModelSync
    {
        public Task RunModelTaskAsync(ModelResidencyPolicy residency, ModelWorkPriority priority, Func<IModelTaskLease, Task> action, CancellationToken ct)
            => action(NoopModelTaskLease.Instance);

        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => action();
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncNowAsync(CancellationToken ct) => Task.CompletedTask;
        public void Release() { }
    }

    private sealed class TextOnlyProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            await Task.Yield();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "ok");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class GatedProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            await Gate.Task;
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "ok");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }
}