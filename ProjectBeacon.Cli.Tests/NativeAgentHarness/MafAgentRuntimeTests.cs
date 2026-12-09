namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Runtime.CompilerServices;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class MafAgentRuntimeTests
{
    [Fact]
    public async Task DoesNotCommitMafSidecarWhenOutputContinuationLimitIsExhausted()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-incomplete-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            LlamaSwapPort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var llama = new ClientLlamaSwap { SkipRealProcess = true, UseOwnSwapper = false };
        var provider = new RepeatedLengthProvider();
        var runtime = new MafAgentRuntime(
            control,
            llama,
            new StubLlamaSync(),
            loadSettings,
            providerFactory: (_, _, _) => provider);

        try
        {
            var sessionId = await runtime.CreateSessionAsync("MAF incomplete output", CancellationToken.None);
            var transcriptPath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(settings.AgentDataDir))!,
                "sessions",
                sessionId + ".json");
            var mafSessionPath = transcriptPath + ".maf-session.json";

            await runtime.SendPromptAsync(
                sessionId,
                "Produce the complete answer without truncation.",
                "beacon-local/test-model",
                CancellationToken.None);

            var status = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15));

            Assert.Equal("error", status.Finish);
            Assert.Contains("output-token limit", status.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(4, provider.RequestCount);
            Assert.False(File.Exists(mafSessionPath));
            Assert.True(File.Exists(transcriptPath));
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task PersistsCompletedMafTurnAndRecoversAfterRestartWithoutReplayingInterruptedTurn()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            LlamaSwapPort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        var blocking = new BlockingProvider();
        var providerCalls = 0;
        await using var llama = new ClientLlamaSwap { SkipRealProcess = true, UseOwnSwapper = false };
        var runtime = new MafAgentRuntime(
            control,
            llama,
            new StubLlamaSync(),
            loadSettings,
            providerFactory: (_, _, _) => Interlocked.Increment(ref providerCalls) switch
            {
                1 => new TextProvider("The first turn completed."),
                2 => blocking,
                _ => throw new InvalidOperationException("The restarted runtime must use its own provider factory.")
            });

        string? sessionId = null;
        string? transcriptPath = null;
        string? mafSessionPath = null;
        var runtimeDisposed = false;
        try
        {
            sessionId = await runtime.CreateSessionAsync("MAF restart recovery", CancellationToken.None);
            transcriptPath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(settings.AgentDataDir))!,
                "sessions",
                sessionId + ".json");
            mafSessionPath = transcriptPath + ".maf-session.json";

            await runtime.SendPromptAsync(
                sessionId,
                "Complete the initial task.",
                "beacon-local/test-model",
                CancellationToken.None);
            var firstStatus = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15));
            Assert.Equal("stop", firstStatus.Finish);
            Assert.True(File.Exists(mafSessionPath));
            var completedMafSnapshot = await File.ReadAllTextAsync(mafSessionPath);

            await runtime.SendPromptAsync(
                sessionId,
                "Start a second task that will be interrupted.",
                "beacon-local/test-model",
                CancellationToken.None);
            await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await runtime.AbortAsync(sessionId, CancellationToken.None);

            var abortedStatus = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(abortedStatus!.Ended);
            Assert.Equal("aborted", abortedStatus.Finish);
            Assert.True(blocking.CancellationObserved);
            Assert.Equal(completedMafSnapshot, await File.ReadAllTextAsync(mafSessionPath));

            await runtime.DisposeAsync();
            runtimeDisposed = true;

            string? observedPrompt = null;
            await using var restartedLlama = new ClientLlamaSwap { SkipRealProcess = true, UseOwnSwapper = false };
            var restartedRuntime = new MafAgentRuntime(
                control,
                restartedLlama,
                new StubLlamaSync(),
                loadSettings,
                providerFactory: (_, _, _) => new TextProvider("Recovered safely.", request =>
                {
                    observedPrompt = request.Messages
                        .Select(message => message?["content"]?.GetValue<string>() ?? string.Empty)
                        .FirstOrDefault(value => value.Contains("## Current user request", StringComparison.Ordinal));
                }));

            try
            {
                await restartedRuntime.SendPromptAsync(
                    sessionId,
                    "Continue with the current task.",
                    "beacon-local/test-model",
                    CancellationToken.None);
                var resumedStatus = await WaitForTurnAsync(restartedRuntime, sessionId, TimeSpan.FromSeconds(15));

                Assert.Equal("stop", resumedStatus.Finish);
                Assert.NotNull(observedPrompt);
                Assert.Contains("previous ProjectBeacon turn ended before its MAF session state was committed",
                    observedPrompt, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Do not blindly repeat mutating operations", observedPrompt, StringComparison.Ordinal);
                Assert.Contains("## Interrupted previous request", observedPrompt, StringComparison.Ordinal);
                Assert.Contains("Start a second task that will be interrupted.", observedPrompt, StringComparison.Ordinal);
                Assert.EndsWith("Continue with the current task.", observedPrompt, StringComparison.Ordinal);
            }
            finally
            {
                await restartedRuntime.DisposeAsync();
            }
        }
        finally
        {
            if (!runtimeDisposed)
                await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task<AgentTurnStatus> WaitForTurnAsync(
        MafAgentRuntime runtime,
        string sessionId,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var status = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            if (status is { Ended: true })
                return status;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        var last = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
        throw new TimeoutException(last?.Error ?? "The MAF agent turn did not finish before the test deadline.");
    }

    private sealed class RepeatedLengthProvider : IChatProvider
    {
        public int RequestCount { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestCount++;
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Partial output.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "length");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class TextProvider(string response, Action<ChatProviderRequest>? onRequest = null) : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            onRequest?.Invoke(request);
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: response);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 12, CompletionTokens: 5);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class BlockingProvider : IChatProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CancellationObserved { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Partial response before abort.");
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }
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
