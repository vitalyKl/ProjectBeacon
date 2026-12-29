namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Domain.Common;

public sealed class NativeAgentRuntimeTests
{
    [Fact]
    public void RepositorySyncRequiresExclusiveToolBatchExecution()
    {
        Assert.True(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution("repo_sync"));
        Assert.False(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution("repo_status"));
        Assert.False(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution("run_command"));
    }

    [Fact]
    public void RunCommandAuthorization_RespectsProfileCommandFlag()
    {
        var authorization = new AgentHarnessAuthorization(
            "https://beacon.test", "token", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            1, Path.GetTempPath(), DateTime.UtcNow.AddMinutes(2), Guid.NewGuid(), "Actor",
            IsolatedWorkspace: true, CommandsEnabled: false);

        Assert.False(NativeAgentRuntime.IsRunCommandAuthorized(authorization));
        Assert.True(NativeAgentRuntime.IsRunCommandAuthorized(
            authorization with { CommandsEnabled = true }));
    }

    [Theory]
    [InlineData("once")]
    [InlineData("always")]
    public async Task NativeRuntimeWaitsForCommandApprovalBeforeRunningArgvAndResumesAfterReply(string decision)
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-command-approval-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new CommandApprovalProvider();
        var mcp = new StubMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control, modelRuntime, new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("terminal approval", CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral-token", Guid.NewGuid(), null, Guid.NewGuid(),
                1, project, DateTime.UtcNow.AddMinutes(2), ProjectRoot: project,
                IsolatedWorkspace: true, IsInteractiveChat: true);
            await runtime.SendPromptAsync(session, "Run the diagnostic.", "beacon-local/test-model",
                CancellationToken.None, new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            var capabilities = (IAgentRuntimeCapabilities)runtime;
            IReadOnlyList<AgentRuntimeForm> forms = [];
            for (var i = 0; i < 100 && forms.Count == 0; i++)
            {
                forms = await capabilities.ListPendingFormsAsync(session, CancellationToken.None);
                if (forms.Count == 0)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            var approval = Assert.Single(forms);
            Assert.Equal("Command approval requested", approval.Title);
            Assert.Equal(0, provider.FinalRequests);
            using (var form = JsonDocument.Parse(approval.FieldsJson))
            {
                var description = form.RootElement[0].GetProperty("description").GetString();
                Assert.Contains("dotnet", description, StringComparison.Ordinal);
                Assert.Contains("argv", description, StringComparison.Ordinal);
                Assert.Contains(Path.GetFullPath(project), description, StringComparison.Ordinal);
            }

            Assert.True(await capabilities.ReplyFormAsync(session, approval.Id,
                JsonSerializer.Serialize(new { decision }), CancellationToken.None));

            AgentTurnStatus? status = null;
            // Windows may need a longer cold-start path for the isolated dotnet CLI home.
            // The command itself is bounded to 60 seconds; wait for that result rather than
            // failing the approval/resume test after an arbitrary four-second window.
            for (var i = 0; i < 2500; i++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            Assert.True(status?.Ended,
                status?.Error ?? $"The approved command turn did not finish. Last tool result: {provider.LastToolResult}");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.FinalRequests);
            Assert.Empty(await capabilities.ListPendingFormsAsync(session, CancellationToken.None));
            Assert.Contains("\"exitCode\":0", provider.LastToolResult, StringComparison.Ordinal);
            var savedPrefixes = CommandExecutionPolicy.GetManuallyApprovedPrefixes(project);
            if (decision == "always")
                Assert.Contains("dotnet --version", savedPrefixes);
            else
                Assert.DoesNotContain("dotnet --version", savedPrefixes);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeAsksUserMidTurnAndResumesTheSameTurnAfterReply()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-ask-user-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new AskUserProvider();
        var mcp = new StubMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("ask user round trip", CancellationToken.None);
            var waitTransitions = new List<bool>();
            var remainingSeconds = 600;
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                project,
                DateTime.UtcNow.AddMinutes(2),
                ProjectRoot: project,
                IsolatedWorkspace: true,
                IsInteractiveChat: true);

            await runtime.SendPromptAsync(
                session,
                "Ask me which target to implement, then continue.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    HarnessAuthorization = authorization,
                    ChatTurnRemainingSecondsProvider = () => remainingSeconds,
                    ChatTurnUserWaitStateChanged = waiting => waitTransitions.Add(waiting)
                });

            var capabilities = (IAgentRuntimeCapabilities)runtime;
            IReadOnlyList<AgentRuntimeForm> forms = [];
            for (var attempt = 0; attempt < 250 && forms.Count == 0; attempt++)
            {
                forms = await capabilities.ListPendingFormsAsync(session, CancellationToken.None);
                if (forms.Count == 0)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            var question = Assert.Single(forms);
            Assert.Equal("The agent needs your input", question.Title);
            Assert.Equal("Which target should I implement first?", question.Metadata);
            Assert.Equal(0, provider.FinalRequests);
            Assert.Contains("about 600 seconds remain", provider.SystemInstructions[0], StringComparison.Ordinal);
            remainingSeconds = 45;
            Assert.True(await capabilities.ReplyFormAsync(
                session, question.Id, """{"target":"api"}""", CancellationToken.None));

            AgentTurnStatus? status = null;
            for (var attempt = 0; attempt < 1000; attempt++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The chat turn did not resume after ask_user.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.FinalRequests);
            Assert.Contains("\"target\":\"api\"", provider.LastToolResult, StringComparison.Ordinal);
            Assert.Empty(await capabilities.ListPendingFormsAsync(session, CancellationToken.None));
            Assert.Equal(new[] { true, false }, waitTransitions);
            Assert.Equal(2, provider.SystemInstructions.Count);
            Assert.Contains("about 45 seconds remain", provider.SystemInstructions[1], StringComparison.Ordinal);
            Assert.Contains("CHAT TURN DEADLINE", provider.SystemInstructions[1], StringComparison.Ordinal);
            Assert.DoesNotContain("about 600 seconds remain", provider.SystemInstructions[1], StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeSupportsSequentialAskUserQuestionsInOneTurn()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-ask-user-sequence-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new SequentialAskUserProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new StubMcpToolClient()));
        try
        {
            var session = await runtime.CreateSessionAsync("sequential ask user", CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral-token", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), 1, project, DateTime.UtcNow.AddMinutes(2),
                ProjectRoot: project, IsolatedWorkspace: true, IsInteractiveChat: true);
            await runtime.SendPromptAsync(
                session, "Ask two clarifying questions, then continue.", "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            var capabilities = (IAgentRuntimeCapabilities)runtime;
            var first = await WaitForSingleFormAsync(capabilities, session, 250);
            Assert.Equal("Which API contract should I preserve?", first.Metadata);
            Assert.True(await capabilities.ReplyFormAsync(
                session, first.Id, """{"contract":"v1"}""", CancellationToken.None));

            var second = await WaitForSingleFormAsync(capabilities, session, 250, first.Id);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal("Anything else I should know?", second.Metadata);
            using (var fields = JsonDocument.Parse(second.FieldsJson))
                Assert.Equal("textarea", Assert.Single(fields.RootElement.EnumerateArray()).GetProperty("type").GetString());
            Assert.True(await capabilities.ReplyFormAsync(
                session, second.Id, """{"answer":"Keep the error response shape unchanged."}""", CancellationToken.None));

            AgentTurnStatus? status = null;
            for (var attempt = 0; attempt < 1000; attempt++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The turn did not continue after sequential ask_user forms.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.FinalRequests);
            Assert.Contains("\"contract\":\"v1\"", provider.ToolResults[0], StringComparison.Ordinal);
            Assert.Contains("\"answer\":\"Keep the error response shape unchanged.\"", provider.ToolResults[1], StringComparison.Ordinal);
            Assert.Empty(await capabilities.ListPendingFormsAsync(session, CancellationToken.None));
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task NativeRuntimeCancellationRemovesPendingAskUserAndRejectsLateReply()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-ask-user-cancel-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new AskUserProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new StubMcpToolClient()));
        try
        {
            var session = await runtime.CreateSessionAsync("cancel ask user", CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral-token", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), 1, project, DateTime.UtcNow.AddMinutes(2),
                ProjectRoot: project, IsolatedWorkspace: true, IsInteractiveChat: true);
            await runtime.SendPromptAsync(
                session, "Ask a question and wait.", "beacon-local/test-model", CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            var capabilities = (IAgentRuntimeCapabilities)runtime;
            var question = await WaitForSingleFormAsync(capabilities, session, 250);
            Assert.Equal(0, provider.FinalRequests);

            await runtime.AbortAsync(session, CancellationToken.None);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status?.Ended);
            Assert.Equal("aborted", status!.Finish);
            Assert.Empty(await capabilities.ListPendingFormsAsync(session, CancellationToken.None));
            Assert.False(await capabilities.ReplyFormAsync(
                session, question.Id, """{"target":"api"}""", CancellationToken.None));
            Assert.Equal(0, provider.FinalRequests);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task<AgentRuntimeForm> WaitForSingleFormAsync(
        IAgentRuntimeCapabilities capabilities,
        string session,
        int attempts,
        string? excludedFormId = null)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var forms = await capabilities.ListPendingFormsAsync(session, CancellationToken.None);
            var expected = forms.Where(form => !string.Equals(
                form.Id, excludedFormId, StringComparison.Ordinal)).ToArray();
            if (expected.Length > 0)
                return Assert.Single(expected);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        throw new Xunit.Sdk.XunitException("The expected ask_user form was not registered.");
    }

    [Fact]
    public void TerminalApprovalIsRestrictedToInteractiveChatNotEvalOrPipeline()
    {
        AgentHarnessAuthorization Auth(string? role, Guid? taskId)
            => new("https://beacon.test", "token", Guid.NewGuid(), taskId, Guid.NewGuid(),
                1, Path.GetTempPath(), DateTime.UtcNow.AddMinutes(2),
                PipelineRole: role, IsInteractiveChat: role is null);
        Assert.True(NativeAgentRuntime.IsInteractiveChatAuthorization(Auth(null, null)));
        Assert.False(NativeAgentRuntime.IsInteractiveChatAuthorization(Auth("Eval", Guid.NewGuid())));
        Assert.False(NativeAgentRuntime.IsInteractiveChatAuthorization(Auth("Actor", Guid.NewGuid())));
        Assert.False(NativeAgentRuntime.IsInteractiveChatAuthorization(Auth("Planner", Guid.NewGuid())));
    }

    [Theory]
    [InlineData("Actor", "subtask_report_result", null, true)]
    [InlineData("Actor", "pipeline_fail_subtask", null, true)]
    [InlineData("Planner", "pipeline_start_review", null, true)]
    [InlineData("Review", "pipeline_approve", null, false)]
    [InlineData("Review", "task_review_verdict", "{\"verdict\":\"reopen_subtask\"}", true)]
    [InlineData("Review", "task_review_verdict", """{"verdict":"approve"}""", false)]
    [InlineData("Planner", "pipeline_start_actor", null, false)]
    public void OnlyRoleTerminalToolsCompleteTheTurn(string role, string tool, string? arguments, bool expected)
    {
        Assert.Equal(expected, NativeAgentRuntime.IsSuccessfulTerminalTool(role, tool, arguments));
    }

    [Fact]
    public void PipelinePlanFilterPreservesRoleReadsButDeniesDirectMutations()
    {
        var tools = new JsonArray(
            new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "read_file" } },
            new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "write_file" } },
            new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "apply_patch" } },
            new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "run_command" } },
            new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "task_pipeline_status" } });
        var filtered = NativeAgentRuntime.FilterDeniedTools(tools, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(filtered, "read_file"));
        Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(filtered, "task_pipeline_status"));
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(filtered, "write_file"));
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(filtered, "apply_patch"));
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(filtered, "run_command"));
        Assert.True(NativeAgentRuntime.IsPlanModeCommandExecutionBlocked("plan", "run_command"));
        Assert.True(NativeAgentRuntime.IsPlanModeCommandExecutionBlocked("plan", "service_start"));
        Assert.True(NativeAgentRuntime.IsPlanModeCommandExecutionBlocked("plan", "service_stop"));
    }

    [Fact]
    public void RepositorySyncToolIsExposedToIsolatedChatAndPipelineAgentsInActMode()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-repo-sync-tool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                root,
                DateTime.UtcNow.AddMinutes(2),
                Guid.NewGuid(),
                "Actor",
                ProjectRoot: root,
                IsolatedWorkspace: true,
                RepositoryBaseSynced: _ => { });
            var controls = new AgentPromptControls(null, "medium", null)
            {
                HarnessAuthorization = authorization
            };
            var catalog = new NativeAgentToolCatalog(() => new WorkstationSettings());

            var actTools = catalog.Build("build", controls, null).Tools;
            Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(actTools, "repo_status"));
            Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(actTools, "repo_sync"));

            var planTools = catalog.Build("plan", controls, null).Tools;
            Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(planTools, "repo_sync"));

            var noBaselineCallback = controls with
            {
                HarnessAuthorization = authorization with { RepositoryBaseSynced = null }
            };
            var noCallbackTools = catalog.Build("build", noBaselineCallback, null).Tools;
            Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(noCallbackTools, "repo_status"));
            Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(noCallbackTools, "repo_sync"));

            var interactiveChat = controls with
            {
                HarnessAuthorization = authorization with
                {
                    TaskId = null,
                    SubtaskId = null,
                    PipelineRole = null,
                    IsInteractiveChat = true
                }
            };
            var chatTools = catalog.Build("build", interactiveChat, null).Tools;
            Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(chatTools, "repo_status"));
            Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(chatTools, "repo_sync"));

            var chatPlanTools = catalog.Build("plan", interactiveChat, null).Tools;
            Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(chatPlanTools, "repo_sync"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RunCommandAllowsExplicitInteractiveChatsAndFullyScopedActors()
    {
        AgentHarnessAuthorization Authorization(
            string? role,
            Guid? taskId,
            Guid? subtaskId)
            => new(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                taskId,
                Guid.NewGuid(),
                1,
                Path.GetTempPath(),
                DateTime.UtcNow.AddMinutes(2),
                subtaskId,
                role,
                AllowedMcpTools: [],
                ProjectRoot: Path.GetTempPath(),
                IsolatedWorkspace: true,
                IsInteractiveChat: role is null);

        Assert.True(NativeAgentRuntime.IsRunCommandAuthorized(Authorization(null, null, null)));
        Assert.True(NativeAgentRuntime.IsRunCommandAuthorized(Authorization(null, Guid.NewGuid(), null)));
        Assert.False(NativeAgentRuntime.IsRunCommandAuthorized(Authorization(null, null, Guid.NewGuid())));
        Assert.True(NativeAgentRuntime.IsRunCommandAuthorized(Authorization("Actor", Guid.NewGuid(), Guid.NewGuid())));
        Assert.False(NativeAgentRuntime.IsRunCommandAuthorized(Authorization("Actor", null, Guid.NewGuid())));
        Assert.False(NativeAgentRuntime.IsRunCommandAuthorized(Authorization("Actor", Guid.NewGuid(), null)));
        Assert.False(NativeAgentRuntime.IsRunCommandAuthorized(Authorization("Eval", Guid.NewGuid(), Guid.NewGuid())));
    }

    [Theory]
    [InlineData("Planner", true, false)]
    [InlineData("Review", true, false)]
    [InlineData("Actor", false, true)]
    [InlineData("Actor", true, true)]
    public void RunCommandRequiresIsolatedWorkspaceAndActorRoleNotSubtaskCommandGrant(string role, bool grantRunCommand, bool expected)
    {
        var authorization = new AgentHarnessAuthorization(
            "https://beacon.test",
            "ephemeral-token",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            Path.GetTempPath(),
            DateTime.UtcNow.AddMinutes(2),
            Guid.NewGuid(),
            role,
            grantRunCommand ? ["read_file", "run_command"] : ["read_file"],
            ProjectRoot: Path.GetTempPath(),
            IsolatedWorkspace: true);

        Assert.Equal(expected, NativeAgentRuntime.IsRunCommandAuthorized(authorization));

        Assert.False(NativeAgentRuntime.IsRunCommandAuthorized(authorization with { IsolatedWorkspace = false }));
    }

    [Fact]
    public void McpChildReceivesExplicitSubtaskScopeFromHarnessAuthorization()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-native-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var taskId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        try
        {
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                taskId,
                Guid.NewGuid(),
                1,
                root,
                DateTime.UtcNow.AddMinutes(2),
                subtaskId,
                "Actor");

            var start = McpStdioClient.CreateStartInfo(root, authorization);

            Assert.Equal(taskId.ToString("D"), start.Environment["BEACON_TASK_ID"]);
            Assert.Equal(subtaskId.ToString("D"), start.Environment["BEACON_SUBTASK_ID"]);
            Assert.Equal("Actor", start.Environment["BEACON_PIPELINE_ROLE"]);
            Assert.Equal("ephemeral-token", start.Environment["BEACON_API_TOKEN"]);
            Assert.Equal("false", start.Environment["BEACON_INTERACTIVE_CHAT"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void McpChildReceivesExplicitInteractiveChatMarker()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-native-chat-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral-token", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), 1, root, DateTime.UtcNow.AddMinutes(2),
                ProjectRoot: root, IsolatedWorkspace: true, IsInteractiveChat: true);
            var start = McpStdioClient.CreateStartInfo(root, authorization);
            Assert.Equal("true", start.Environment["BEACON_INTERACTIVE_CHAT"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeReadinessWarnsWhenLocalModelCommandOmitsJinja()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-readiness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);

        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        await modelRuntime.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m qwen.gguf --ctx-size 8192", 0, 0, [])], 8080, TestContext.Current.CancellationToken);
        var runtime = new NativeAgentRuntime(control, modelRuntime, new StubModelSync(), () => new WorkstationSettings());
        try
        {
            var readiness = await runtime.EnsureReadyAsync(project, CancellationToken.None);
            Assert.True(readiness.Ready);
            Assert.Contains("--jinja", readiness.Warning, StringComparison.Ordinal);
            Assert.Contains("qwen", readiness.Warning, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeAgentModeSwitchPersistsAcrossTranscriptReload()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-agent-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control, modelRuntime, new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") });
        try
        {
            var session = await runtime.CreateSessionAsync("agent mode", CancellationToken.None);
            await runtime.SwitchAgentAsync(session, "plan", CancellationToken.None);

            var transcriptPath = Path.Combine(temp, ".beacon-agent", "sessions", session + ".json");
            using (var transcript = JsonDocument.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken)))
            {
                Assert.Equal("plan", transcript.RootElement.GetProperty("agentMode").GetString());
                var systemPrompt = transcript.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                Assert.Contains("Current mode: PLAN", systemPrompt, StringComparison.Ordinal);
                Assert.Contains("strictly read-only", systemPrompt, StringComparison.Ordinal);
            }

            await runtime.SwitchAgentAsync(session, "build", CancellationToken.None);
            using var actTranscript = JsonDocument.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken));
            Assert.Equal("build", actTranscript.RootElement.GetProperty("agentMode").GetString());
            Assert.Contains("Current mode: ACT",
                actTranscript.RootElement.GetProperty("messages")[0].GetProperty("content").GetString(),
                StringComparison.Ordinal);
            Assert.True(((IAgentRuntimeCapabilities)runtime).SupportsAgentSwitch);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Theory]
    [InlineData("read_file", true)]
    [InlineData("get_project", true)]
    [InlineData("context_compile", true)]
    [InlineData("write_file", false)]
    [InlineData("apply_patch", false)]
    [InlineData("run_command", false)]
    [InlineData("task_create_subtask", false)]
    [InlineData("pipeline_approve", false)]
    public void PlanModeOnlyAllowsReadOnlyTools(string tool, bool expected)
        => Assert.Equal(expected, NativeAgentRuntime.IsPlanToolAllowed(tool));

    [Fact]
    public void PlanModeOnlyExecutesToolsThatWereAdvertisedAfterFiltering()
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "read_file" }
            },
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "write_file" }
            },
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "apply_patch" }
            }
        };

        var advertised = NativeAgentRuntime.FilterPlanTools(tools);

        Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(advertised, "read_file"));
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(advertised, "write_file"));
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(advertised, "apply_patch"));
    }

    [Theory]
    [InlineData("run_command", true)]
    [InlineData("run_log", false)]
    [InlineData("service_start", true)]
    [InlineData("service_status", false)]
    [InlineData("service_logs", false)]
    [InlineData("service_stop", true)]
    [InlineData("read_file", false)]
    public void PlanModeBlocksCommandAndServiceOperations(string tool, bool expected)
    {
        Assert.Equal(expected, NativeAgentRuntime.IsPlanModeCommandExecutionBlocked("plan", tool));
        Assert.False(NativeAgentRuntime.IsPlanModeCommandExecutionBlocked("build", tool));
    }

    [Fact]
    public async Task CreatesSessionPersistsTranscriptStreamsAndReportsTurnStatus()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => new StubProvider());
        try
        {
            var session = await runtime.CreateSessionAsync("test", CancellationToken.None);
            var transcriptPath = Path.Combine(temp, ".beacon-agent", "sessions", session + ".json");
            Assert.True(File.Exists(transcriptPath));
            using (var transcript = JsonDocument.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken)))
            {
                var systemPrompt = transcript.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                Assert.Contains("ProjectBeacon workstation assistant", systemPrompt, StringComparison.Ordinal);
                Assert.DoesNotContain("Native Agent Harness", systemPrompt, StringComparison.Ordinal);
                Assert.DoesNotContain("external agent server", systemPrompt, StringComparison.OrdinalIgnoreCase);
            }
            var ready = await runtime.EnsureReadyAsync(project, CancellationToken.None);
            Assert.True(ready.Ready);

            var streamed = new List<string>();
            var streamTask = runtime.StreamTextAsync(session, (_, _, _, delta, _) =>
            {
                streamed.Add(delta);
                return Task.CompletedTask;
            }, CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "say hi",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { ContextLimit = 32768 });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            Assert.Equal("Hello, world.", string.Concat(streamed));
            var usage = await runtime.ReadUsageAsync(session, CancellationToken.None);
            Assert.Equal(12, usage.PromptTokens);
            Assert.Equal(12, usage.PeakPromptTokens);
            Assert.Equal(3, usage.MaxCompletionTokens);
            Assert.Equal(32768, await runtime.ReadContextLimitAsync("beacon-local/test-model", CancellationToken.None));
            var parts = new List<AgentMessagePart>();
            await foreach (var part in runtime.StreamPartsAsync(session, CancellationToken.None))
                parts.Add(part);
            Assert.Contains(parts, part => part.Kind == "text" && part.Body == "Hello, world." && part.Complete);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeExecutesMultipleToolCallsConcurrently()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-parallel-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var client = new ConcurrentMcpToolClient();
        var provider = new ConcurrentToolProvider();
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(client));
        try
        {
            var session = await runtime.CreateSessionAsync("parallel tools", CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                1, project, DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                session,
                "Read two files.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            AgentTurnStatus? status = null;
            for (var i = 0; i < 200; i++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The parallel tool turn did not finish.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(2, client.CallCount);
            Assert.Equal(2, client.MaxConcurrentCalls);
            Assert.Equal(2, provider.ToolResultsObserved);

            var parts = await CollectRuntimePartsAsync(runtime, session);
            var toolParts = parts.Where(part => part.Kind == "tool").OrderBy(part => part.ExternalId, StringComparer.Ordinal).ToArray();
            Assert.Equal(2, toolParts.Length);
            Assert.All(toolParts, part =>
            {
                Assert.Equal("read_file", part.Tool);
                Assert.Equal("completed", part.ToolStatus);
                Assert.False(string.IsNullOrWhiteSpace(part.ToolInput));
                Assert.False(string.IsNullOrWhiteSpace(part.ToolResult));
                Assert.True(part.DurationMs >= 0);
                Assert.True(part.Complete);
            });
            Assert.Contains(toolParts, part => part.ToolInput!.Contains("a.txt", StringComparison.Ordinal) && part.ToolResult == "a.txt");
            Assert.Contains(toolParts, part => part.ToolInput!.Contains("b.txt", StringComparison.Ordinal) && part.ToolResult == "b.txt");
            Assert.Equal(2, toolParts.Select(part => part.ExternalId).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeKeepsTextReasoningAndToolPartsInProviderOrderAcrossToolCycles()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-transcript-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var provider = new InterleavedTranscriptProvider();
        var mcp = new StubMcpToolClient();
        var diagnosticLogs = new ConcurrentQueue<string>();
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            diagnosticLogs.Enqueue,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("transcript order", CancellationToken.None);
            var streamedPartIds = new List<string>();
            var streamTask = runtime.StreamTextAsync(
                session,
                (kind, messageId, ordinal, delta, streamCt) =>
                {
                    streamedPartIds.Add($"{messageId}:{kind}:{ordinal}");
                    return Task.CompletedTask;
                },
                CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral", Guid.NewGuid(), null,
                Guid.NewGuid(), 1, project, DateTime.UtcNow.AddMinutes(2));
            var metricsId = Guid.NewGuid();

            await runtime.SendPromptAsync(
                session,
                "Inspect two files and explain the result.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    HarnessAuthorization = authorization,
                    MetricsCorrelationId = metricsId
                });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status?.Ended, status?.Error ?? "The transcript-order turn did not finish.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(3, provider.RequestCount);
            Assert.Equal(2, mcp.CallCount);
            var metricsLog = await WaitForMetricsLogAsync(
                diagnosticLogs,
                line => line.StartsWith("native metrics turn=1 ", StringComparison.Ordinal),
                TestContext.Current.CancellationToken);
            Assert.Contains("provider_requests=3", metricsLog, StringComparison.Ordinal);
            Assert.Contains("ttft_ms=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("provider_request_ms=[", metricsLog, StringComparison.Ordinal);
            Assert.Contains($"metrics_id={metricsId:N}", metricsLog, StringComparison.Ordinal);
            Assert.Contains("input_tokens=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("output_tokens=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("turn_elapsed_ms=", metricsLog, StringComparison.Ordinal);
            Assert.DoesNotContain("Inspect two files and explain the result.", metricsLog, StringComparison.Ordinal);

            var parts = await CollectRuntimePartsAsync(runtime, session);
            Assert.Equal(
                new[] { "reasoning", "text", "reasoning", "tool", "text", "reasoning", "tool", "reasoning", "text" },
                parts.Select(part => part.Kind));
            Assert.Equal(
                new[]
                {
                    "Thinking before the first tool.",
                    "I will inspect the first file.",
                    "Another thought before the first tool.",
                    "read_file: README contents",
                    "The first result needs a second check.",
                    "Thinking before the second tool.",
                    "read_file: README contents",
                    "Final reasoning.",
                    "Here is the final answer."
                },
                parts.Select(part => part.Body));
            Assert.All(parts, part => Assert.True(part.Complete));
            Assert.Equal(parts.Select(part => part.ExternalId).ToArray(), streamedPartIds.ToArray());
            Assert.Equal(parts.Count, parts.Select(part => part.ExternalId).Distinct(StringComparer.Ordinal).Count());
            Assert.Contains(parts, part => part.ExternalId == $"native:{session}:1:step:0:reasoning:0");
            Assert.Contains(parts, part => part.ExternalId == $"native:{session}:1:step:0:reasoning:1");
            Assert.Contains(parts, part => part.ExternalId == $"native:{session}:1:step:1:text:0");
            Assert.Contains(parts, part => part.ExternalId == $"native:{session}:1:step:2:reasoning:0");
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeRetriesTransientProviderFailureBeforeAnyOutput()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var provider = new TransientThenSuccessProvider();
        var diagnosticLogs = new ConcurrentQueue<string>();
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control, modelRuntime, new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            diagnosticLogs.Enqueue,
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("retry", CancellationToken.None);
            await runtime.SendPromptAsync(session, "Retry once.", "beacon-local/test-model", CancellationToken.None);
            AgentTurnStatus? status = null;
            for (var i = 0; i < 200; i++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true) break;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended);
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(2, provider.CallCount);
            // FinalizeTurnAsync marks the turn ended before the coordinator emits its
            // trailing metrics log. Wait for that asynchronous diagnostic rather than
            // racing the logger on faster/slower CI workers.
            string? metricsLog = null;
            for (var i = 0; i < 200; i++)
            {
                metricsLog = diagnosticLogs.FirstOrDefault(line =>
                    line.StartsWith("native metrics turn=1 ", StringComparison.Ordinal));
                if (metricsLog is not null)
                    break;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.NotNull(metricsLog);
            Assert.Single(diagnosticLogs, line =>
                line.StartsWith("native metrics turn=1 ", StringComparison.Ordinal));
            Assert.Contains("provider_requests=2", metricsLog!, StringComparison.Ordinal);
            Assert.Contains("ttft_ms=", metricsLog, StringComparison.Ordinal);
            Assert.Contains("provider_request_ms=[", metricsLog, StringComparison.Ordinal);
            var parts = new List<AgentMessagePart>();
            await foreach (var part in runtime.StreamPartsAsync(session, CancellationToken.None)) parts.Add(part);
            Assert.Contains(parts, part => part.Kind == "text" && part.Body == "Retry succeeded.");
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeDoesNotRetryTransientFailureAfterPartialOutput()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-partial-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var provider = new PartialThenFailureProvider();
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control, modelRuntime, new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("partial failure", CancellationToken.None);
            await runtime.SendPromptAsync(session, "Do not duplicate the partial response.", "beacon-local/test-model", CancellationToken.None);
            AgentTurnStatus? status = null;
            for (var i = 0; i < 200; i++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true) break;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended);
            Assert.Equal("error", status!.Finish);
            Assert.Equal(1, provider.CallCount);
            Assert.Contains("HTTP 503", status.Error, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeRejectsSessionIdsThatCouldEscapeTranscriptDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-session-path-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(temp, ".beacon-agent", "data");
        var outsideTranscript = Path.Combine(temp, ".beacon-agent", "outside.json");
        Directory.CreateDirectory(Path.Combine(temp, ".beacon-agent", "sessions"));
        Directory.CreateDirectory(Path.GetDirectoryName(outsideTranscript)!);
        await File.WriteAllTextAsync(outsideTranscript, new JsonObject
        {
            ["id"] = "../outside",
            ["title"] = "outside",
            ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["messages"] = new JsonArray(),
            ["parts"] = new JsonArray(),
            ["turnNumber"] = 0,
            ["usage"] = new JsonObject
            {
                ["promptTokens"] = 0,
                ["completionTokens"] = 0,
                ["assistantMessages"] = 0,
                ["totalCost"] = 0,
                ["generationSeconds"] = 0
            },
            ["turnStatus"] = new JsonObject { ["ended"] = true, ["finish"] = "stop" }
        }.ToJsonString(), TestContext.Current.CancellationToken);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings
            {
                AgentDataDir = dataDirectory,
                ModelRuntimePort = 8080
            });

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => runtime.GetTurnStatusAsync("../outside", CancellationToken.None));
            Assert.Contains("../outside", await File.ReadAllTextAsync(outsideTranscript, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeRecoversUnrecordedToolResultsAfterRestartWithoutReplayingTools()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-tool-recovery-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(temp, ".beacon-agent", "data");
        var sessionsDirectory = Path.Combine(temp, ".beacon-agent", "sessions");
        Directory.CreateDirectory(sessionsDirectory);
        var sessionId = Guid.NewGuid().ToString("N");
        var transcriptPath = Path.Combine(sessionsDirectory, sessionId + ".json");
        var toolCalls = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "call-1",
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "read_file", ["arguments"] = new JsonObject { ["path"] = "README.md" }.ToJsonString() }
            },
            new JsonObject
            {
                ["id"] = "call-2",
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "run_command", ["arguments"] = new JsonObject { ["command"] = "dotnet test" }.ToJsonString() }
            }
        };
        var transcript = new JsonObject
        {
            ["id"] = sessionId,
            ["title"] = "interrupted session",
            ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = "system prompt" },
                new JsonObject { ["role"] = "user", ["content"] = "inspect and test the project" },
                new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = toolCalls
                },
                new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = "call-1",
                    ["content"] = "README contents"
                }
            },
            ["parts"] = new JsonArray(),
            ["turnNumber"] = 1,
            ["lastModel"] = "beacon-local/test-model",
            ["contextLimit"] = 8192,
            ["usage"] = new JsonObject
            {
                ["promptTokens"] = 10,
                ["completionTokens"] = 4,
                ["assistantMessages"] = 1,
                ["totalCost"] = 0,
                ["generationSeconds"] = 1
            },
            ["turnStatus"] = new JsonObject
            {
                ["ended"] = false,
                ["finish"] = null,
                ["error"] = null,
                ["messageId"] = "native:" + sessionId + ":1"
            }
        };
        await File.WriteAllTextAsync(transcriptPath, transcript.ToJsonString(), TestContext.Current.CancellationToken);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new RequestRecordingProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings
            {
                AgentDataDir = dataDirectory,
                ModelRuntimePort = 8080
            },
            providerFactory: (_, _, _) => provider);

        try
        {
            var recoveredStatus = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(recoveredStatus!.Ended);
            Assert.Equal("aborted", recoveredStatus.Finish);

            var recoveredTranscript = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            Assert.Equal("aborted", recoveredTranscript["turnStatus"]!["finish"]!.GetValue<string>());
            Assert.Single(recoveredTranscript["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["tool_call_id"]?.GetValue<string>() == "call-2");

            var streamTask = runtime.StreamTextAsync(sessionId, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            await runtime.SendPromptAsync(
                sessionId,
                "Continue after the restart",
                "beacon-local/test-model",
                CancellationToken.None);
            await streamTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var request = Assert.IsType<JsonArray>(provider.RequestMessages);
            Assert.Contains(request, message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["tool_call_id"]?.GetValue<string>() == "call-1"
                && message["content"]?.GetValue<string>() == "README contents");
            var recovered = Assert.Single(request, message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["tool_call_id"]?.GetValue<string>() == "call-2");
            Assert.Contains("may or may not have completed", recovered!["content"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("not replayed automatically", recovered["content"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("Continue after the restart", request.Last()!["content"]!.GetValue<string>());

            var persisted = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            Assert.Equal("stop", persisted["turnStatus"]!["finish"]!.GetValue<string>());
            Assert.Single(persisted["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["tool_call_id"]?.GetValue<string>() == "call-2");
            Assert.Contains(await CollectRuntimePartsAsync(runtime, sessionId), part =>
                part.ExternalId == $"native-recovery:{sessionId}:call-2" && part.ToolStatus == "error");
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    private static async Task<List<AgentMessagePart>> CollectRuntimePartsAsync(NativeAgentRuntime runtime, string sessionId)
    {
        var parts = new List<AgentMessagePart>();
        await foreach (var part in runtime.StreamPartsAsync(sessionId, CancellationToken.None))
            parts.Add(part);
        return parts;
    }

    [Fact]
    public async Task NativeRuntimeReleasesTurnReservationWhenInitialTranscriptPersistFails()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-persist-failure-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(temp, ".beacon-agent", "data");
        var sessionsDirectory = Path.Combine(temp, ".beacon-agent", "sessions");
        Directory.CreateDirectory(sessionsDirectory);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings
            {
                AgentDataDir = dataDirectory,
                ModelRuntimePort = 8080
            },
            providerFactory: (_, _, _) => new RequestRecordingProvider());

        try
        {
            var sessionId = await runtime.CreateSessionAsync("persist failure", CancellationToken.None);
            var transcriptPath = Path.Combine(sessionsDirectory, sessionId + ".json");
            File.Delete(transcriptPath);
            Directory.CreateDirectory(transcriptPath);

            var persistException = await Assert.ThrowsAnyAsync<Exception>(() => runtime.SendPromptAsync(
                sessionId,
                "This prompt cannot be persisted yet",
                "beacon-local/test-model",
                CancellationToken.None));
            Assert.True(
                persistException is IOException or UnauthorizedAccessException,
                $"Expected a filesystem write failure, got {persistException.GetType().Name}.");

            Directory.Delete(transcriptPath);
            var streamTask = runtime.StreamTextAsync(sessionId, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            await runtime.SendPromptAsync(
                sessionId,
                "Retry after fixing storage",
                "beacon-local/test-model",
                CancellationToken.None);
            await streamTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            Assert.Equal(1, saved["turnNumber"]!.GetValue<int>());
            Assert.Contains(saved["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "user"
                && message["content"]?.GetValue<string>() == "Retry after fixing storage");
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeTruncatesOversizedToolResultsBeforePersistingAndStreaming()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-tool-truncation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var originalToolResult = new string('x', 20_000);
        var keptCharacters = 16 * 1024;
        string truncationMarker;
        do
        {
            truncationMarker = $"\n\n[Tool result truncated: original length {originalToolResult.Length} characters; showing first {keptCharacters} characters.]";
            keptCharacters = 16 * 1024 - truncationMarker.Length;
        }
        while (truncationMarker.Length + keptCharacters > 16 * 1024);
        truncationMarker = $"\n\n[Tool result truncated: original length {originalToolResult.Length} characters; showing first {keptCharacters} characters.]";
        var expectedToolResult = originalToolResult[..keptCharacters] + truncationMarker;
        var provider = new StubToolProvider(expectedToolResult);
        var mcp = new StubMcpToolClient(originalToolResult);
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("tool test", CancellationToken.None);
            var streamed = new List<(string Kind, string Delta)>();
            var streamTask = runtime.StreamTextAsync(session, (kind, _, _, delta, _) =>
            {
                streamed.Add((kind, delta));
                return Task.CompletedTask;
            }, CancellationToken.None);

            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "never-persist-this-token",
                Guid.NewGuid(),
                null,
                Guid.NewGuid(),
                1,
                project,
                DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                session,
                "Read README.md then summarize it",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Equal("Read complete.", string.Concat(streamed.Where(item => item.Kind == "text").Select(item => item.Delta)));
            var toolDelta = Assert.Single(streamed, item => item.Kind == "tool").Delta;
            Assert.StartsWith("read_file: ", toolDelta, StringComparison.Ordinal);
            Assert.Contains("[Tool result truncated: original length 20000 characters;", toolDelta, StringComparison.Ordinal);
            Assert.True(toolDelta.Length < 16 * 1024 + 20);
            Assert.Equal("read_file", mcp.LastToolName);
            Assert.Equal("README.md", mcp.LastArguments!["path"]!.GetValue<string>());
            Assert.Equal(2, provider.Requests.Count);
            Assert.Contains(provider.Requests[0], message =>
                message?["role"]?.GetValue<string>() == "system"
                && message["content"]?.GetValue<string>()?.Contains(
                    "Never state that a tool is unavailable without having called it in the same turn.",
                    StringComparison.Ordinal) == true);
            Assert.Contains(provider.Requests[1], message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["tool_call_id"]?.GetValue<string>() == "call-1"
                && message["content"]?.GetValue<string>() == expectedToolResult);
            var transcript = await File.ReadAllTextAsync(Path.Combine(temp, ".beacon-agent", "sessions", session + ".json"), TestContext.Current.CancellationToken);
            Assert.Contains("[Tool result truncated: original length 20000 characters;", transcript, StringComparison.Ordinal);
            Assert.DoesNotContain(originalToolResult, transcript, StringComparison.Ordinal);
            Assert.DoesNotContain("never-persist-this-token", transcript, StringComparison.Ordinal);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            Assert.Equal(1, mcp.CallCount);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeDoesNotExecuteToolCallsWhenProviderStreamEndsWithoutDone()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-truncated-tool-stream-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var mcp = new StubMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => new TruncatedToolProvider(),
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));

        try
        {
            var session = await runtime.CreateSessionAsync("truncated stream test", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                null,
                Guid.NewGuid(),
                1,
                project,
                DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                session,
                "Read README.md",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("error", status.Finish);
            Assert.Contains("before [DONE]", status.Error!, StringComparison.Ordinal);
            Assert.Equal(0, mcp.CallCount);
            var transcript = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(temp, ".beacon-agent", "sessions", session + ".json"), TestContext.Current.CancellationToken))!;
            Assert.DoesNotContain(transcript["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "tool");
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeRejectsMcpToolThatWasNotAdvertised()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-unadvertised-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new UnadvertisedToolProvider();
        var mcp = new StubMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("unadvertised tool test", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "never-persist-this-token", Guid.NewGuid(), null,
                Guid.NewGuid(), 1, project, DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                session, "Call a hidden tool", "beacon-local/test-model", CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            Assert.Equal(0, mcp.CallCount);
            Assert.Contains(provider.RequestMessages[1], message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["content"]?.GetValue<string>()?.Contains("was not advertised", StringComparison.Ordinal) == true);
            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            var blockedTool = Assert.Single(await CollectRuntimePartsAsync(runtime, session), part => part.Kind == "tool");
            Assert.Equal("delete_everything", blockedTool.Tool);
            Assert.Equal("error", blockedTool.ToolStatus);
            Assert.Equal("{}", blockedTool.ToolInput);
            Assert.Contains("was not advertised", blockedTool.ToolResult, StringComparison.Ordinal);
            Assert.True(blockedTool.DurationMs is >= 0);
            Assert.True(blockedTool.Complete);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeDoesNotRecoverToolCallsWhileAnotherTurnIsStillExecuting()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-active-tool-call-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new StubToolProvider();
        var mcp = new BlockingMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));

        try
        {
            var sessionId = await runtime.CreateSessionAsync("concurrent prompt test", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(sessionId, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                null,
                Guid.NewGuid(),
                1,
                project,
                DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                sessionId,
                "Read README.md",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            await mcp.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            var transcriptPath = Path.Combine(temp, ".beacon-agent", "sessions", sessionId + ".json");
            var duringToolCall = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            Assert.DoesNotContain(duringToolCall["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "tool");

            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendPromptAsync(
                sessionId,
                "Do not start this concurrent prompt",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization }));

            var afterRejectedPrompt = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            Assert.DoesNotContain(afterRejectedPrompt["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "tool");
            Assert.DoesNotContain(afterRejectedPrompt["messages"]!.AsArray(), message =>
                message?["role"]?.GetValue<string>() == "user"
                && message["content"]?.GetValue<string>() == "Do not start this concurrent prompt");

            mcp.Release.TrySetResult(true);
            await streamTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var status = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            Assert.Equal(2, provider.Requests.Count);
        }
        finally
        {
            mcp.Release.TrySetResult(true);
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeReusesRepeatedReadOnlyCallsAndContinuesToFinalAnswer()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new RepeatingToolProvider();
        var mcp = new StubMcpToolClient();
        // The turn coordinator logs its metrics entry after the turn status flips to ended, so
        // the sink can receive adds while the assertions below enumerate it.
        var logs = new ConcurrentQueue<string>();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            log: logs.Enqueue,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("loop test", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "never-persist-this-token", Guid.NewGuid(), null,
                Guid.NewGuid(), 1, project, DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                session, "Read README.md", "beacon-local/test-model", CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            Assert.Null(status.Error);
            Assert.Equal(3, provider.RequestCount);
            Assert.Equal(1, mcp.CallCount);
            Assert.True(logs.Any(entry => entry.Contains("native tool cache hit", StringComparison.Ordinal)),
                string.Join(Environment.NewLine, logs));
            Assert.Contains(provider.RequestMessages[2], message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["content"]?.GetValue<string>()?.Contains("Cached result", StringComparison.Ordinal) == true);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }


    [Fact]
    public async Task NativeRuntimeCompletesMoreThanTwelveToolCycles()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-many-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new MoreThanTwelveToolCyclesProvider(13);
        var mcp = new StubMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control, modelRuntime, new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("many tool cycles", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral", Guid.NewGuid(), null,
                Guid.NewGuid(), 1, project, DateTime.UtcNow.AddMinutes(2));
            await runtime.SendPromptAsync(
                session, "Inspect thirteen distinct files.", "beacon-local/test-model", CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status?.Ended, status?.Error ?? "The long tool turn did not finish.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(13, mcp.CallCount);
            Assert.Equal(14, provider.RequestCount);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void ContextCompactionKeepsToolCallAndResultsTogether()
    {
        var messages = new List<JsonObject>
        {
            new() { ["role"] = "system", ["content"] = "system" },
            new() { ["role"] = "user", ["content"] = "request" },
            new()
            {
                ["role"] = "assistant",
                ["tool_calls"] = new JsonArray
                {
                    new JsonObject { ["id"] = "call-1" },
                    new JsonObject { ["id"] = "call-2" }
                }
            },
            new() { ["role"] = "tool", ["tool_call_id"] = "call-1", ["content"] = "first" },
            new() { ["role"] = "tool", ["tool_call_id"] = "call-2", ["content"] = "second" },
            new() { ["role"] = "user", ["content"] = "follow-up" }
        };

        Assert.Equal(5, NativeAgentRuntime.FindSafeContextSplitIndex(messages, 3));
        Assert.Equal(2, NativeAgentRuntime.FindSafeContextSplitIndex(messages, 2));
        Assert.Equal(5, NativeAgentRuntime.FindSafeContextSplitIndex(messages, 5));
    }

    [Fact]
    public void ContextCompactionKeepsIncompleteToolCallGroupOnTheSameSideOfBoundary()
    {
        var messages = new List<JsonObject>
        {
            new() { ["role"] = "system", ["content"] = "system" },
            new() { ["role"] = "user", ["content"] = "request" },
            new()
            {
                ["role"] = "assistant",
                ["tool_calls"] = new JsonArray
                {
                    new JsonObject { ["id"] = "call-1" },
                    new JsonObject { ["id"] = "call-2" }
                }
            },
            new() { ["role"] = "tool", ["tool_call_id"] = "call-1", ["content"] = "first" },
            new() { ["role"] = "user", ["content"] = "interrupted" }
        };

        Assert.Equal(2, NativeAgentRuntime.FindSafeContextSplitIndex(messages, 3));
    }

    [Fact]
    public void ContinuationCheckpointRequiresNonEmptyActionsAndArrayFields()
    {
        const string valid = """{"goal":"Continue the implementation.","constraints":[],"completed":[],"inProgress":[],"remaining":[],"decisions":[],"importantIdentifiers":[],"importantFiles":[],"toolResults":[],"unresolvedQuestions":[],"nextAction":"Run focused tests."}""";
        const string missingGoal = """{"goal":"","constraints":[],"completed":[],"inProgress":[],"remaining":[],"decisions":[],"importantIdentifiers":[],"importantFiles":[],"toolResults":[],"unresolvedQuestions":[],"nextAction":"Run tests."}""";
        const string wrongArrayType = """{"goal":"Continue the implementation.","constraints":"none","completed":[],"inProgress":[],"remaining":[],"decisions":[],"importantIdentifiers":[],"importantFiles":[],"toolResults":[],"unresolvedQuestions":[],"nextAction":"Run tests."}""";
        const string missingNextAction = """{"goal":"Continue the implementation.","constraints":[],"completed":[],"inProgress":[],"remaining":[],"decisions":[],"importantIdentifiers":[],"importantFiles":[],"toolResults":[],"unresolvedQuestions":[],"nextAction":""}""";

        Assert.True(NativeAgentRuntime.IsValidContinuationCheckpoint(valid));
        Assert.False(NativeAgentRuntime.IsValidContinuationCheckpoint(missingGoal));
        Assert.False(NativeAgentRuntime.IsValidContinuationCheckpoint(wrongArrayType));
        Assert.False(NativeAgentRuntime.IsValidContinuationCheckpoint(missingNextAction));
        Assert.False(NativeAgentRuntime.IsValidContinuationCheckpoint("{"));
    }

    [Fact]
    public async Task NativeRuntimeClearsContextLimitWhenConfigurationIsRemovedOrModelChanges()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-context-limit-model-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new ContextRecordingProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("context limit model switch", CancellationToken.None);
            var firstStream = runtime.StreamTextAsync(
                session,
                (_, _, _, _, _) => Task.CompletedTask,
                CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Use the first model.",
                "beacon-local/model-a",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { ContextLimit = 32_768 });
            await firstStream.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(32_768, await runtime.ReadContextLimitAsync(
                "beacon-local/model-a", CancellationToken.None));

            // The same model with no configured context size must not inherit the previous
            // value; otherwise compaction can trigger too late after the user removes the setting.
            var clearedStream = runtime.StreamTextAsync(
                session,
                (_, _, _, _, _) => Task.CompletedTask,
                CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "The first model no longer has a configured context size.",
                "beacon-local/model-a",
                CancellationToken.None);
            await clearedStream.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Null(await runtime.ReadContextLimitAsync(
                "beacon-local/model-a", CancellationToken.None));

            var secondStream = runtime.StreamTextAsync(
                session,
                (_, _, _, _, _) => Task.CompletedTask,
                CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Switch to the second model.",
                "beacon-local/model-b",
                CancellationToken.None);
            await secondStream.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Null(await runtime.ReadContextLimitAsync(
                "beacon-local/model-b", CancellationToken.None));
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Actor")]
    [InlineData("Review")]
    public async Task NativeRuntimeCompactionPreservesOriginalPipelineTaskPromptVerbatim(string pipelineRole)
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-pipeline-task-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var dataDir = Path.Combine(temp, ".beacon-agent", "data");
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var bootstrap = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = dataDir });
        string session;
        try
        {
            session = await bootstrap.CreateSessionAsync("pipeline context preservation", CancellationToken.None);
        }
        finally
        {
            await bootstrap.DisposeAsync();
        }

        const string originalTask =
            "TASK REQUIREMENTS: preserve the public API, add the missing validation, run the focused tests, and report exact test results.";
        var transcriptPath = Path.Combine(temp, ".beacon-agent", "sessions", session + ".json");
        var transcript = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
        transcript["messages"] = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = transcript["messages"]![0]!["content"]!.GetValue<string>() },
            new JsonObject { ["role"] = "user", ["content"] = originalTask },
            new JsonObject { ["role"] = "assistant", ["content"] = "Completed initial repository inspection." },
            new JsonObject { ["role"] = "user", ["content"] = "Continue with the implementation." },
            new JsonObject { ["role"] = "assistant", ["content"] = "Completed the first implementation step." },
            new JsonObject { ["role"] = "user", ["content"] = "Continue with verification." },
            new JsonObject { ["role"] = "assistant", ["content"] = "Completed the second implementation step." },
            new JsonObject { ["role"] = "user", ["content"] = "Continue with final checks." },
            new JsonObject { ["role"] = "assistant", ["content"] = "The final checks are being prepared." });
        await File.WriteAllTextAsync(transcriptPath, transcript.ToJsonString(), TestContext.Current.CancellationToken);

        var provider = new PipelineTaskPreservingProvider();
        var mcp = new StubMcpToolClient();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = dataDir },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var subtaskId = pipelineRole == "Actor" ? Guid.NewGuid() : (Guid?)null;
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                temp,
                DateTime.UtcNow.AddMinutes(2),
                subtaskId,
                pipelineRole,
                ProjectRoot: temp,
                IsolatedWorkspace: true);

            // Preload the persisted transcript before starting the reader and writer concurrently.
            // This avoids racing the session store's first lazy load in a test that deliberately
            // recreates the runtime to simulate a restored pipeline session.
            await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(
                session,
                (_, _, _, _, _) => Task.CompletedTask,
                CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Run the final verification and report the results.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    ContextLimit = 1,
                    HarnessAuthorization = authorization
                });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Equal(1, provider.SummaryCalls);
            var finalRequest = Assert.Single(provider.Requests, request =>
                !request.Any(message =>
                    message?["content"]?.GetValue<string>()?.Contains(
                        "Create a compact continuation checkpoint", StringComparison.Ordinal) == true));
            Assert.Equal("system", finalRequest[0]?["role"]?.GetValue<string>());
            Assert.Equal("user", finalRequest[1]?["role"]?.GetValue<string>());
            Assert.Equal(originalTask, finalRequest[1]?["content"]?.GetValue<string>());
            Assert.Equal(1, finalRequest.OfType<JsonObject>().Count(message =>
                message["role"]?.GetValue<string>() == "system"));
            Assert.DoesNotContain(finalRequest.Skip(1).OfType<JsonObject>(), message =>
                message["role"]?.GetValue<string>() == "system");
            Assert.Contains(finalRequest.OfType<JsonObject>(), message =>
                message["role"]?.GetValue<string>() == "user"
                && message["content"]?.GetValue<string>()?.StartsWith(
                    "Continuation checkpoint (internal state; preserve and follow it):",
                    StringComparison.Ordinal) == true);
            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeContinuesWhenProviderStopsAtOutputTokenLimit()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-output-continuation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new LengthThenCompleteProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("output continuation", CancellationToken.None);
            var streamed = new List<string>();
            var streamTask = runtime.StreamTextAsync(
                session,
                (kind, _, _, delta, _) =>
                {
                    if (kind == "text")
                        streamed.Add(delta);
                    return Task.CompletedTask;
                },
                CancellationToken.None);

            await runtime.SendPromptAsync(
                session,
                "Complete every requested part of this task.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { ContextLimit = 32_768 });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
            Assert.Null(status.Error);
            Assert.Equal("Partial answer and complete continuation.", string.Concat(streamed));
            Assert.Equal(2, provider.Requests.Count);
            Assert.Contains(provider.Requests[1].OfType<JsonObject>(), message =>
                message["role"]?.GetValue<string>() == "assistant"
                && message["content"]?.GetValue<string>() == "Partial answer");
            Assert.Contains(provider.Requests[1].OfType<JsonObject>(), message =>
                message["role"]?.GetValue<string>() == "user"
                && message["content"]?.GetValue<string>()?.Contains(
                    "Continue from the exact point where it ended", StringComparison.Ordinal) == true);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeReportsIncompleteAnswerAfterBoundedOutputContinuations()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-output-limit-exhausted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new AlwaysLengthProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("bounded output continuation", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(
                session,
                (_, _, _, _, _) => Task.CompletedTask,
                CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Complete the task.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { ContextLimit = 32_768 });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("error", status.Finish);
            Assert.Contains("answer may be incomplete", status.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(4, provider.RequestCount);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeFallsBackWhenContextSummaryIsCutOffByOutputLimit()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-truncated-summary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new TruncatedSummaryProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("truncated summary", CancellationToken.None);
            for (var i = 1; i <= 4; i++)
            {
                var streamTask = runtime.StreamTextAsync(
                    session,
                    (_, _, _, _, _) => Task.CompletedTask,
                    CancellationToken.None);
                await runtime.SendPromptAsync(
                    session,
                    $"User message {i}",
                    "beacon-local/test-model",
                    CancellationToken.None,
                    new AgentPromptControls(null, "medium", null) { ContextLimit = 1 });
                await streamTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }

            Assert.Equal(1, provider.SummaryCalls);
            var transcriptText = await File.ReadAllTextAsync(Path.Combine(temp, ".beacon-agent", "sessions", session + ".json"), TestContext.Current.CancellationToken);
            var transcript = JsonNode.Parse(transcriptText)!.AsObject();
            var messages = transcript["messages"]!.AsArray();
            var checkpointMessage = Assert.Single(messages.OfType<JsonObject>(), message =>
                message["content"]?.GetValue<string>()?.StartsWith(
                    "Continuation checkpoint (internal state; preserve and follow it)",
                    StringComparison.Ordinal) == true);
            var checkpointContent = checkpointMessage["content"]!.GetValue<string>();
            Assert.Contains("\"fallback\":true", checkpointContent, StringComparison.Ordinal);
            Assert.DoesNotContain("incomplete checkpoint from provider", checkpointContent, StringComparison.Ordinal);
            foreach (var i in Enumerable.Range(1, 4))
                Assert.Contains($"User message {i}", transcriptText, StringComparison.Ordinal);
            // TZ §9.4: the fallback strategy records an explicit journal event instead of
            // truncating the history start.
            var fallbackEvents = await runtime.ReadHarnessEventsAsync(session, CancellationToken.None);
            Assert.Contains(fallbackEvents, entry => entry.Kind == "compaction-fallback");
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeCompactsOldConversationWhenContextBudgetIsExceeded()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new ContextRecordingProvider { EmitUsage = true };
        var diagnosticLogs = new ConcurrentQueue<string>();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            diagnosticLogs.Enqueue,
            providerFactory: (_, _, _) => provider);
        try
        {
            var session = await runtime.CreateSessionAsync("context test", CancellationToken.None);
            for (var i = 1; i <= 4; i++)
            {
                var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
                await runtime.SendPromptAsync(
                    session,
                    $"User message {i}",
                    "beacon-local/test-model",
                    CancellationToken.None,
                    new AgentPromptControls(null, "medium", null) { ContextLimit = 1 });
                await streamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            }

            Assert.True(provider.SummaryCalls > 0);
            string? compactionMetrics = null;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                compactionMetrics = diagnosticLogs.FirstOrDefault(line =>
                    line.StartsWith("native metrics turn=", StringComparison.Ordinal)
                    && line.Contains("summary_input_tokens=7 summary_output_tokens=2", StringComparison.Ordinal));
                if (compactionMetrics is not null)
                    break;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.NotNull(compactionMetrics);
            Assert.Contains("provider_requests=2", compactionMetrics, StringComparison.Ordinal);
            Assert.Contains("input_tokens=18 output_tokens=5", compactionMetrics, StringComparison.Ordinal);
            var transcript = await File.ReadAllTextAsync(Path.Combine(temp, ".beacon-agent", "sessions", session + ".json"), TestContext.Current.CancellationToken);
            Assert.Contains("Continuation checkpoint (internal state; preserve and follow it)", transcript, StringComparison.Ordinal);
            Assert.Contains("Preserve earlier user goals and decisions.", transcript, StringComparison.Ordinal);
            Assert.Contains("User message 4", transcript, StringComparison.Ordinal);
            // TZ §9.4: compaction through the configured strategy records an explicit journal event.
            var harnessEvents = await runtime.ReadHarnessEventsAsync(session, CancellationToken.None);
            Assert.Contains(harnessEvents, entry => entry.Kind == "compaction");
            var finalRequest = provider.Requests.Last();
            Assert.Equal(1, finalRequest.OfType<JsonObject>().Count(message =>
                message["role"]?.GetValue<string>() == "system"));
            Assert.Equal("system", finalRequest[0]?["role"]?.GetValue<string>());
            Assert.Contains(finalRequest.OfType<JsonObject>(), message =>
                message["role"]?.GetValue<string>() == "user"
                && message["content"]?.GetValue<string>()?.StartsWith(
                    "Continuation checkpoint (internal state; preserve and follow it):",
                    StringComparison.Ordinal) == true);
            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("stop", status.Finish);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeDoesNotDiscardHistoryWhenContextSummaryIsEmpty()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-empty-summary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new EmptySummaryProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider);

        try
        {
            var session = await runtime.CreateSessionAsync("empty summary test", CancellationToken.None);
            for (var i = 1; i <= 4; i++)
            {
                var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
                await runtime.SendPromptAsync(
                    session,
                    $"User message {i}",
                    "beacon-local/test-model",
                    CancellationToken.None,
                    new AgentPromptControls(null, "medium", null) { ContextLimit = 1 });
                await streamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

                var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                Assert.True(status!.Ended);
                Assert.Equal("stop", status.Finish);
                Assert.Null(status.Error);
            }

            Assert.Equal(1, provider.SummaryCalls);
            var transcriptPath = Path.Combine(temp, ".beacon-agent", "sessions", session + ".json");
            var transcript = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            var messages = transcript["messages"]!.AsArray();
            var transcriptText = transcript.ToJsonString();
            foreach (var i in Enumerable.Range(1, 4))
                Assert.Contains($"User message {i}", transcriptText, StringComparison.Ordinal);
            Assert.Contains(messages, message =>
                message?["content"]?.GetValue<string>()?.Contains(
                    "Continuation checkpoint", StringComparison.Ordinal) == true
                && message["content"]?.GetValue<string>()?.Contains("fallback", StringComparison.Ordinal) == true);
            foreach (var i in Enumerable.Range(1, 4))
                Assert.Contains($"User message {i}", transcript.ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void PromptBudgetReservesResponseTokensBeforeTheRatioTrigger()
    {
        Assert.Equal(49_152, NativeAgentRuntime.CalculatePromptBudget(65_536, 16_384));
        Assert.Equal((int)Math.Floor(65_536 * 0.82), NativeAgentRuntime.CalculatePromptBudget(65_536, 8_192));
        Assert.Equal(24_576, NativeAgentRuntime.CalculatePromptBudget(32_768, 0));
        Assert.Equal(2, NativeAgentRuntime.CalculatePromptBudget(4, 100));
    }

    [Fact]
    public async Task ExplorerPlanModeRetriesContextOverflowAfterCompactionAndStillReportsSubtask()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-actor-compaction-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ContextResponseReserveTokens = 8_192
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new ActorPlanReportAfterCompactionProvider();
        var explorer = BuiltInAgentProfiles.Get("explorer");
        Assert.NotNull(explorer);
        Assert.Equal(AgentProfileMode.Act, explorer!.Mode);
        var actorGrants = explorer.Tools.Concat(explorer.RequiredTools)
            .Distinct(StringComparer.Ordinal).ToArray();
        Assert.Contains(McpToolNames.ReadFile, actorGrants);
        Assert.Contains(McpToolNames.SubtaskReportResult, actorGrants);
        var mcp = new ActorPipelineMcpToolClient(new string('R', 12_000), actorGrants);
        // The turn coordinator logs its metrics entry after the turn status flips to ended, so
        // the sink can receive adds while the assertions below enumerate it.
        var logs = new ConcurrentQueue<string>();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            logs.Enqueue,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));

        try
        {
            var session = await runtime.CreateSessionAsync("Actor report after compaction", CancellationToken.None);
            await runtime.SwitchAgentAsync(session, "plan", CancellationToken.None);
            var taskId = Guid.NewGuid();
            var subtaskId = Guid.NewGuid();
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test", "ephemeral-token", Guid.NewGuid(), taskId, Guid.NewGuid(),
                1, project, DateTime.UtcNow.AddMinutes(2),
                SubtaskId: subtaskId,
                PipelineRole: "Actor",
                AllowedMcpTools: actorGrants,
                ProjectRoot: project,
                IsolatedWorkspace: true);

            var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Inspect the relevant files, then report the subtask result.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    ContextLimit = 65_536,
                    HarnessAuthorization = authorization,
                    SystemPromptAddition = explorer.Instruction
                });
            await streamTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status?.Ended, status?.Error ?? "Actor did not finish after the context retry.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.OverflowCount);
            Assert.True(provider.SummaryCalls > 0);
            Assert.True(provider.ReportToolAdvertisedAfterCompaction);
            Assert.True(provider.StatusToolAdvertisedAfterCompaction);
            Assert.False(provider.SawWasNotAdvertised);
            Assert.Contains(McpToolNames.SubtaskReportResult, mcp.CalledTools);
            // TZ §9.4: the overflow retry that forced compaction records an explicit journal event.
            var overflowEvents = await runtime.ReadHarnessEventsAsync(session, CancellationToken.None);
            Assert.Contains(overflowEvents, entry => entry.Kind == "context-overflow-retry");
            // "was not advertised" only ever reaches the transcript as a tool result, never the log sink.
            var parts = await CollectRuntimePartsAsync(runtime, session);
            Assert.DoesNotContain(parts, part => part.Kind == "tool"
                && part.ToolResult?.Contains("was not advertised", StringComparison.Ordinal) == true);
            Assert.Contains(logs, entry => entry.Contains("context length", StringComparison.OrdinalIgnoreCase)
                && entry.Contains("retrying once", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(logs, entry => entry.Contains("native usage turn=", StringComparison.Ordinal));
            var usage = await runtime.ReadUsageAsync(session, CancellationToken.None);
            Assert.True(usage.PeakPromptTokens >= 18_000);
            Assert.True(usage.MaxCompletionTokens >= 2_000);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void PromptEstimateCountsToolDefinitionsAndPrefersProviderUsage()
    {
        var messages = new List<JsonObject>
        {
            new() { ["role"] = "system", ["content"] = "system" },
            new() { ["role"] = "user", ["content"] = "request" },
            new() { ["role"] = "assistant", ["content"] = "answer" }
        };
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "read_file", ["description"] = new string('x', 4000) }
            }
        };

        var toolTokens = NativeAgentRuntime.EstimateToolTokens(tools);
        Assert.True(toolTokens >= 1000);
        Assert.Equal(0, NativeAgentRuntime.EstimateToolTokens(new JsonArray()));

        var estimated = NativeAgentRuntime.EstimatePromptTokens(messages, toolTokens, 0, 0);
        Assert.True(estimated > toolTokens);

        // The provider counted the first two messages at 20k tokens; the third is estimated on top.
        Assert.True(NativeAgentRuntime.EstimatePromptTokens(messages, toolTokens, 20_000, 2) >= 20_000);

        // A provider that under-reports (cached input) can never make the budget look roomier.
        Assert.Equal(estimated, NativeAgentRuntime.EstimatePromptTokens(messages, toolTokens, 1, 2));
    }

    [Fact]
    public void ElideOlderToolResultsKeepsTheNewestToolGroupAndSmallResults()
    {
        var large = new string('x', 5000);
        var messages = new List<JsonObject>
        {
            new() { ["role"] = "system", ["content"] = "system" },
            new() { ["role"] = "user", ["content"] = "request" },
            new() { ["role"] = "assistant", ["tool_calls"] = new JsonArray { new JsonObject { ["id"] = "call-1" } } },
            new() { ["role"] = "tool", ["tool_call_id"] = "call-1", ["content"] = large },
            new()
            {
                ["role"] = "assistant",
                ["tool_calls"] = new JsonArray { new JsonObject { ["id"] = "call-2" }, new JsonObject { ["id"] = "call-3" } }
            },
            new() { ["role"] = "tool", ["tool_call_id"] = "call-2", ["content"] = large },
            new() { ["role"] = "tool", ["tool_call_id"] = "call-3", ["content"] = "small" }
        };

        Assert.Equal(1, NativeAgentRuntime.ElideOlderToolResults(messages, 2000));
        Assert.Contains("elided", messages[3]["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(large, messages[5]["content"]!.GetValue<string>());
        Assert.Equal("small", messages[6]["content"]!.GetValue<string>());
        Assert.Equal(0, NativeAgentRuntime.ElideOlderToolResults(messages, 2000));
    }

    [Fact]
    public void SummaryInputIsBoundedAndKeepsEarlierCheckpointsIntact()
    {
        var checkpoint = "Continuation checkpoint (internal state; preserve and follow it):\n" + new string('c', 5000);
        var old = new List<JsonObject>
        {
            new() { ["role"] = "system", ["content"] = checkpoint }
        };
        for (var i = 0; i < 40; i++)
            old.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call-" + i, ["content"] = new string('y', 16_000) });

        var input = NativeAgentRuntime.PrepareSummaryInput(old, 4096);

        Assert.Equal(checkpoint, input[0]["content"]!.GetValue<string>());
        Assert.True(input.Count < old.Count);
        Assert.All(input.Skip(1), message => Assert.True(message["content"]!.GetValue<string>().Length < 1000));
    }

    [Fact]
    public async Task NativeRuntimeFallsBackWhenContextSummaryRequestFails()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-failing-summary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new FailingSummaryProvider();
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider);

        try
        {
            var session = await runtime.CreateSessionAsync("failing summary test", CancellationToken.None);
            for (var i = 1; i <= 4; i++)
            {
                var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
                await runtime.SendPromptAsync(
                    session,
                    $"User message {i}",
                    "beacon-local/test-model",
                    CancellationToken.None,
                    new AgentPromptControls(null, "medium", null) { ContextLimit = 1 });
                await streamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

                var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                Assert.True(status!.Ended);
                Assert.Equal("stop", status.Finish);
                Assert.Null(status.Error);
            }

            Assert.Equal(1, provider.SummaryCalls);
            var transcript = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(temp, ".beacon-agent", "sessions", session + ".json"), TestContext.Current.CancellationToken))!.AsObject();
            var checkpoint = transcript["messages"]!.AsArray()
                .Select(message => message?["content"]?.GetValue<string>())
                .First(content => content is not null
                    && content.StartsWith("Continuation checkpoint (internal state; preserve and follow it):\n", StringComparison.Ordinal));
            Assert.Contains("fallback", checkpoint!, StringComparison.Ordinal);
            foreach (var i in Enumerable.Range(1, 4))
                Assert.Contains($"User message {i}", transcript.ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeDoesNotSummarizeALoneCheckpointAgain()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-lone-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new ContextRecordingProvider();
        string session;
        var first = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider);
        try
        {
            session = await first.CreateSessionAsync("lone checkpoint test", CancellationToken.None);
        }
        finally
        {
            await first.DisposeAsync();
        }

        // Seven stored messages plus the new prompt make eight: the leading system message,
        // a legacy checkpoint stored with role=system, and six retained messages. The runtime
        // must normalize the legacy checkpoint before sending anything to the provider.
        var transcriptPath = Path.Combine(temp, ".beacon-agent", "sessions", session + ".json");
        var stored = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
        var systemMessage = stored["messages"]!.AsArray()[0]!.DeepClone();
        stored["messages"] = new JsonArray(
            systemMessage,
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = "Continuation checkpoint (internal state; preserve and follow it):\nPRIOR-CHECKPOINT-MARKER"
            },
            new JsonObject { ["role"] = "assistant", ["content"] = "answer 1" },
            new JsonObject { ["role"] = "user", ["content"] = "User message 2" },
            new JsonObject { ["role"] = "assistant", ["content"] = "answer 2" },
            new JsonObject { ["role"] = "user", ["content"] = "User message 3" },
            new JsonObject { ["role"] = "assistant", ["content"] = "answer 3" });
        await File.WriteAllTextAsync(transcriptPath, stored.ToJsonString(), TestContext.Current.CancellationToken);

        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => provider);
        var runtimeDisposed = false;
        try
        {
            await runtime.SendPromptAsync(
                session,
                "User message 4",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { ContextLimit = 1 });

            AgentTurnStatus? status = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;

                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The lone-checkpoint turn did not finish before the timeout.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(0, provider.SummaryCalls);
            var request = Assert.Single(provider.Requests);
            Assert.Equal(1, request.OfType<JsonObject>().Count(message =>
                message["role"]?.GetValue<string>() == "system"));
            Assert.Equal("system", request[0]?["role"]?.GetValue<string>());
            Assert.Equal("user", request[1]?["role"]?.GetValue<string>());
            Assert.StartsWith(
                "Continuation checkpoint (internal state; preserve and follow it):",
                request[1]?["content"]?.GetValue<string>());

            // Ended is published in memory before the final durable transcript write completes.
            // Dispose waits for the active turn task and its final persistence, so the file is
            // not read while the Windows atomic replace is still in flight.
            await runtime.DisposeAsync();
            runtimeDisposed = true;
            var repairedTranscript = JsonNode.Parse(await File.ReadAllTextAsync(transcriptPath, TestContext.Current.CancellationToken))!.AsObject();
            var repairedMessages = repairedTranscript["messages"]!.AsArray();
            Assert.Equal(1, repairedMessages.Count(message =>
                message?["role"]?.GetValue<string>() == "system"));
            Assert.Equal("user", repairedMessages[1]?["role"]?.GetValue<string>());
            Assert.Contains("PRIOR-CHECKPOINT-MARKER", repairedTranscript.ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            if (!runtimeDisposed)
                await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task NativeRuntimeAbortWaitsForScheduledTaskThatHasNotEnteredTurnCoordinatorYet()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-abort-before-turn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var scheduler = new CancelFirstModelTaskSync();
        var providerCalls = 0;
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            scheduler,
            () => settings,
            providerFactory: (_, _, _) =>
            {
                Interlocked.Increment(ref providerCalls);
                return new StubProvider();
            });

        try
        {
            var sessionId = await runtime.CreateSessionAsync("Native queued abort", CancellationToken.None);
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

            var deadline = DateTime.UtcNow.AddSeconds(10);
            AgentTurnStatus? completed = null;
            while (DateTime.UtcNow < deadline)
            {
                completed = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
                if (completed is { Ended: true })
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(completed?.Ended, completed?.Error ?? "The follow-up Native turn did not finish.");
            Assert.Equal("stop", completed!.Finish);
            Assert.Equal(1, providerCalls);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task NativeRuntimeAbortCancelsProviderAndEndsTurnAsAborted()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-abort-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        var settingsPath = Path.Combine(temp, "workstation.json");
        new WorkstationSettings
        {
            ProjectsRoot = project,
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        }.Save(settingsPath);

        using var control = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        await using var modelRuntime = new ClientModelRuntime();
        var provider = new BlockingProvider();
        var providerCalls = 0;
        var runtime = new NativeAgentRuntime(
            control,
            modelRuntime,
            new StubModelSync(),
            () => WorkstationSettings.Load(settingsPath),
            providerFactory: (_, _, _) => Interlocked.Increment(ref providerCalls) == 1
                ? provider
                : new StubProvider());
        try
        {
            var session = await runtime.CreateSessionAsync("abort test", CancellationToken.None);
            var streamTask = runtime.StreamTextAsync(session, (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Start a long response",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null));

            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            await runtime.AbortAsync(session, CancellationToken.None);

            var status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(status!.Ended);
            Assert.Equal("aborted", status.Finish);
            Assert.True(provider.CancellationObserved);
            Assert.Null(status.Error);
            await streamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            var secondStream = new List<string>();
            var secondStreamTask = runtime.StreamTextAsync(session, (_, _, _, delta, _) =>
            {
                secondStream.Add(delta);
                return Task.CompletedTask;
            }, CancellationToken.None);
            await runtime.SendPromptAsync(
                session,
                "Start a fresh turn after abort",
                "beacon-local/test-model",
                CancellationToken.None);
            await secondStreamTask.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            var secondStatus = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            Assert.True(secondStatus!.Ended);
            Assert.Equal("stop", secondStatus.Finish);
            Assert.Equal("Hello, world.", string.Concat(secondStream));
            Assert.Equal(2, providerCalls);
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(temp, true);
        }
    }

    private sealed class ActorPlanReportAfterCompactionProvider : IChatProvider
    {
        private int _regularCalls;
        public int OverflowCount { get; private set; }
        public int SummaryCalls { get; private set; }
        public bool ReportToolAdvertisedAfterCompaction { get; private set; }
        public bool StatusToolAdvertisedAfterCompaction { get; private set; }
        public bool SawWasNotAdvertised { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var summaryRequest = request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains("Create a compact continuation checkpoint", StringComparison.Ordinal) == true);
            if (summaryRequest)
            {
                SummaryCalls++;
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Keep the task goal and report only after verification.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            SawWasNotAdvertised |= request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains("was not advertised", StringComparison.OrdinalIgnoreCase) == true);
            var requestNumber = Interlocked.Increment(ref _regularCalls);
            if (requestNumber <= 4)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.Usage,
                    PromptTokens: requestNumber == 1 ? 18_000 : 19_000,
                    CompletionTokens: requestNumber == 1 ? 2_000 : 2_300);
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: $"actor-read-{requestNumber}",
                    ToolName: "read_file",
                    ToolArguments: JsonSerializer.Serialize(new { path = $"src/file-{requestNumber}.cs" }));
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            if (requestNumber == 5)
            {
                OverflowCount++;
                throw new ChatProviderException(
                    "context_length_exceeded: maximum context length exceeded",
                    (int)HttpStatusCode.BadRequest,
                    retryable: false);
            }

            ReportToolAdvertisedAfterCompaction = NativeAgentRuntime.IsAdvertisedMcpTool(
                request.Tools, McpToolNames.SubtaskReportResult);
            StatusToolAdvertisedAfterCompaction = NativeAgentRuntime.IsAdvertisedMcpTool(
                request.Tools, McpToolNames.TaskPipelineStatus);
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage,
                PromptTokens: 21_000,
                CompletionTokens: 1_000);
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: "actor-report-after-compaction",
                ToolName: McpToolNames.SubtaskReportResult,
                ToolArguments: """{"summary":"Actor completed after compaction.","diffRef":""}""");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class ActorPipelineMcpToolClient : IMcpToolClient
    {
        private readonly string _readResult;
        public JsonArray OpenAiTools { get; } = [];
        public List<string> CalledTools { get; } = [];

        public ActorPipelineMcpToolClient(string readResult, IReadOnlyList<string> grants)
        {
            _readResult = readResult;
            foreach (var name in grants.Concat([McpToolNames.TaskPipelineStatus])
                         .Distinct(StringComparer.Ordinal))
                OpenAiTools.Add(ActorTool(name));
        }

        public Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CalledTools.Add(name);
            return Task.FromResult(new McpToolResult(false,
                name == McpToolNames.SubtaskReportResult ? "Subtask marked Done." :
                name == McpToolNames.TaskPipelineStatus ? "Pipeline status: InProgress." : _readResult));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static JsonObject ActorTool(string name) => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = "Actor pipeline test tool.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject()
                }
            }
        };
    }

    private sealed class BlockingProvider : IChatProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CancellationObserved { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Working...");
            try
            {
                // Signal only after the iterator resumed past the first yield and entered
                // the cancellation handler; otherwise the test can cancel before the
                // provider observes the token due to scheduler timing.
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }
        }
    }

    private sealed class RepeatingToolProvider : IChatProvider
    {
        public int RequestCount { get; private set; }
        public List<JsonArray> RequestMessages { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestCount++;
            RequestMessages.Add((JsonArray)request.Messages.DeepClone());
            if (RequestCount >= 3)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The cached result is sufficient.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: $"call-{RequestCount}",
                ToolName: "read_file");
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolArguments: "{\"path\":\"README.md\"}");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class MoreThanTwelveToolCyclesProvider(int toolCycles) : IChatProvider
    {
        public int RequestCount { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestCount++;
            if (RequestCount > toolCycles)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Inspected all requested files.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            var id = "many-" + RequestCount;
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: id,
                ToolName: "read_file",
                ToolArguments: JsonSerializer.Serialize(new { path = $"file-{RequestCount}.txt" }));
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class TruncatedToolProvider : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: "call-truncated",
                ToolName: "read_file",
                ToolArguments: "{\"path\":\"README.md\"}");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            throw new ChatProviderException("OpenAI-compatible stream ended before [DONE].", (int)HttpStatusCode.BadGateway, retryable: true);
        }
    }

    private sealed class UnadvertisedToolProvider : IChatProvider
    {
        public List<JsonArray> RequestMessages { get; } = [];
        private int _calls;

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            RequestMessages.Add((JsonArray)request.Messages.DeepClone());
            if (Interlocked.Increment(ref _calls) == 1)
            {
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "hidden-call",
                    ToolName: "delete_everything",
                    ToolArguments: "{}");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The hidden tool was blocked.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class EmptySummaryProvider : IChatProvider
    {
        public int SummaryCalls { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var isSummary = request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains(
                    "Create a compact continuation checkpoint", StringComparison.Ordinal) == true);
            if (isSummary)
            {
                SummaryCalls++;
            }
            else
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Context test response.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class FailingSummaryProvider : IChatProvider
    {
        public int SummaryCalls { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var isSummary = request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains(
                    "Create a compact continuation checkpoint", StringComparison.Ordinal) == true);
            if (isSummary)
            {
                SummaryCalls++;
                throw new ChatProviderException("provider HTTP 400", (int)HttpStatusCode.BadRequest, retryable: false);
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Context test response.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class PipelineTaskPreservingProvider : IChatProvider
    {
        public int SummaryCalls { get; private set; }
        public List<JsonArray> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add((JsonArray)request.Messages.DeepClone());
            var isSummary = request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains(
                    "Create a compact continuation checkpoint", StringComparison.Ordinal) == true);
            if (isSummary)
            {
                SummaryCalls++;
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.TextDelta,
                    Text: """{"goal":"Preserve the complete original task.","constraints":[],"completed":[],"inProgress":[],"remaining":[],"decisions":[],"importantIdentifiers":[],"importantFiles":[],"toolResults":[],"unresolvedQuestions":[],"nextAction":"Finish the original task."}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }
            else
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Verification complete.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class LengthThenCompleteProvider : IChatProvider
    {
        private int _requestCount;
        public List<JsonArray> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add((JsonArray)request.Messages.DeepClone());
            if (Interlocked.Increment(ref _requestCount) == 1)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Partial answer");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "length");
            }
            else
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: " and complete continuation.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class AlwaysLengthProvider : IChatProvider
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _requestCount);
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Still incomplete.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "length");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class TruncatedSummaryProvider : IChatProvider
    {
        public int SummaryCalls { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var isSummary = request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains(
                    "Create a compact continuation checkpoint", StringComparison.Ordinal) == true);
            if (isSummary)
            {
                SummaryCalls++;
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.TextDelta,
                    Text: "{\"goal\":\"incomplete checkpoint from provider");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "length");
            }
            else
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Context test response.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class ContextRecordingProvider : IChatProvider
    {
        public bool EmitUsage { get; init; }
        public int SummaryCalls { get; private set; }
        public List<JsonArray> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add((JsonArray)request.Messages.DeepClone());
            var isSummary = request.Messages.Any(message =>
                message?["content"]?.GetValue<string>()?.Contains("Create a compact continuation checkpoint", StringComparison.Ordinal) == true);
            if (isSummary)
            {
                SummaryCalls++;
                if (EmitUsage)
                    yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 7, CompletionTokens: 2);
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.TextDelta,
                    Text: """{"goal":"Preserve earlier user goals and decisions.","constraints":[],"completed":[],"inProgress":[],"remaining":[],"decisions":[],"importantIdentifiers":[],"importantFiles":[],"toolResults":[],"unresolvedQuestions":[],"nextAction":"Continue the retained task."}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }
            else
            {
                if (EmitUsage)
                    yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 11, CompletionTokens: 3);
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Context test response.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class RequestRecordingProvider : IChatProvider
    {
        public JsonArray? RequestMessages { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestMessages = (JsonArray)request.Messages.DeepClone();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Recovered context accepted.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class TransientThenSuccessProvider : IChatProvider
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _callCount) == 1)
            {
                await Task.Yield();
                throw new ChatProviderException("provider HTTP 503", (int)HttpStatusCode.ServiceUnavailable, retryable: true);
            }

            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Retry succeeded.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class PartialThenFailureProvider : IChatProvider
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref _callCount);
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Partial output.");
            await Task.Yield();
            throw new ChatProviderException("provider HTTP 503", (int)HttpStatusCode.ServiceUnavailable, retryable: true);
        }
    }

    private sealed class ConcurrentToolProvider : IChatProvider
    {
        private int _callCount;
        public int ToolResultsObserved { get; private set; }

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _callCount) == 1)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta, ToolIndex: 0, ToolCallId: "parallel-1", ToolName: "read_file", ToolArguments: "{\"path\":\"a.txt\"}");
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta, ToolIndex: 1, ToolCallId: "parallel-2", ToolName: "read_file", ToolArguments: "{\"path\":\"b.txt\"}");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            ToolResultsObserved = request.Messages.Count(message => message?["role"]?.GetValue<string>() == "tool");
            if (ToolResultsObserved != 2)
                throw new InvalidOperationException("Both parallel tool results must be present before the next model step.");
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Both files read.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class ConcurrentMcpToolClient : IMcpToolClient
    {
        private readonly TaskCompletionSource<bool> _bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;
        private int _activeCalls;
        private int _maxConcurrentCalls;

        public int CallCount => Volatile.Read(ref _callCount);
        public int MaxConcurrentCalls => Volatile.Read(ref _maxConcurrentCalls);
        public JsonArray OpenAiTools => new()
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Read a file.",
                    ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } } }
                }
            }
        };

        public async Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            Interlocked.Increment(ref _callCount);
            var active = Interlocked.Increment(ref _activeCalls);
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxConcurrentCalls);
                if (active <= observed) break;
            } while (Interlocked.CompareExchange(ref _maxConcurrentCalls, active, observed) != observed);
            if (CallCount >= 2) _bothStarted.TrySetResult(true);
            await _bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref _activeCalls);
            return new McpToolResult(false, arguments["path"]?.GetValue<string>() ?? "ok");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SequentialAskUserProvider : IChatProvider
    {
        private int _requests;
        public int FinalRequests { get; private set; }
        public List<string> ToolResults { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var number = Interlocked.Increment(ref _requests);
            if (number == 1)
            {
                Assert.Contains(request.Tools, tool =>
                    tool?["function"]?["name"]?.GetValue<string>() == "ask_user");
                yield return AskCall(
                    "ask-user-sequence-1",
                    """
                    {"question":"Which API contract should I preserve?","fields":[
                      {"key":"contract","title":"Contract","type":"string","options":[
                        {"value":"v1","label":"Version 1"},
                        {"value":"v2","label":"Version 2"}
                      ]}
                    ]}
                    """);
            }
            else if (number == 2)
            {
                ToolResults.Add(request.Messages
                    .Where(message => message?["role"]?.GetValue<string>() == "tool")
                    .Select(message => message!["content"]!.GetValue<string>())
                    .Last());
                yield return AskCall("ask-user-sequence-2", """{"question":"Anything else I should know?"}""");
            }
            else
            {
                FinalRequests++;
                ToolResults.Add(request.Messages
                    .Where(message => message?["role"]?.GetValue<string>() == "tool")
                    .Select(message => message!["content"]!.GetValue<string>())
                    .Last());
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.TextDelta,
                    Text: "Both clarifications were received; I will preserve the requested contract.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }

        private static ChatProviderEvent AskCall(string id, string arguments)
            => new(
                ChatProviderEventKind.ToolCallDelta,
                ToolIndex: 0,
                ToolCallId: id,
                ToolName: "ask_user",
                ToolArguments: arguments);
    }

    private sealed class AskUserProvider : IChatProvider
    {
        private int _requests;
        public int FinalRequests { get; private set; }
        public string LastToolResult { get; private set; } = "";
        public List<string> SystemInstructions { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var system = request.Messages.FirstOrDefault(message =>
                string.Equals(message?["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase));
            SystemInstructions.Add(system?["content"]?.GetValue<string>() ?? string.Empty);
            if (Interlocked.Increment(ref _requests) == 1)
            {
                Assert.Contains(request.Tools,
                    tool => tool?["function"]?["name"]?.GetValue<string>() == "ask_user");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "ask-user-1",
                    ToolName: "ask_user",
                    ToolArguments: """
                    {"question":"Which target should I implement first?","fields":[
                      {"key":"target","title":"Target","type":"string","options":[
                        {"value":"api","label":"API"},
                        {"value":"web","label":"Web"}
                      ]}
                    ]}
                    """);
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            FinalRequests++;
            var toolMessage = Assert.Single(
                request.Messages,
                message => message?["role"]?.GetValue<string>() == "tool");
            LastToolResult = toolMessage!["content"]!.GetValue<string>();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "I will implement the API first.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            await Task.CompletedTask;
        }
    }

    private sealed class CommandApprovalProvider : IChatProvider
    {
        private int _requests;
        public int FinalRequests { get; private set; }
        public string LastToolResult { get; private set; } = "";

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _requests) == 1)
            {
                Assert.Contains(request.Tools, tool => tool?["function"]?["name"]?.GetValue<string>() == "run_command");
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0, ToolCallId: "command-approval", ToolName: "run_command",
                    ToolArguments: """{"argv":["dotnet","--version"]}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }
            FinalRequests++;
            var toolMessage = Assert.Single(request.Messages, message => message?["role"]?.GetValue<string>() == "tool");
            LastToolResult = toolMessage!["content"]!.GetValue<string>();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Command completed.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            await Task.CompletedTask;
        }
    }

    private sealed class StubProvider : IChatProvider
    {
        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Hello, ");
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "world.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 12, CompletionTokens: 3);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class StubToolProvider(string expectedToolContent = "README contents") : IChatProvider
    {
        private int _calls;
        public List<JsonArray> Requests { get; } = [];

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add((JsonArray)request.Messages.DeepClone());
            if (Interlocked.Increment(ref _calls) == 1)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta, ToolIndex: 0, ToolCallId: "call-");
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta, ToolIndex: 0, ToolCallId: "1", ToolName: "read_");
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta, ToolIndex: 0, ToolName: "file", ToolArguments: "{\"path\":");
                yield return new ChatProviderEvent(ChatProviderEventKind.ToolCallDelta, ToolIndex: 0, ToolArguments: "\"README.md\"}");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            Assert.Contains(request.Messages, message =>
                message?["role"]?.GetValue<string>() == "tool"
                && message["content"]?.GetValue<string>() == expectedToolContent);
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Read complete.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Usage, PromptTokens: 7, CompletionTokens: 2);
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
        }
    }

    private sealed class InterleavedTranscriptProvider : IChatProvider
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var requestNumber = Interlocked.Increment(ref _requestCount);
            if (requestNumber > 1)
                Assert.Equal(requestNumber - 1, request.Messages.Count(message => message?["role"]?.GetValue<string>() == "tool"));

            if (requestNumber == 1)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.ReasoningDelta, Text: "Thinking before the first tool.");
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "I will inspect the first file.");
                yield return new ChatProviderEvent(ChatProviderEventKind.ReasoningDelta, Text: "Another thought before the first tool.");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "order-tool-1",
                    ToolName: "read_file",
                    ToolArguments: """{"path":"first.txt"}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            }
            else if (requestNumber == 2)
            {
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The first result needs a second check.");
                yield return new ChatProviderEvent(ChatProviderEventKind.ReasoningDelta, Text: "Thinking before the second tool.");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "order-tool-2",
                    ToolName: "read_file",
                    ToolArguments: """{"path":"second.txt"}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
            }
            else
            {
                Assert.Equal(3, requestNumber);
                yield return new ChatProviderEvent(ChatProviderEventKind.ReasoningDelta, Text: "Final reasoning.");
                yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "Here is the final answer.");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            }

            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class StubMcpToolClient(string resultText = "README contents") : IMcpToolClient
    {
        public JsonArray OpenAiTools { get; } = new()
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Read a file inside the project root.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string" }
                        },
                        ["required"] = new JsonArray { JsonValue.Create("path") }
                    }
                }
            }
        };

        public string? LastToolName { get; private set; }
        public JsonObject? LastArguments { get; private set; }
        public int CallCount { get; private set; }

        public Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            LastToolName = name;
            LastArguments = (JsonObject)arguments.DeepClone();
            CallCount++;
            return Task.FromResult(new McpToolResult(false, resultText));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingMcpToolClient : IMcpToolClient
    {
        private readonly StubMcpToolClient _tools = new();

        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JsonArray OpenAiTools => _tools.OpenAiTools;

        public async Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(ct);
            return new McpToolResult(false, "README contents");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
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
