namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class MafChatClientTests
{
    [Fact]
    public async Task MapsInstructionsFunctionCallsAndFunctionResultsAcrossProviderBoundary()
    {
        await using var llama = new ClientLlamaSwap();
        var provider = new RecordingProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            llama,
            new StubLlamaSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession);

        var options = new ChatOptions
        {
            Instructions = "Use only the supplied Beacon tools.",
            Tools = [new StubFunction()]
        };

        var firstUpdates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Inspect the project.")],
            options,
            TestContext.Current.CancellationToken))
        {
            firstUpdates.Add(update);
        }

        var firstRequest = Assert.IsType<ChatProviderRequest>(provider.Requests[0]);
        Assert.Equal("system", firstRequest.Messages[0]?["role"]?.GetValue<string>());
        Assert.Equal(
            "Use only the supplied Beacon tools.",
            firstRequest.Messages[0]?["content"]?.GetValue<string>());
        Assert.Equal("user", firstRequest.Messages[1]?["role"]?.GetValue<string>());
        Assert.Equal("beacon_execute_tool_batch",
            firstRequest.Tools[0]?["function"]?["name"]?.GetValue<string>());

        var functionCall = Assert.IsType<FunctionCallContent>(
            Assert.Single(firstUpdates.SelectMany(update => update.Contents)
                .OfType<FunctionCallContent>()));
        Assert.Equal("call-1", functionCall.CallId);
        Assert.Equal("beacon_execute_tool_batch", functionCall.Name);

        var nextMessages = new ChatMessage[]
        {
            new(ChatRole.Assistant, new List<AIContent> { functionCall }),
            new(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent(functionCall.CallId, """{"calls":[{"result":"ok"}]}""")
            })
        };

        await foreach (var _ in client.GetStreamingResponseAsync(
            nextMessages,
            options,
            TestContext.Current.CancellationToken))
        {
        }

        var secondRequest = Assert.IsType<ChatProviderRequest>(provider.Requests[1]);
        Assert.Equal("system", secondRequest.Messages[0]?["role"]?.GetValue<string>());
        Assert.Equal("Use only the supplied Beacon tools.", secondRequest.Messages[0]?["content"]?.GetValue<string>());
        Assert.Equal("assistant", secondRequest.Messages[1]?["role"]?.GetValue<string>());
        Assert.Equal("call-1",
            secondRequest.Messages[1]?["tool_calls"]?[0]?["id"]?.GetValue<string>());
        Assert.Equal("tool", secondRequest.Messages[2]?["role"]?.GetValue<string>());
        Assert.Equal("call-1",
            secondRequest.Messages[2]?["tool_call_id"]?.GetValue<string>());
        Assert.Contains("result", secondRequest.Messages[2]?["content"]?.GetValue<string>() ?? string.Empty);

        var metrics = client.ReadMetrics();
        Assert.Equal(2, metrics.ProviderRequestCount);
        Assert.Equal(2, metrics.ProviderRequestDurationsMilliseconds.Count);
        Assert.All(metrics.ProviderRequestDurationsMilliseconds, duration => Assert.True(duration >= 0));
        Assert.NotNull(metrics.FirstOutputLatencyMilliseconds);
        Assert.True(metrics.FirstOutputLatencyMilliseconds.Value >= 0);
    }

    [Fact]
    public async Task RejectsIncompleteProviderStreamBeforeExposingToolCalls()
    {
        await using var llama = new ClientLlamaSwap();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            llama,
            new StubLlamaSync(),
            (_, _, _) => new IncompleteToolCallProvider());
        using var client = new MafChatClient(providerSession);
        var options = new ChatOptions { Tools = [new StubFunction()] };

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Read the project file.")],
                options,
                TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Contains("ended before its completion marker", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class IncompleteToolCallProvider : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: "truncated-call",
                ToolName: "beacon_execute_tool_batch",
                ToolArguments: """{"calls":[{"name":"read_file","arguments":{"path":"README.md"}}]}""");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task StreamingResponseBackpressuresProviderWhenTheUpdateBufferIsFull()
    {
        await using var llama = new ClientLlamaSwap();
        var provider = new BackpressureProvider(MafChatClient.MaxBufferedUpdates);
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            llama,
            new StubLlamaSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession);

        var updates = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Stream a long response.")],
            cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        try
        {
            Assert.True(await updates.MoveNextAsync());
            await provider.BufferFilled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await provider.NextUpdateBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var emittedWhileBlocked = provider.EmittedCount;
            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

            Assert.Equal(MafChatClient.MaxBufferedUpdates + 2, emittedWhileBlocked);
            Assert.Equal(emittedWhileBlocked, provider.EmittedCount);
        }
        finally
        {
            await updates.DisposeAsync();
        }

        await provider.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(provider.Disposed);
    }

    [Fact]
    public async Task RecordsFailedProviderRequestDurationWithoutInventingFirstOutputLatency()
    {
        await using var llama = new ClientLlamaSwap();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            llama,
            new StubLlamaSync(),
            (_, _, _) => new FailingProvider());
        using var client = new MafChatClient(providerSession);

        await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "This request fails before output.")],
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        var metrics = client.ReadMetrics();
        Assert.Equal(1, metrics.ProviderRequestCount);
        Assert.Single(metrics.ProviderRequestDurationsMilliseconds);
        Assert.True(metrics.ProviderRequestDurationsMilliseconds[0] >= 0);
        Assert.Null(metrics.FirstOutputLatencyMilliseconds);
    }

    private sealed class FailingProvider : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(
                ChatProviderEventKind.Usage,
                PromptTokens: 7,
                CompletionTokens: 0);
            await Task.Yield();
            throw new ChatProviderException(
                "Synthetic provider failure before first output.",
                (int)HttpStatusCode.BadGateway,
                retryable: false);
        }
    }

    private sealed class RecordingProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            await Task.Yield();

            if (Requests.Count == 1)
            {
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "call-1",
                    ToolName: "beacon_execute_tool_batch",
                    ToolArguments: """{"calls":[{"name":"read_file","arguments":{"path":"README.md"}}]}""");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.Finished,
                    FinishReason: "tool_calls");
            }
            else
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Done.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class BackpressureProvider(int bufferCapacity) : IChatProvider
    {
        private int _emittedCount;

        public int EmittedCount => Volatile.Read(ref _emittedCount);
        public TaskCompletionSource BufferFilled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextUpdateBlocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisposedSignal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            try
            {
                for (var index = 1; index <= bufferCapacity + 100; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref _emittedCount);
                    if (index == bufferCapacity + 1)
                        BufferFilled.TrySetResult();
                    if (index == bufferCapacity + 2)
                        NextUpdateBlocked.TrySetResult();
                    yield return new ChatProviderEvent(
                        ChatProviderEventKind.TextDelta,
                        Text: $"delta-{index}");
                    await Task.Yield();
                }

                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            }
            finally
            {
                Disposed = true;
                DisposedSignal.TrySetResult();
            }
        }
    }

    private sealed class StubFunction : AIFunctionDeclaration
    {
        private static readonly JsonElement Schema = CreateSchema();

        public override string Name => "beacon_execute_tool_batch";
        public override string Description => "Execute authorized Beacon tools.";
        public override JsonElement JsonSchema => Schema;

        private static JsonElement CreateSchema()
        {
            using var document = JsonDocument.Parse("""{"type":"object","properties":{"calls":{"type":"array"}}}""");
            return document.RootElement.Clone();
        }
    }

    private sealed class StubLlamaSync : IDaemonLlamaSync
    {
        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => action();
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncNowAsync(CancellationToken ct) => Task.CompletedTask;
        public void Release() { }
    }
}
