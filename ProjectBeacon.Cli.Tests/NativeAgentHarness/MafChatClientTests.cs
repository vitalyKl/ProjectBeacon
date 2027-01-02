namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class MafChatClientTests
{
    [Fact]
    public async Task MapsInstructionsFunctionCallsAndFunctionResultsAcrossProviderBoundary()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new RecordingProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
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
        Assert.Equal(2, metrics.ProviderGenerationDurationsMilliseconds.Count);
        Assert.All(metrics.ProviderGenerationDurationsMilliseconds, duration => Assert.True(duration >= 0));
        Assert.NotNull(metrics.FirstOutputLatencyMilliseconds);
        Assert.True(metrics.FirstOutputLatencyMilliseconds.Value >= 0);
    }

    [Fact]
    public async Task RefreshesChatTurnBudgetForEachMafProviderRequest()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new RecordingProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        var remainingSeconds = 600;
        using var client = new MafChatClient(
            providerSession,
            contextBudget: null,
            chatTurnRemainingSecondsProvider: () => remainingSeconds);
        var options = new ChatOptions { Instructions = "Use only the supplied Beacon tools.", Tools = [new StubFunction()] };

        var firstUpdates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Inspect the project.")],
            options,
            TestContext.Current.CancellationToken))
            firstUpdates.Add(update);

        var firstBudget = Assert.IsType<string>(
            provider.Requests[0].Messages[0]?["content"]?.GetValue<string>());
        Assert.Contains("about 600 seconds remain", firstBudget, StringComparison.Ordinal);

        var call = Assert.IsType<FunctionCallContent>(
            Assert.Single(firstUpdates.SelectMany(update => update.Contents).OfType<FunctionCallContent>()));
        remainingSeconds = 45;
        var continuation = new ChatMessage[]
        {
            new(ChatRole.Assistant, new List<AIContent> { call }),
            new(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent(call.CallId, """{"calls":[{"result":"ok"}]}""")
            })
        };
        await foreach (var _ in client.GetStreamingResponseAsync(
            continuation, options, TestContext.Current.CancellationToken))
        {
        }

        var secondBudget = Assert.IsType<string>(
            provider.Requests[1].Messages[0]?["content"]?.GetValue<string>());
        Assert.Contains("about 45 seconds remain", secondBudget, StringComparison.Ordinal);
        Assert.Contains("CHAT TURN DEADLINE", secondBudget, StringComparison.Ordinal);
        Assert.DoesNotContain("about 600 seconds remain", secondBudget, StringComparison.Ordinal);
        Assert.Equal(2, client.ReadMetrics().ProviderRequestCount);
    }

    [Fact]
    public async Task RuntimeTurnCancellationStopsProviderEvenWhenResponseEnumerationTokenIsNotCancelled()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new CancellationBlockingProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        using var turnCancellation = new CancellationTokenSource();
        using var client = new MafChatClient(
            providerSession,
            contextBudget: null,
            turnCancellationToken: turnCancellation.Token);

        var updates = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Start a cancellable request.")],
            cancellationToken: CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);

        try
        {
            Assert.True(await updates.MoveNextAsync());
            await provider.ReadyForCancellation.WaitAsync(
                TimeSpan.FromSeconds(15),
                TestContext.Current.CancellationToken);

            turnCancellation.Cancel();

            Assert.True(client.TurnCancellationRequested,
                "The runtime turn token was not bridged to the MAF client lifetime.");
            await provider.CancellationObserved.WaitAsync(
                TimeSpan.FromSeconds(15),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            await updates.DisposeAsync();
        }
    }

    [Fact]
    public async Task RejectsIncompleteProviderStreamBeforeExposingToolCalls()
    {
        await using var modelRuntime = new ClientModelRuntime();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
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

    private sealed class CancellationBlockingProvider : IChatProvider
    {
        private readonly TaskCompletionSource _readyForCancellation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancellationObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadyForCancellation => _readyForCancellation.Task;
        public Task CancellationObserved => _cancellationObserved.Task;

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "started");
            _readyForCancellation.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _cancellationObserved.TrySetResult();
                throw;
            }
        }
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
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new BackpressureProvider(MafChatClient.MaxBufferedUpdates);
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession);

        var updates = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Stream a long response.")],
            cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        try
        {
            Assert.True(await updates.MoveNextAsync());
            await provider.BufferFilled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            await provider.NextUpdateBlocked.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var emittedWhileBlocked = provider.EmittedCount;
            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

            Assert.Equal(MafChatClient.MaxBufferedUpdates + 2, emittedWhileBlocked);
            Assert.Equal(emittedWhileBlocked, provider.EmittedCount);
        }
        finally
        {
            await updates.DisposeAsync();
        }

        await provider.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.True(provider.Disposed);
    }

    [Fact]
    public async Task RecordsFailedProviderRequestDurationWithoutInventingFirstOutputLatency()
    {
        await using var modelRuntime = new ClientModelRuntime();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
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
        Assert.Empty(metrics.ProviderGenerationDurationsMilliseconds);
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
                    ChatProviderEventKind.Usage,
                    PromptTokens: 120,
                    CompletionTokens: 8);
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.Finished,
                    FinishReason: "tool_calls");
            }
            else
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Done.");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.Usage,
                    PromptTokens: 240,
                    CompletionTokens: 2);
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

    private sealed class StubModelSync : IDaemonModelSync
    {
        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => action();
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncNowAsync(CancellationToken ct) => Task.CompletedTask;
        public void Release() { }
    }

    [Fact]
    public async Task PreflightCompactsOversizedRequestsBeforeTheFirstSend()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new SimpleTextProvider("Done.");
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession, HarnessContextBudget.Create(1024, null));

        await foreach (var _ in client.GetStreamingResponseAsync(
            BuildOversizedMessages(),
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(1, client.PreflightCompactionCount);
        var sent = provider.Requests[0];
        var assistantTexts = sent.Messages.OfType<JsonObject>()
            .Where(m => m["role"]?.GetValue<string>() == "assistant")
            .Select(m => m["content"]?.GetValue<string>())
            .Where(text => text is not null)
            .ToList();
        Assert.Equal(6, assistantTexts.Count);
        // The three newest assistants sit inside the protected tail (ContextPreflightTailMessages = 6
        // over 13 messages) and must stay untouched; only the older assistant text is clipped.
        Assert.All(assistantTexts.Skip(3), text => Assert.Equal(1200, text!.Length));
        Assert.All(assistantTexts.Take(3), text => Assert.True(text!.Length <= 500));
    }

    [Fact]
    public async Task RetriesACompactedRequestAfterAContextLengthRejection()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new OverflowOnceProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession, HarnessContextBudget.Create(1024, null));

        var recovered = false;
        await foreach (var update in client.GetStreamingResponseAsync(
            BuildOversizedMessages(),
            cancellationToken: TestContext.Current.CancellationToken))
        {
            recovered |= update.Contents.OfType<TextContent>().Any(content => content.Text == "recovered");
        }

        Assert.True(recovered);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(1, client.ContextRequestRetryCount);
        Assert.True(provider.Requests[1].Messages.Count < provider.Requests[0].Messages.Count);
    }

    [Fact]
    public async Task LongTaskWithRepeatedCompactionRecoversAndRecordsWhyEachRequestChanged()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new OverflowTwiceProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        var logged = new List<string>();
        using var client = new MafChatClient(
            providerSession,
            HarnessContextBudget.Create(1024, null),
            diagnosticLog: logged.Add);

        var recovered = false;
        await foreach (var update in client.GetStreamingResponseAsync(
            BuildOversizedMessages(),
            cancellationToken: TestContext.Current.CancellationToken))
        {
            recovered |= update.Contents.OfType<TextContent>().Any(content => content.Text == "recovered");
        }

        Assert.True(recovered);
        // One preflight reduction plus two post-rejection retries: the repeated compaction of one
        // long task, and the turn survives every rejection without replaying emitted content.
        Assert.Equal(3, provider.Requests.Count);
        Assert.Equal(1, client.PreflightCompactionCount);
        Assert.Equal(2, client.ContextRequestRetryCount);
        Assert.True(provider.Requests[1].Messages.Count < provider.Requests[0].Messages.Count);
        Assert.True(provider.Requests[2].Messages.Count < provider.Requests[1].Messages.Count);

        // Diagnostic records explain each reduction: estimate vs budget for the preflight pass,
        // then the provider rejection with the applied compaction level, target, and retry index.
        var diagnostics = client.ContextGuardDiagnostics;
        Assert.Equal(logged, diagnostics);
        Assert.Equal(3, diagnostics.Count);
        Assert.Contains("reduced before send", diagnostics[0], StringComparison.Ordinal);
        Assert.Contains("level=Preflight", diagnostics[0], StringComparison.Ordinal);
        Assert.Contains("level=Aggressive", diagnostics[1], StringComparison.Ordinal);
        Assert.Contains("retry 1/", diagnostics[1], StringComparison.Ordinal);
        Assert.Contains("level=Minimal", diagnostics[2], StringComparison.Ordinal);
        Assert.Contains("retry 2/", diagnostics[2], StringComparison.Ordinal);
    }

    private sealed class OverflowTwiceProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            if (Requests.Count <= 2)
                throw new ChatProviderException(
                    "Chat provider returned HTTP 400. context_length_exceeded",
                    400,
                    retryable: false);

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "recovered");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    [Fact]
    public async Task DoesNotRetryAContextRejectionAfterContentWasEmitted()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new EmitThenOverflowProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession, HarnessContextBudget.Create(1024, null));

        await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                BuildOversizedMessages(),
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Single(provider.Requests);
        Assert.Equal(0, client.ContextRequestRetryCount);
    }

    [Fact]
    public async Task StopsRequestLevelRetriesAtTheConfiguredLimit()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new AlwaysOverflowProvider();
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        using var client = new MafChatClient(providerSession, HarnessContextBudget.Create(1024, null));

        await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                BuildOversizedMessages(),
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(HarnessContextLimits.MaxContextRequestRetries + 1, provider.Requests.Count);
        Assert.Equal(HarnessContextLimits.MaxContextRequestRetries, client.ContextRequestRetryCount);
        Assert.Contains(
            client.ContextGuardDiagnostics,
            text => text.Contains("context length exceeded persisting after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CalibratesTheEstimatorFromProviderUsage()
    {
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new UsageReportingProvider(4000);
        await using var providerSession = new NativeAgentProviderSession(
            new NativeResolvedProvider("test-provider", "https://provider.test/v1", null, "test-model", false),
            modelRuntime,
            new StubModelSync(),
            (_, _, _) => provider);
        var estimator = new HarnessTokenEstimator();
        using var client = new MafChatClient(providerSession, HarnessContextBudget.Create(8192, null), estimator);

        await foreach (var _ in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "A small message.")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        Assert.Single(provider.Requests);
        Assert.True(estimator.CalibrationFactor > 1.5);
    }

    private static List<ChatMessage> BuildOversizedMessages()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "start") };
        for (var index = 0; index < 6; index++)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant, new string('a', 1200)));
            messages.Add(new ChatMessage(ChatRole.User, new string('u', 200)));
        }

        return messages;
    }

    private sealed class SimpleTextProvider(string text) : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: text);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class OverflowOnceProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            if (Requests.Count == 1)
                throw new ChatProviderException(
                    "Chat provider returned HTTP 400. context_length_exceeded",
                    400,
                    retryable: false);

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "recovered");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class EmitThenOverflowProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "partial");
            throw new ChatProviderException(
                "Chat provider returned HTTP 400. context_length_exceeded",
                400,
                retryable: false);
        }
    }

    private sealed class AlwaysOverflowProvider : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            // An inert event with no finish reason satisfies the iterator contract without
            // emitting content, so the client-side overflow guard still treats this as a
            // pre-emission rejection.
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: null);
            throw new ChatProviderException(
                "Chat provider returned HTTP 400. context_length_exceeded",
                400,
                retryable: false);
        }
    }

    private sealed class UsageReportingProvider(int promptTokens) : IChatProvider
    {
        public List<ChatProviderRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return new ChatProviderEvent(
                ChatProviderEventKind.Usage,
                PromptTokens: promptTokens,
                CompletionTokens: 5);
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Done.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }
}
