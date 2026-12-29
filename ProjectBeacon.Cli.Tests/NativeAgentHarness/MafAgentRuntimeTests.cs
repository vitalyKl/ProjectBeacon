namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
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
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var provider = new RepeatedLengthProvider();
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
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
    public async Task PreservesTextAndReasoningPartOrderAcrossInterleavedMafUpdates()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-part-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var diagnosticLogs = new ConcurrentQueue<string>();
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            diagnosticLogs.Enqueue,
            providerFactory: (_, _, _) => new InterleavedContentProvider());

        try
        {
            var sessionId = await runtime.CreateSessionAsync("MAF ordered stream", CancellationToken.None);
            var metricsId = Guid.NewGuid();
            await runtime.SendPromptAsync(
                sessionId,
                "Preserve the order of the streamed response.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, null, null) { MetricsCorrelationId = metricsId });

            var status = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15));
            Assert.Equal("stop", status.Finish);

            var parts = new List<AgentMessagePart>();
            await foreach (var part in runtime.StreamPartsAsync(sessionId, TestContext.Current.CancellationToken))
                parts.Add(part);

            var responseParts = parts
                .Where(part => part.Role == "assistant" && part.Kind is "text" or "reasoning")
                .ToArray();

            Assert.Equal(new[] { "text", "reasoning", "text" }, responseParts.Select(part => part.Kind));
            Assert.Equal(new[] { "First text.", "Reasoning note.", "Second text." },
                responseParts.Select(part => part.Body));
            Assert.EndsWith(":text:0", responseParts[0].ExternalId, StringComparison.Ordinal);
            Assert.EndsWith(":reasoning:0", responseParts[1].ExternalId, StringComparison.Ordinal);
            Assert.EndsWith(":text:1", responseParts[2].ExternalId, StringComparison.Ordinal);

            var metricsLog = await WaitForMetricsLogAsync(
                diagnosticLogs,
                line => line.StartsWith("maf metrics turn=1 ", StringComparison.Ordinal),
                TestContext.Current.CancellationToken);
            Assert.Contains("provider_requests=1", metricsLog, StringComparison.Ordinal);
            Assert.Contains("ttft_ms=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("provider_request_ms=[", metricsLog, StringComparison.Ordinal);
            Assert.Contains($"metrics_id={metricsId:N}", metricsLog, StringComparison.Ordinal);
            Assert.Contains("input_tokens=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("output_tokens=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("turn_elapsed_ms=", metricsLog, StringComparison.Ordinal);
            Assert.DoesNotContain("Preserve the order of the streamed response.", metricsLog, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task UsageOnlyProviderUpdateDoesNotCountAsFirstOutputOrGenerationTime()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-usage-only-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var diagnosticLogs = new ConcurrentQueue<string>();
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            diagnosticLogs.Enqueue,
            providerFactory: (_, _, _) => new UsageOnlyProvider());

        try
        {
            var sessionId = await runtime.CreateSessionAsync("MAF usage-only response", CancellationToken.None);
            await runtime.SendPromptAsync(
                sessionId,
                "This provider reports usage without emitting output.",
                "beacon-local/test-model",
                CancellationToken.None);

            var status = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15));
            Assert.Equal("stop", status.Finish);

            var usage = await runtime.ReadUsageAsync(sessionId, CancellationToken.None);
            Assert.Equal(7, usage.PromptTokens);
            Assert.Equal(0, usage.CompletionTokens);
            Assert.Equal(0, usage.GenerationSeconds);

            var metricsLog = await WaitForMetricsLogAsync(
                diagnosticLogs,
                line => line.StartsWith("maf metrics turn=1 ", StringComparison.Ordinal),
                TestContext.Current.CancellationToken);
            Assert.Contains("ttft_ms=n/a", metricsLog, StringComparison.Ordinal);
            Assert.Contains("input_tokens=7 output_tokens=0", metricsLog, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task AbortWaitsForScheduledTaskThatHasNotEnteredRunTurnYet()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-abort-before-turn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var scheduler = new CancelFirstModelTaskSync();
        var providerCalls = 0;
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            scheduler,
            loadSettings,
            providerFactory: (_, _, _) =>
            {
                Interlocked.Increment(ref providerCalls);
                return new TextProvider("The next turn ran after the cancelled queue entry.");
            });

        try
        {
            var sessionId = await runtime.CreateSessionAsync("MAF queued abort", CancellationToken.None);
            await runtime.SendPromptAsync(
                sessionId,
                "This turn is cancelled before the model action starts.",
                "beacon-local/test-model",
                CancellationToken.None);

            await scheduler.FirstTaskStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await runtime.AbortAsync(sessionId, CancellationToken.None);

            var aborted = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(aborted!.Ended);
            Assert.Equal("aborted", aborted.Finish);
            Assert.Equal(0, providerCalls);

            await runtime.SendPromptAsync(
                sessionId,
                "Run a fresh turn in the same session.",
                "beacon-local/test-model",
                CancellationToken.None);
            var completed = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(10));

            Assert.Equal("stop", completed.Finish);
            Assert.Equal(1, providerCalls);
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
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        var blocking = new BlockingProvider();
        var providerCalls = 0;
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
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
            var completedMafSnapshot = await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken);

            await runtime.SendPromptAsync(
                sessionId,
                "Start a second task that will be interrupted.",
                "beacon-local/test-model",
                CancellationToken.None);
            await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await runtime.AbortAsync(sessionId, CancellationToken.None);

            var abortedStatus = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(abortedStatus!.Ended);
            Assert.Equal("aborted", abortedStatus.Finish);
            Assert.True(blocking.CancellationObserved);
            Assert.Equal(completedMafSnapshot, await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken));

            await runtime.DisposeAsync();
            runtimeDisposed = true;

            string? observedPrompt = null;
            await using var restartedModelRuntime = new ClientModelRuntime { SkipRealProcess = true };
            var restartedRuntime = new MafAgentRuntime(
                control,
                restartedModelRuntime,
                new StubModelSync(),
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

    [Fact]
    public async Task LegacyVersionOneMafSidecarLoadsConservativelyAndRecoversWithoutMigration()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-legacy-sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        var blocking = new BlockingProvider();
        var providerCalls = 0;
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            providerFactory: (_, _, _) => Interlocked.Increment(ref providerCalls) switch
            {
                1 => new TextProvider("The first turn completed."),
                2 => blocking,
                _ => throw new InvalidOperationException("The restarted runtime must use its own provider factory.")
            });

        string? sessionId = null;
        string? mafSessionPath = null;
        var runtimeDisposed = false;
        try
        {
            sessionId = await runtime.CreateSessionAsync("MAF legacy sidecar", CancellationToken.None);
            var transcriptPath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(settings.AgentDataDir))!,
                "sessions",
                sessionId + ".json");
            mafSessionPath = transcriptPath + ".maf-session.json";

            await runtime.SendPromptAsync(
                sessionId,
                "Complete the initial task.",
                "beacon-local/test-model",
                CancellationToken.None);
            Assert.Equal("stop", (await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15))).Finish);

            // The second turn is interrupted, so the restarted session must recover conservatively.
            await runtime.SendPromptAsync(
                sessionId,
                "Start a task that will be interrupted.",
                "beacon-local/test-model",
                CancellationToken.None);
            await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await runtime.AbortAsync(sessionId, CancellationToken.None);
            Assert.True((await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None))!.Ended);

            // Rewrite the committed sidecar into the legacy version 1 shape: no turn marker,
            // the same framework payload. An old session must load without a full migration.
            var sidecar = JsonNode.Parse(
                    await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken))!
                .AsObject();
            sidecar["version"] = 1;
            sidecar.Remove("turnNumber");
            await File.WriteAllTextAsync(
                mafSessionPath, sidecar.ToJsonString(), TestContext.Current.CancellationToken);

            await runtime.DisposeAsync();
            runtimeDisposed = true;

            string? observedPrompt = null;
            await using var restartedModelRuntime = new ClientModelRuntime { SkipRealProcess = true };
            var restartedRuntime = new MafAgentRuntime(
                control,
                restartedModelRuntime,
                new StubModelSync(),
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
                Assert.Contains("## Interrupted previous request", observedPrompt, StringComparison.Ordinal);
                Assert.Contains("Start a task that will be interrupted.", observedPrompt, StringComparison.Ordinal);

                // Only after the turn succeeded is the sidecar rewritten as the current version:
                // the legacy payload was deserialized in place and never deleted beforehand.
                var rewritten = JsonNode.Parse(
                        await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken))!
                    .AsObject();
                Assert.Equal(2, rewritten["version"]?.GetValue<int>());
                Assert.NotNull(rewritten["turnNumber"]);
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

    [Fact]
    public async Task FutureVersionMafSidecarIsRejectedWithoutDeletingTheStoredSession()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-future-sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            providerFactory: (_, _, _) => new TextProvider("The first turn completed."));

        string? sessionId = null;
        string? mafSessionPath = null;
        var runtimeDisposed = false;
        try
        {
            sessionId = await runtime.CreateSessionAsync("MAF future sidecar", CancellationToken.None);
            var transcriptPath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(settings.AgentDataDir))!,
                "sessions",
                sessionId + ".json");
            mafSessionPath = transcriptPath + ".maf-session.json";

            await runtime.SendPromptAsync(
                sessionId,
                "Complete the initial task.",
                "beacon-local/test-model",
                CancellationToken.None);
            Assert.Equal("stop", (await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15))).Finish);

            var sidecar = JsonNode.Parse(
                    await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken))!
                .AsObject();
            sidecar["version"] = 99;
            await File.WriteAllTextAsync(
                mafSessionPath, sidecar.ToJsonString(), TestContext.Current.CancellationToken);

            await runtime.DisposeAsync();
            runtimeDisposed = true;

            await using var restartedModelRuntime = new ClientModelRuntime { SkipRealProcess = true };
            var restartedRuntime = new MafAgentRuntime(
                control,
                restartedModelRuntime,
                new StubModelSync(),
                loadSettings,
                providerFactory: (_, _, _) => new TextProvider("Never reached."));

            try
            {
                await restartedRuntime.SendPromptAsync(
                    sessionId,
                    "Continue with the current task.",
                    "beacon-local/test-model",
                    CancellationToken.None);
                var status = await WaitForTurnAsync(restartedRuntime, sessionId, TimeSpan.FromSeconds(15));

                Assert.Equal("error", status.Finish);
                Assert.Contains("does not match", status.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // A rejected unknown version stays on disk untouched: migration failures are
                // diagnosable and never delete the stored session as a side effect.
                var onDisk = JsonNode.Parse(
                        await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken))!
                    .AsObject();
                Assert.Equal(99, onDisk["version"]?.GetValue<int>());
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

    [Fact]
    public async Task RecoveryPromptIncludesSafeToolJournalEvidenceWithoutReplayingMcpPayloads()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-tool-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        var blocking = new ToolThenBlockingProvider();
        var providerCalls = 0;
        var mcp = new RecoveryMcpToolClient();
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            providerFactory: (_, _, _) => Interlocked.Increment(ref providerCalls) == 1
                ? new TextProvider("The initial turn completed.")
                : blocking,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));

        string? sessionId = null;
        string? transcriptPath = null;
        string? mafSessionPath = null;
        var runtimeDisposed = false;
        try
        {
            sessionId = await runtime.CreateSessionAsync("MAF interrupted MCP tool recovery", CancellationToken.None);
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
            var committedMafSnapshot = await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken);

            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                null,
                Guid.NewGuid(),
                1,
                temp,
                DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                sessionId,
                "Inspect the private configuration and update the project safely.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    HarnessAuthorization = authorization
                });

            await blocking.BlockedAfterTool.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(1, mcp.CallCount);
            Assert.Equal("private/config.json", mcp.LastPath);

            await runtime.AbortAsync(sessionId, CancellationToken.None);
            var abortedStatus = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(abortedStatus!.Ended);
            Assert.Equal("aborted", abortedStatus.Finish);
            Assert.True(blocking.CancellationObserved);
            Assert.Equal(committedMafSnapshot, await File.ReadAllTextAsync(mafSessionPath, TestContext.Current.CancellationToken));

            await runtime.DisposeAsync();
            runtimeDisposed = true;

            string? observedPrompt = null;
            await using var restartedModelRuntime = new ClientModelRuntime { SkipRealProcess = true };
            var restartedRuntime = new MafAgentRuntime(
                control,
                restartedModelRuntime,
                new StubModelSync(),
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
                    "Continue with the current task and verify the project state.",
                    "beacon-local/test-model",
                    CancellationToken.None);
                var resumedStatus = await WaitForTurnAsync(restartedRuntime, sessionId, TimeSpan.FromSeconds(15));

                Assert.Equal("stop", resumedStatus.Finish);
                Assert.NotNull(observedPrompt);
                Assert.Contains("previous ProjectBeacon turn ended before its MAF session state was committed",
                    observedPrompt, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("## Interrupted previous request", observedPrompt, StringComparison.Ordinal);
                Assert.Contains("Inspect the private configuration and update the project safely.",
                    observedPrompt, StringComparison.Ordinal);
                Assert.Contains("## Durable tool journal summary from interrupted turn",
                    observedPrompt, StringComparison.Ordinal);
                Assert.Contains("read_file", observedPrompt, StringComparison.Ordinal);
                Assert.Contains("returned without an execution error", observedPrompt, StringComparison.Ordinal);
                Assert.DoesNotContain("private/config.json", observedPrompt, StringComparison.Ordinal);
                Assert.DoesNotContain("PRIVATE_MCP_RESULT_DO_NOT_REPLAY", observedPrompt, StringComparison.Ordinal);
                Assert.DoesNotContain("private-file-contents", observedPrompt, StringComparison.Ordinal);
                Assert.EndsWith("Continue with the current task and verify the project state.",
                    observedPrompt, StringComparison.Ordinal);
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

    [Fact]
    public async Task ContextOverflowRejectionRetriesOnceWithForcedCompactionAndRecordsTelemetry()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-overflow-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var provider = new OverflowThenTextProvider();
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            providerFactory: (_, _, _) => provider);

        try
        {
            var sessionId = await runtime.CreateSessionAsync("MAF overflow retry", CancellationToken.None);
            await runtime.SendPromptAsync(
                sessionId,
                "Finish the task even if the first request is rejected.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, null, null) { ContextLimit = 4096 });

            var status = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15));

            Assert.Equal("stop", status.Finish);
            Assert.Equal(2, provider.RequestCount);
            var telemetry = await runtime.ReadHarnessEventsAsync(sessionId, CancellationToken.None);
            Assert.Contains(telemetry, entry => entry.Kind == "context-overflow-retry");
            // TZ §9.4: wire-level compaction and overflow retries stay visible in the journal.
            Assert.Contains(telemetry, entry => entry.Kind == "request-context-guard");
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task ContextOverflowAfterEmittedContentDoesNotRetryTheTurn()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-overflow-emitted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        Func<WorkstationSettings> loadSettings = () => settings;
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var provider = new EmitThenOverflowProvider();
        var runtime = new MafAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            loadSettings,
            providerFactory: (_, _, _) => provider);

        try
        {
            var sessionId = await runtime.CreateSessionAsync("MAF overflow after emission", CancellationToken.None);
            await runtime.SendPromptAsync(
                sessionId,
                "Stream some output and then reject the request.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, null, null) { ContextLimit = 4096 });

            var status = await WaitForTurnAsync(runtime, sessionId, TimeSpan.FromSeconds(15));

            Assert.Equal("error", status.Finish);
            Assert.Equal(1, provider.RequestCount);
        }
        finally
        {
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

    private sealed class RecoveryMcpToolClient : IMcpToolClient
    {
        public int CallCount { get; private set; }
        public string? LastPath { get; private set; }

        public JsonArray OpenAiTools => new()
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Read a project file.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string" }
                        }
                    }
                }
            }
        };

        public Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal("read_file", name);
            CallCount++;
            LastPath = arguments["path"]?.GetValue<string>();
            return Task.FromResult(new McpToolResult(false, "PRIVATE_MCP_RESULT_DO_NOT_REPLAY: private-file-contents"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ToolThenBlockingProvider : IChatProvider
    {
        private int _requestCount;

        public TaskCompletionSource BlockedAfterTool { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CancellationObserved { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var number = Interlocked.Increment(ref _requestCount);
            if (number == 1)
            {
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "maf-recovery-tool-call",
                    ToolName: "beacon_execute_tool_batch",
                    ToolArguments: """{"calls":[{"name":"read_file","arguments":{"path":"private/config.json"}}]}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            Assert.Contains(request.Messages, message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["content"]?.GetValue<string>()?.Contains(
                    "PRIVATE_MCP_RESULT_DO_NOT_REPLAY", StringComparison.Ordinal) == true);
            BlockedAfterTool.TrySetResult();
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

    private sealed class UsageOnlyProvider : IChatProvider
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
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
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

    private sealed class OverflowThenTextProvider : IChatProvider
    {
        public int RequestCount { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestCount++;
            if (RequestCount == 1)
            {
                await Task.CompletedTask;
                throw new ChatProviderException(
                    "context_length_exceeded: maximum context length exceeded",
                    400,
                    retryable: false);
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Completed after forced compaction.");
            await Task.Yield();
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class EmitThenOverflowProvider : IChatProvider
    {
        public int RequestCount { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestCount++;
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Partial output before the rejection.");
            await Task.Yield();
            throw new ChatProviderException(
                "context_length_exceeded: maximum context length exceeded",
                400,
                retryable: false);
        }
    }

    private sealed class InterleavedContentProvider : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "First text.");
            yield return new ChatProviderEvent(ChatProviderEventKind.ReasoningDelta, Text: "Reasoning note.");
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Second text.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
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

    private sealed class CancelFirstModelTaskSync : IDaemonModelSync
    {
        private readonly IDaemonModelSync _fallback = new StubModelSync();
        private int _taskCount;

        public TaskCompletionSource FirstTaskStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunModelTaskAsync(ModelResidencyPolicy residency, ModelWorkPriority priority, Func<IModelTaskLease, Task> action, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _taskCount) == 1)
                return WaitForCancellationAsync(ct);
            return _fallback.RunModelTaskAsync(residency, priority, action, ct);
        }

        private async Task WaitForCancellationAsync(CancellationToken ct)
        {
            FirstTaskStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => _fallback.SyncAsync(settings, ct);
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => _fallback.RunLockedAsync(action, ct);
        public Task ReloadAsync(CancellationToken ct) => _fallback.ReloadAsync(ct);
        public Task UnloadAsync(CancellationToken ct) => _fallback.UnloadAsync(ct);
        public Task SyncNowAsync(CancellationToken ct) => _fallback.SyncNowAsync(ct);
        public void Release() => _fallback.Release();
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
    private static async Task<string> WaitForMetricsLogAsync(
        ConcurrentQueue<string> diagnosticLogs,
        Func<string, bool> predicate,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var matches = diagnosticLogs.Where(predicate).ToArray();
            if (matches.Length > 0)
                return Assert.Single(matches);

            await Task.Delay(25, cancellationToken);
        }

        throw new TimeoutException("The runtime did not emit its metrics log after completing the turn.");
    }

}
