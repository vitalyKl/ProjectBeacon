namespace ProjectBeacon.Cli.Tests;

using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Application.Runtime;
using Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class RunPipelineSessionDispatchTests
{
    [Theory]
    [InlineData("Planner", false, false, "medium", null)]
    [InlineData("Actor", false, false, "medium", null)]
    [InlineData("Review", false, false, "medium", null)]
    [InlineData("Planner", true, false, "medium", null)]
    [InlineData("Actor", true, false, "medium", null)]
    [InlineData("Review", true, false, "medium", null)]
    [InlineData("Planner", false, true, "medium", null)]
    [InlineData("Actor", false, true, "medium", null)]
    [InlineData("Review", false, true, "medium", null)]
    [InlineData("Planner", true, true, "medium", null)]
    [InlineData("Actor", true, true, "medium", null)]
    [InlineData("Review", true, true, "medium", null)]
    [InlineData("Actor", false, false, "low", "low")]
    [InlineData("Actor", false, false, "high", "high")]
    [InlineData("Actor", false, true, "xhigh", "xhigh")]
    [InlineData("Actor", false, false, "low-medium", null)]
    [InlineData("Actor", false, false, "unsupported-level", null)]
    [InlineData("Actor", false, false, null, null)]
    public async Task RunPipelineSession_ExecutesSelectedRuntime_WithScopedHarnessAuthorization(
        string role, bool timeoutFirstProgress, bool useMaf, string? reasoningEffort, string? expectedReasoningEffort)
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-pipeline-dispatch-" + Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(temp, "project");
        var sessionId = Guid.NewGuid();
        var subtaskId = string.Equals(role, "Actor", StringComparison.Ordinal)
            ? Guid.NewGuid()
            : (Guid?)null;
        Directory.CreateDirectory(projectRoot);

        try
        {
            await InitializeGitRepositoryAsync(projectRoot, TestContext.Current.CancellationToken);
            var projectId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var commandId = Guid.NewGuid();
            const int generation = 3;
            AgentHarnessAuthorization? capturedAuthorization = null;
            string? requestedModel = null;
            string? requestedReasoningEffort = null;
            var tokenHandler = new HarnessTokenHandler(
                projectId, commandId, generation, failFirstProgress: true, timeoutFirstProgress: timeoutFirstProgress);
            using var http = new HttpClient(tokenHandler) { BaseAddress = new Uri("http://localhost/") };
            await using var modelRuntime = new ClientModelRuntime
            {
                SkipRealProcess = true,
            };
            var settings = new WorkstationSettings
            {
                AgentDataDir = Path.Combine(temp, "native-data"),
                ModelRuntimePort = 8080,
                CommandPolicy = "off",
                WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
                WorkspaceModeConfigured = true
            };
            Func<WorkstationSettings> settingsLoader = () => settings;
            var deps = new DaemonDependencies(
                http,
                modelRuntime,
                settingsLoader,
                runtimeFactory: modelSync => useMaf
                    ? new MafAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        msg => { },
                        providerFactory: (_, _, _) => new StubProvider(
                            model => requestedModel = model,
                            setReasoningEffort: effort => requestedReasoningEffort = effort),
                        mcpClientFactory: (authorization, _) =>
                        {
                            capturedAuthorization = authorization;
                            return Task.FromResult<IMcpToolClient>(new StubMcpToolClient());
                        })
                    : new NativeAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        providerFactory: (_, _, _) => new StubProvider(
                            model => requestedModel = model,
                            setReasoningEffort: effort => requestedReasoningEffort = effort),
                        mcpClientFactory: (authorization, _) =>
                        {
                            capturedAuthorization = authorization;
                            return Task.FromResult<IMcpToolClient>(new StubMcpToolClient());
                        }));
            var state = new DaemonRuntimeState("http://localhost", null);
            var timing = new DaemonTiming
            {
                ChatPollInterval = TimeSpan.FromMilliseconds(1),
                ChatMaxDuration = TimeSpan.FromSeconds(5)
            };
            await using var services = DaemonServices.Build(deps, timing, state);
            var executor = services.GetRequiredService<IDaemonCommandExecutor>();

            var payload = JsonSerializer.Serialize(new
            {
                projectId,
                taskId,
                sessionId,
                role,
                subtaskId,
                runtime = useMaf ? "maf" : "native",
                reportsDiff = false,
                title = useMaf ? "MAF pipeline dispatch test" : "Native pipeline dispatch test",
                prompt = "Respond with the completion marker.",
                model = "beacon-local/test-model",
                contextLimit = 4096,
                reasoningEffort
            });

            var (ok, resultJson, error) = await executor.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Id = commandId,
                Kind = WorkstationCommandKind.RunPipelineSession,
                Generation = generation,
                LocalRoot = projectRoot,
                PayloadJson = payload
            }, TestContext.Current.CancellationToken);

            Assert.True(ok, error);
            Assert.Equal(1, tokenHandler.FailedProgressRequests);
            Assert.True(tokenHandler.ProgressRequests >= 1);
            using var result = JsonDocument.Parse(resultJson!);
            Assert.Equal(sessionId, result.RootElement.GetProperty("pipelineSessionId").GetGuid());
            var externalSessionId = result.RootElement.GetProperty("externalSessionId").GetString();
            Assert.True(Guid.TryParseExact(externalSessionId, "N", out _));
            Assert.Equal("stop", result.RootElement.GetProperty("finish").GetString());

            Assert.Equal("test-model", requestedModel);
            Assert.Equal(expectedReasoningEffort, requestedReasoningEffort);
            Assert.NotNull(capturedAuthorization);
            Assert.Equal(projectId, capturedAuthorization!.ProjectId);
            Assert.Equal(taskId, capturedAuthorization.TaskId);
            Assert.Equal(commandId, capturedAuthorization.CommandId);
            Assert.Equal(generation, capturedAuthorization.Generation);
            var worktreePath = Path.GetFullPath(capturedAuthorization.WorkingDirectory);
            Assert.NotEqual(Path.GetFullPath(projectRoot), worktreePath);
            Assert.Equal(Path.GetFullPath(projectRoot), Path.GetFullPath(capturedAuthorization.ProjectRoot!));
            var worktreeParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ProjectBeacon", "agent-worktrees"))
                + Path.DirectorySeparatorChar;
            Assert.StartsWith(worktreeParent, worktreePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            // The built-in Beacon MCP child must use exactly the same isolated root as the agent.
            var mcpStart = McpStdioClient.CreateStartInfo(worktreePath, capturedAuthorization);
            Assert.Equal(worktreePath, Path.GetFullPath(mcpStart.WorkingDirectory));
            var mcpArguments = mcpStart.ArgumentList.ToArray();
            Assert.True(mcpArguments.Length >= 3);
            Assert.Equal("mcp", mcpArguments[^3]);
            Assert.Equal("--root", mcpArguments[^2]);
            Assert.Equal(worktreePath, Path.GetFullPath(mcpArguments[^1]));
            Assert.Equal(role, mcpStart.Environment["BEACON_PIPELINE_ROLE"]);

            Assert.True(capturedAuthorization.IsolatedWorkspace);
            Assert.Equal("test-short-lived-token", capturedAuthorization.ApiToken);
            Assert.Equal(role, capturedAuthorization.PipelineRole);
            Assert.Equal(subtaskId, capturedAuthorization.SubtaskId);
            Assert.Empty(capturedAuthorization.AllowedMcpTools!);
            Assert.True(capturedAuthorization.ExpiresAt > DateTime.UtcNow);
            Assert.Equal(generation, tokenHandler.RequestedGeneration);
            Assert.True(tokenHandler.ProgressRequests > 0, "The pipeline must report progress through the command API.");
        }
        finally
        {
            await RemovePreservedWorktreesAsync(projectRoot, sessionId);
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task RunPipelineSession_RejectsMafPinWhenNativeRuntimeIsActiveBeforeIssuingToken()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-pipeline-runtime-pin-" + Guid.NewGuid().ToString("N"));
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        const int generation = 1;

        var tokenHandler = new HarnessTokenHandler(projectId, commandId, generation);
        using var http = new HttpClient(tokenHandler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, "native-data"),
            ModelRuntimePort = 8080,
            WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
            WorkspaceModeConfigured = true
        };
        Func<WorkstationSettings> settingsLoader = () => settings;
        var deps = new DaemonDependencies(
            http,
            modelRuntime,
            settingsLoader,
            runtimeFactory: modelSync => new NativeAgentRuntime(
                http,
                modelRuntime,
                modelSync,
                settingsLoader,
                providerFactory: (_, _, _) => new StubProvider(_ => { }),
                mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new StubMcpToolClient())));
        var state = new DaemonRuntimeState("http://localhost", null);
        var timing = new DaemonTiming
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatMaxDuration = TimeSpan.FromSeconds(5)
        };

        try
        {
            await using var services = DaemonServices.Build(deps, timing, state);
            var executor = services.GetRequiredService<IDaemonCommandExecutor>();
            var payload = JsonSerializer.Serialize(new
            {
                projectId,
                taskId,
                sessionId,
                role = "Planner",
                runtime = "maf",
                title = "Stale MAF pipeline command",
                prompt = "This command must not run on Native.",
                model = "beacon-local/test-model"
            });

            var (ok, resultJson, error) = await executor.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Id = commandId,
                Kind = WorkstationCommandKind.RunPipelineSession,
                Generation = generation,
                LocalRoot = temp,
                PayloadJson = payload
            }, TestContext.Current.CancellationToken);

            Assert.False(ok);
            Assert.Null(resultJson);
            Assert.Contains("pinned to 'maf'", error, StringComparison.OrdinalIgnoreCase);
            Assert.Null(tokenHandler.RequestedGeneration);
            Assert.Equal(0, tokenHandler.ProgressRequests);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task ChatPrompt_DispatchesToMafWithScopedHarnessAuthorization()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-chat-maf-dispatch-" + Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(temp, "project");
        var chatSessionId = Guid.NewGuid();
        Directory.CreateDirectory(projectRoot);

        try
        {
            await InitializeGitRepositoryAsync(projectRoot, TestContext.Current.CancellationToken);
            var projectId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var commandId = Guid.NewGuid();
            const int generation = 7;
            var tokenHandler = new HarnessTokenHandler(projectId, commandId, generation, taskId: taskId);
            using var http = new HttpClient(tokenHandler) { BaseAddress = new Uri("http://localhost/") };
            await using var modelRuntime = new ClientModelRuntime
            {
                SkipRealProcess = true,
            };
            var settings = new WorkstationSettings
            {
                AgentDataDir = Path.Combine(temp, "maf-data"),
                ModelRuntimePort = 8080,
                CommandPolicy = "off",
                WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
                WorkspaceModeConfigured = true
            };
            Func<WorkstationSettings> settingsLoader = () => settings;
            var outputLimitProvider = new OutputLimitThenCompletionProvider();
            AgentHarnessAuthorization? capturedAuthorization = null;
            MafAgentRuntime? runtime = null;
            var deps = new DaemonDependencies(
                http,
                modelRuntime,
                settingsLoader,
                runtimeFactory: modelSync =>
                {
                    runtime = new MafAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        providerFactory: (_, _, _) => outputLimitProvider,
                        mcpClientFactory: (authorization, _) =>
                        {
                            capturedAuthorization = authorization;
                            return Task.FromResult<IMcpToolClient>(new StubMcpToolClient());
                        });
                    return runtime;
                });
            var state = new DaemonRuntimeState("http://localhost", null);
            var timing = new DaemonTiming
            {
                ChatPollInterval = TimeSpan.FromMilliseconds(1),
                ChatIdleTimeout = TimeSpan.FromSeconds(5),
                ChatMaxDuration = TimeSpan.FromSeconds(5)
            };
            await using var services = DaemonServices.Build(deps, timing, state);
            var executor = services.GetRequiredService<IDaemonCommandExecutor>();
            var externalSessionId = await runtime!.CreateSessionAsync(
                "MAF chat dispatch test", TestContext.Current.CancellationToken);
            var payload = JsonSerializer.Serialize(new
            {
                chatSessionId,
                externalSessionId,
                projectId,
                taskId,
                text = "Respond with the completion marker.",
                model = "beacon-local/qwen4-35b-a3b",
                contextLimit = 4096,
                reasoningEffort = "medium"
            });

            var (ok, resultJson, error) = await executor.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Id = commandId,
                Kind = WorkstationCommandKind.ChatPrompt,
                Generation = generation,
                LocalRoot = projectRoot,
                PayloadJson = payload
            }, TestContext.Current.CancellationToken);

            Assert.True(ok, error);
            Assert.NotNull(resultJson);
            Assert.NotNull(capturedAuthorization);
            Assert.Equal(projectId, capturedAuthorization!.ProjectId);
            Assert.Equal(taskId, capturedAuthorization.TaskId);
            Assert.Equal(commandId, capturedAuthorization.CommandId);
            Assert.Equal(generation, capturedAuthorization.Generation);
            Assert.True(capturedAuthorization.IsolatedWorkspace);
            Assert.Equal(Path.GetFullPath(projectRoot), Path.GetFullPath(capturedAuthorization.ProjectRoot!));
            Assert.NotEqual(Path.GetFullPath(projectRoot), Path.GetFullPath(capturedAuthorization.WorkingDirectory));
            Assert.Equal("test-short-lived-token", capturedAuthorization.ApiToken);
            Assert.True(tokenHandler.ProgressRequests > 0);
            Assert.Equal(2, outputLimitProvider.Requests);
            Assert.True(outputLimitProvider.ContinuationPromptSeen,
                "The second MAF request must contain the bounded output-continuation prompt.");
            Assert.True(
                string.Equals("high", outputLimitProvider.ReceivedReasoningEffort, StringComparison.Ordinal),
                "Qwen4 does not accept medium reasoning effort through the local chat template.");

            var transcriptPath = Path.Combine(temp, "sessions", externalSessionId + ".json");
            var mafSessionPath = transcriptPath + ".maf-session.json";
            Assert.True(File.Exists(mafSessionPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(mafSessionPath));
            }

            // Abort must clean the temporary command-run directory shared with Native tools.
            var commandSessionDirectory = NativeCommandRunner.SessionHomePath(externalSessionId);
            Directory.CreateDirectory(commandSessionDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(commandSessionDirectory, "cleanup-sentinel.txt"),
                "temporary command-session artifact",
                TestContext.Current.CancellationToken);

            await runtime!.AbortAsync(externalSessionId, TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(commandSessionDirectory));
        }
        finally
        {
            await RemovePreservedWorktreesAsync(projectRoot, chatSessionId);
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task RunPipelineSession_ReturnsFailureWhenNativeTurnWasAborted()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-pipeline-aborted-" + Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(temp, "project");
        var sessionId = Guid.NewGuid();
        Directory.CreateDirectory(projectRoot);

        try
        {
            await InitializeGitRepositoryAsync(projectRoot, TestContext.Current.CancellationToken);
            var projectId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var commandId = Guid.NewGuid();
            const int generation = 1;
            var tokenHandler = new HarnessTokenHandler(projectId, commandId, generation);
            using var http = new HttpClient(tokenHandler) { BaseAddress = new Uri("http://localhost/") };
            await using var modelRuntime = new ClientModelRuntime
            {
                SkipRealProcess = true,
            };
            var settings = new WorkstationSettings
            {
                AgentDataDir = Path.Combine(temp, "native-data"),
                ModelRuntimePort = 8080,
                WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
                WorkspaceModeConfigured = true
            };
            Func<WorkstationSettings> settingsLoader = () => settings;
            var deps = new DaemonDependencies(
                http,
                modelRuntime,
                settingsLoader,
                runtimeFactory: modelSync => new NativeAgentRuntime(
                    http,
                    modelRuntime,
                    modelSync,
                    settingsLoader,
                    providerFactory: (_, _, _) => new StubProvider(_ => { }, "aborted"),
                    mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new StubMcpToolClient())));
            var state = new DaemonRuntimeState("http://localhost", null);
            var timing = new DaemonTiming
            {
                ChatPollInterval = TimeSpan.FromMilliseconds(1),
                ChatMaxDuration = TimeSpan.FromSeconds(5)
            };
            await using var services = DaemonServices.Build(deps, timing, state);
            var executor = services.GetRequiredService<IDaemonCommandExecutor>();
            var payload = JsonSerializer.Serialize(new
            {
                projectId,
                taskId,
                sessionId,
                role = "Planner",
                runtime = "native",
                title = "Aborted pipeline dispatch test",
                prompt = "Start and abort.",
                model = "beacon-local/test-model"
            });

            var (ok, resultJson, error) = await executor.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Id = commandId,
                Kind = WorkstationCommandKind.RunPipelineSession,
                Generation = generation,
                LocalRoot = projectRoot,
                PayloadJson = payload
            }, TestContext.Current.CancellationToken);

            Assert.False(ok);
            Assert.Null(resultJson);
            Assert.Contains("aborted", error!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await RemovePreservedWorktreesAsync(projectRoot, sessionId);
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPipelineSession_AbortsSelectedRuntimeWhenProgressAuthorizationIsRevoked(bool useMaf)
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-pipeline-progress-revoked-" + Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(temp, "project");
        var sessionId = Guid.NewGuid();
        Directory.CreateDirectory(projectRoot);

        try
        {
            await InitializeGitRepositoryAsync(projectRoot, TestContext.Current.CancellationToken);
            var projectId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var commandId = Guid.NewGuid();
            const int generation = 1;
            var provider = new BlockingProvider();
            var tokenHandler = new HarnessTokenHandler(
                projectId, commandId, generation, rejectProgress: true,
                beforeRejectProgressAsync: provider.WaitUntilStartedAsync);
            using var http = new HttpClient(tokenHandler) { BaseAddress = new Uri("http://localhost/") };
            await using var modelRuntime = new ClientModelRuntime
            {
                SkipRealProcess = true,
            };
            var settings = new WorkstationSettings
            {
                AgentDataDir = Path.Combine(temp, "native-data"),
                ModelRuntimePort = 8080,
                WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
                WorkspaceModeConfigured = true
            };
            Func<WorkstationSettings> settingsLoader = () => settings;
            var deps = new DaemonDependencies(
                http,
                modelRuntime,
                settingsLoader,
                runtimeFactory: modelSync => useMaf
                    ? new MafAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        providerFactory: (_, _, _) => provider,
                        mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new StubMcpToolClient()))
                    : new NativeAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        providerFactory: (_, _, _) => provider,
                        mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new StubMcpToolClient())));
            var state = new DaemonRuntimeState("http://localhost", null);
            var timing = new DaemonTiming
            {
                ChatPollInterval = TimeSpan.FromMilliseconds(1),
                ChatMaxDuration = TimeSpan.FromSeconds(5)
            };
            await using var services = DaemonServices.Build(deps, timing, state);
            var executor = services.GetRequiredService<IDaemonCommandExecutor>();
            var payload = JsonSerializer.Serialize(new
            {
                projectId,
                taskId,
                sessionId,
                role = "Planner",
                runtime = useMaf ? "maf" : "native",
                title = useMaf ? "MAF progress revocation test" : "Native progress revocation test",
                prompt = "Keep working until the command is cancelled.",
                model = "beacon-local/test-model"
            });

            var (ok, resultJson, error) = await executor.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Id = commandId,
                Kind = WorkstationCommandKind.RunPipelineSession,
                Generation = generation,
                LocalRoot = projectRoot,
                PayloadJson = payload
            }, TestContext.Current.CancellationToken);

            Assert.False(ok);
            Assert.Null(resultJson);
            Assert.Contains("server no longer accepts progress", error!, StringComparison.OrdinalIgnoreCase);
            Assert.True(tokenHandler.ProgressRequests >= 1,
                "The initial progress request must be rejected; the terminal best-effort report may also be rejected.");
            // Cancellation propagates through the runtime, chat client and provider token
            // registrations. Under parallel CI load the callback can be scheduled after
            // ExecuteAsync returns, so await the explicit provider signal with a bounded timeout.
            await provider.CancellationObserved.WaitAsync(
                TimeSpan.FromSeconds(15),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            await RemovePreservedWorktreesAsync(projectRoot, sessionId);
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPipelineSession_ContinuesAndAppliesWorktreeWhenProgressFailsAfterActorReportedDone(bool useMaf)
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-pipeline-done-after-error-" + Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(temp, "project");
        var pipelineSessionId = Guid.NewGuid();
        Directory.CreateDirectory(projectRoot);

        try
        {
            await InitializeGitRepositoryAsync(projectRoot, TestContext.Current.CancellationToken);
            var projectId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var subtaskId = Guid.NewGuid();
            var commandId = Guid.NewGuid();
            const int generation = 2;
            var tokenHandler = new DoneAfterReportTokenHandler(projectId, taskId, subtaskId, commandId, generation);
            using var http = new HttpClient(tokenHandler) { BaseAddress = new Uri("http://localhost/") };
            await using var modelRuntime = new ClientModelRuntime
            {
                SkipRealProcess = true,
            };
            var settings = new WorkstationSettings
            {
                AgentDataDir = Path.Combine(temp, "native-data"),
                ModelRuntimePort = 8080,
                CommandPolicy = "off",
                WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
                WorkspaceModeConfigured = true
            };
            Func<WorkstationSettings> settingsLoader = () => settings;
            var deps = new DaemonDependencies(
                http,
                modelRuntime,
                settingsLoader,
                runtimeFactory: modelSync => useMaf
                    ? new MafAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        providerFactory: (_, _, _) => new MafActorReportProvider(),
                        mcpClientFactory: (authorization, _) => Task.FromResult<IMcpToolClient>(
                            new ReportAndEditMcpToolClient(authorization.WorkingDirectory, tokenHandler.MarkSubtaskReported)))
                    : new NativeAgentRuntime(
                        http,
                        modelRuntime,
                        modelSync,
                        settingsLoader,
                        providerFactory: (_, _, _) => new ActorReportProvider(),
                        mcpClientFactory: (authorization, _) => Task.FromResult<IMcpToolClient>(
                            new ReportAndEditMcpToolClient(authorization.WorkingDirectory, tokenHandler.MarkSubtaskReported))));
            var state = new DaemonRuntimeState("http://localhost", null);
            var timing = new DaemonTiming
            {
                ChatPollInterval = TimeSpan.FromMilliseconds(1),
                ChatMaxDuration = TimeSpan.FromSeconds(5)
            };
            await using var services = DaemonServices.Build(deps, timing, state);
            var executor = services.GetRequiredService<IDaemonCommandExecutor>();

            var payload = JsonSerializer.Serialize(new
            {
                projectId,
                taskId,
                sessionId = pipelineSessionId,
                subtaskId,
                role = "Actor",
                runtime = useMaf ? "maf" : "native",
                title = useMaf ? "MAF Actor tool batch resilience test" : "Native Actor progress transport resilience test",
                prompt = "Make the assigned change and report it.",
                model = "beacon-local/test-model",
                reportsDiff = true
            });

            var (ok, resultJson, error) = await executor.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Id = commandId,
                Kind = WorkstationCommandKind.RunPipelineSession,
                Generation = generation,
                LocalRoot = projectRoot,
                PayloadJson = payload
            }, TestContext.Current.CancellationToken);

            Assert.True(ok, error);
            Assert.True(tokenHandler.SubtaskReported);
            Assert.True(tokenHandler.ProgressFailureObserved);
            Assert.Equal("actor change\n", await File.ReadAllTextAsync(Path.Combine(projectRoot, "actor-output.txt"), TestContext.Current.CancellationToken));
            using var result = JsonDocument.Parse(resultJson!);
            Assert.True(result.RootElement.GetProperty("serverReportedDone").GetBoolean());
            Assert.False(result.RootElement.TryGetProperty("recoveredAfterTurnError", out _));
            Assert.Equal($"diff/{subtaskId:N}", result.RootElement.GetProperty("diffRef").GetString());
            Assert.True(tokenHandler.WorkspaceDiffStored);
        }
        finally
        {
            await RemovePreservedWorktreesAsync(projectRoot, pipelineSessionId);
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task InitializeGitRepositoryAsync(string projectRoot, CancellationToken ct)
    {
        await GitAsync(projectRoot, ct, "init", "-b", "main");
        await GitAsync(projectRoot, ct, "config", "core.autocrlf", "false");
        await GitAsync(projectRoot, ct, "config", "user.name", "ProjectBeacon Tests");
        await GitAsync(projectRoot, ct, "config", "user.email", "tests@projectbeacon.local");
        await GitAsync(projectRoot, ct, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "README.md"), "pipeline fixture\n", ct);
        await GitAsync(projectRoot, ct, "add", "README.md");
        await GitAsync(projectRoot, ct, "commit", "-m", "initialize pipeline fixture");
    }

    private static async Task RemovePreservedWorktreesAsync(string projectRoot, Guid sessionId)
    {
        var parent = Path.Combine(Path.GetTempPath(), "ProjectBeacon", "agent-worktrees");
        if (!Directory.Exists(parent))
            return;

        foreach (var worktree in Directory.EnumerateDirectories(parent, sessionId.ToString("N") + "-*"))
        {
            try { await GitAsync(projectRoot, CancellationToken.None, "worktree", "remove", "--force", worktree); }
            catch { }
            try { if (Directory.Exists(worktree)) Directory.Delete(worktree, recursive: true); } catch { }
        }

        try { await GitAsync(projectRoot, CancellationToken.None, "worktree", "prune"); } catch { }
    }

    private static async Task GitAsync(string directory, CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start git for the pipeline fixture.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            var timedOutOutput = await stdout;
            var timedOutError = await stderr;
            throw new TimeoutException(
                $"git {string.Join(' ', arguments)} exceeded the 30-second test command timeout: {timedOutError}{timedOutOutput}");
        }

        var output = await stdout;
        var error = await stderr;
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}{output}");
    }

    private sealed class DoneAfterReportTokenHandler(
        Guid projectId, Guid taskId, Guid subtaskId, Guid commandId, int generation) : HttpMessageHandler
    {
        private int _reported;
        private int _failNextProgress;
        private int _progressFailureObserved;
        public bool SubtaskReported => Volatile.Read(ref _reported) == 1;
        public bool ProgressFailureObserved => Volatile.Read(ref _progressFailureObserved) == 1;
        public bool WorkspaceDiffStored { get; private set; }

        public void MarkSubtaskReported()
        {
            Interlocked.Exchange(ref _reported, 1);
            Interlocked.Exchange(ref _failNextProgress, 1);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath.TrimEnd('/');
            if (request.Method == HttpMethod.Get
                && path == "/v1/devices/me/llamaswap-config")
            {
                var config = JsonSerializer.Serialize(new
                {
                    port = 8080,
                    models = new[]
                    {
                        new
                        {
                            name = "test-model",
                            launchCommand = "llama-server -m test-model.gguf",
                            contextSize = 8192,
                            ttl = 0,
                            extraFlags = Array.Empty<string>(),
                            concurrent = true,
                            engine = "llama.cpp",
                            runtimeKey = "test-model"
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(config, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Post && path == $"/v1/commands/{commandId:D}/harness-token")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (body.RootElement.GetProperty("generation").GetInt32() != generation)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        token = "test-short-lived-token",
                        projectId,
                        commandId,
                        generation,
                        expiresAt = DateTime.UtcNow.AddMinutes(2),
                        allowedMcpTools = new[] { "subtask_report_result" }
                    }), System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Get && path == $"/v1/tasks/{taskId:D}/pipeline")
            {
                var state = SubtaskReported ? "Done" : "InProgress";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        subtasks = new[] { new { id = subtaskId, status = state } }
                    }), System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (request.Method == HttpMethod.Post && path is not null && path.EndsWith("/progress", StringComparison.OrdinalIgnoreCase))
            {
                if (SubtaskReported && Interlocked.Exchange(ref _failNextProgress, 0) == 1)
                {
                    Interlocked.Exchange(ref _progressFailureObserved, 1);
                    throw new HttpRequestException("simulated progress transport failure after Actor Done");
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.Method == HttpMethod.Post && path == $"/v1/tasks/{taskId:D}/workspace")
            {
                WorkspaceDiffStored = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class ActorReportProvider : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: "actor-report",
                ToolName: "subtask_report_result",
                ToolArguments: """{"summary":"The change is complete.","diffRef":""}""");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class MafActorReportProvider : IChatProvider
    {
        private int _requests;

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _requests) == 1)
            {
                var functionName = request.Tools
                    .Select(tool => tool?["function"]?["name"]?.GetValue<string>())
                    .FirstOrDefault(name => string.Equals(name, "beacon_execute_tool_batch", StringComparison.Ordinal));
                if (functionName is null)
                    throw new InvalidOperationException("MAF did not expose the Beacon batch function to the model provider.");

                var batchSchema = request.Tools
                    .First(tool => string.Equals(
                        tool?["function"]?["name"]?.GetValue<string>(),
                        "beacon_execute_tool_batch",
                        StringComparison.Ordinal));
                var names = batchSchema!["function"]?["parameters"]?["properties"]?["calls"]?["items"]?["properties"]?["name"]?["enum"] as JsonArray;
                if (names?.Any(name => string.Equals(name?.GetValue<string>(), "subtask_report_result", StringComparison.Ordinal)) != true)
                    throw new InvalidOperationException("MAF did not expose the scoped Actor result tool in its batch schema.");

                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "maf-actor-report",
                    ToolName: "beacon_execute_tool_batch",
                    ToolArguments: """{"calls":[{"name":"subtask_report_result","arguments":{"summary":"The change is complete.","diffRef":""}}]}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The Actor result is recorded.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 24, CompletionTokens: 8);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class ReportAndEditMcpToolClient(string workingDirectory, Action onReported) : IMcpToolClient
    {
        public JsonArray OpenAiTools { get; } =
        [
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "subtask_report_result",
                    ["description"] = "Report the Actor result.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["summary"] = new JsonObject { ["type"] = "string" },
                            ["diffRef"] = new JsonObject { ["type"] = "string" }
                        },
                        ["required"] = new JsonArray { JsonValue.Create("summary") }
                    }
                }
            }
        ];

        public async Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            if (!string.Equals(name, "subtask_report_result", StringComparison.Ordinal))
                return new McpToolResult(true, "unexpected tool");
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "actor-output.txt"), "actor change\n", ct);
            onReported();
            return new McpToolResult(false, "Subtask status: Done.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class HarnessTokenHandler(
        Guid projectId,
        Guid commandId,
        int generation,
        bool failFirstProgress = false,
        bool timeoutFirstProgress = false,
        bool rejectProgress = false,
        Func<CancellationToken, Task>? beforeRejectProgressAsync = null,
        Guid? taskId = null) : HttpMessageHandler
    {
        public int? RequestedGeneration { get; private set; }

        private int _progressRequests;
        private int _failedProgressRequests;
        private int _failFirstProgress = failFirstProgress ? 1 : 0;
        private readonly bool _timeoutFirstProgress = timeoutFirstProgress;
        private readonly bool _rejectProgress = rejectProgress;
        private readonly Func<CancellationToken, Task>? _beforeRejectProgressAsync = beforeRejectProgressAsync;
        public int ProgressRequests => Volatile.Read(ref _progressRequests);
        public int FailedProgressRequests => Volatile.Read(ref _failedProgressRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath.TrimEnd('/');
            if (request.Method == HttpMethod.Get
                && path == "/v1/devices/me/llamaswap-config")
            {
                // Pipeline executor now requires a fresh, explicit local-runtime catalog
                // before issuing a harness token. Model names below mirror this fixture's
                // queued command payloads.
                var config = JsonSerializer.Serialize(new
                {
                    port = 8080,
                    models = new[]
                    {
                        new
                        {
                            name = "test-model",
                            launchCommand = "llama-server -m test-model.gguf",
                            contextSize = 8192,
                            ttl = 0,
                            extraFlags = Array.Empty<string>(),
                            concurrent = true,
                            engine = "llama.cpp",
                            runtimeKey = "test-model"
                        },
                        new
                        {
                            name = "qwen4-35b-a3b",
                            launchCommand = "llama-server -m qwen4-35b-a3b.gguf",
                            contextSize = 8192,
                            ttl = 0,
                            extraFlags = Array.Empty<string>(),
                            concurrent = true,
                            engine = "llama.cpp",
                            runtimeKey = "qwen4-35b-a3b"
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(config, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            if (request.Method == HttpMethod.Post
                && path is not null
                && path.EndsWith("/progress", StringComparison.OrdinalIgnoreCase))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length < 2
                    || !Guid.TryParse(segments[^2], out var progressCommandId)
                    || progressCommandId != commandId)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                using var progress = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (progress.RootElement.GetProperty("generation").GetInt32() != generation)
                    return new HttpResponseMessage(HttpStatusCode.Conflict);

                if (_rejectProgress)
                {
                    if (_beforeRejectProgressAsync is not null)
                        await _beforeRejectProgressAsync(cancellationToken);
                    Interlocked.Increment(ref _progressRequests);
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                if (Interlocked.Exchange(ref _failFirstProgress, 0) == 1)
                {
                    Interlocked.Increment(ref _failedProgressRequests);
                    if (_timeoutFirstProgress)
                        throw new TaskCanceledException("simulated transient progress request timeout");
                    throw new HttpRequestException("simulated transient progress transport failure");
                }

                Interlocked.Increment(ref _progressRequests);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (path?.StartsWith("/v1/chat/sessions/", StringComparison.OrdinalIgnoreCase) == true)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}")
                };

            if (path != $"/v1/commands/{commandId:D}/harness-token")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            RequestedGeneration = body.RootElement.GetProperty("generation").GetInt32();
            if (RequestedGeneration != generation)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    token = "test-short-lived-token",
                    projectId,
                    commandId,
                    generation,
                    expiresAt = DateTime.UtcNow.AddMinutes(2),
                    taskId,
                    allowedMcpTools = Array.Empty<string>()
                }), System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class BlockingProvider : IChatProvider
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancellationObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task CancellationObserved => _cancellationObserved.Task;

        public Task WaitUntilStartedAsync(CancellationToken ct)
            => _started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            // Observe cancellation as soon as the provider receives its turn token. The
            // progress-revocation test can cancel immediately after this startup handshake,
            // before the iterator is resumed after its first yielded event.
            using var cancellationRegistration = ct.Register(
                () => _cancellationObserved.TrySetResult());
            _started.TrySetResult();
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Started.");

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private sealed class OutputLimitThenCompletionProvider : IChatProvider
    {
        private int _requests;
        private int _continuationPromptSeen;

        public int Requests => Volatile.Read(ref _requests);
        public bool ContinuationPromptSeen => Volatile.Read(ref _continuationPromptSeen) == 1;
        public string? ReceivedReasoningEffort { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var requestNumber = Interlocked.Increment(ref _requests);
            if (requestNumber == 1)
                ReceivedReasoningEffort = request.ReasoningEffort;
            if (requestNumber == 2
                && request.Messages.ToJsonString().Contains(
                    "Continue from the exact point where it ended",
                    StringComparison.OrdinalIgnoreCase))
                Volatile.Write(ref _continuationPromptSeen, 1);

            if (requestNumber == 1)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Partial response.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 10, CompletionTokens: 20);
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "max_tokens");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Continuation completed.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 18, CompletionTokens: 8);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class StubProvider(
        Action<string> setModel,
        string finishReason = "stop",
        Action<string?>? setReasoningEffort = null) : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            setModel(request.Model);
            setReasoningEffort?.Invoke(request.ReasoningEffort);
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Pipeline agent completed.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 12, CompletionTokens: 7);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: finishReason);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class StubMcpToolClient : IMcpToolClient
    {
        public JsonArray OpenAiTools { get; } = [];

        public Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct) =>
            Task.FromResult(new McpToolResult(false, "unused"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
