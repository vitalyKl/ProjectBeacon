namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class MafCommandApprovalTests
{
    [Fact]
    public async Task MafRuntimeWaitsForCommandApprovalAndDoesNotExecuteDeniedArgv()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-command-approval-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var llama = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            UseOwnSwapper = false,
            ConfigFile = Path.Combine(temp, "llamaswap.yaml")
        };
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            CommandPolicy = "ask",
            WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
            WorkspaceModeConfigured = true
        };
        var provider = new CommandApprovalProvider();
        var runtime = new MafAgentRuntime(
            control,
            llama,
            new InlineLlamaSync(),
            () => settings,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new EmptyMcpToolClient()));

        try
        {
            var session = await runtime.CreateSessionAsync("MAF command approval", CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                null,
                Guid.NewGuid(),
                1,
                project,
                DateTime.UtcNow.AddMinutes(2),
                ProjectRoot: project,
                IsolatedWorkspace: true,
                IsInteractiveChat: true);

            await runtime.SendPromptAsync(
                session,
                "Run the diagnostic command only after I approve it.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    HarnessAuthorization = authorization
                });

            IReadOnlyList<AgentRuntimeForm> forms = [];
            for (var attempt = 0; attempt < 150 && forms.Count == 0; attempt++)
            {
                forms = await runtime.ListPendingFormsAsync(session, CancellationToken.None);
                if (forms.Count == 0)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            var approval = Assert.Single(forms);
            Assert.Equal("Command approval requested", approval.Title);
            Assert.Equal(0, provider.FinalRequests);
            using (var fields = JsonDocument.Parse(approval.FieldsJson))
            {
                var description = fields.RootElement[0].GetProperty("description").GetString();
                Assert.Contains("dotnet", description, StringComparison.Ordinal);
                Assert.Contains("argv", description, StringComparison.Ordinal);
                Assert.Contains(Path.GetFullPath(project), description, StringComparison.Ordinal);
            }

            Assert.True(await runtime.ReplyFormAsync(
                session,
                approval.Id,
                JsonSerializer.Serialize(new { decision = "deny" }),
                CancellationToken.None));

            AgentTurnStatus? status = null;
            for (var attempt = 0; attempt < 500; attempt++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The denied MAF command turn did not finish.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.FinalRequests);
            Assert.Contains("the user denied this command", provider.LastToolResult, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await runtime.ListPendingFormsAsync(session, CancellationToken.None));
            Assert.Empty(CommandExecutionPolicy.GetManuallyApprovedPrefixes(project));
            Assert.False(Directory.Exists(NativeCommandRunner.SessionHomePath(session)));
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task MafRuntimeExecutesArgvOnlyAfterOneTimeUserApproval()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-command-approval-once-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var llama = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            UseOwnSwapper = false,
            ConfigFile = Path.Combine(temp, "llamaswap.yaml")
        };
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            CommandPolicy = "ask",
            WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
            WorkspaceModeConfigured = true
        };
        var provider = new CommandApprovalProvider();
        var runtime = new MafAgentRuntime(
            control,
            llama,
            new InlineLlamaSync(),
            () => settings,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new EmptyMcpToolClient()));

        try
        {
            var session = await runtime.CreateSessionAsync("MAF approved command", CancellationToken.None);
            var authorization = new AgentHarnessAuthorization(
                "https://beacon.test",
                "ephemeral-token",
                Guid.NewGuid(),
                null,
                Guid.NewGuid(),
                1,
                project,
                DateTime.UtcNow.AddMinutes(2),
                ProjectRoot: project,
                IsolatedWorkspace: true,
                IsInteractiveChat: true);

            await runtime.SendPromptAsync(
                session,
                "Run the diagnostic command only after I approve it.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null)
                {
                    HarnessAuthorization = authorization
                });

            IReadOnlyList<AgentRuntimeForm> forms = [];
            for (var attempt = 0; attempt < 150 && forms.Count == 0; attempt++)
            {
                forms = await runtime.ListPendingFormsAsync(session, CancellationToken.None);
                if (forms.Count == 0)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            var approval = Assert.Single(forms);
            Assert.Equal(0, provider.FinalRequests);
            Assert.True(await runtime.ReplyFormAsync(
                session,
                approval.Id,
                JsonSerializer.Serialize(new { decision = "once" }),
                CancellationToken.None));

            AgentTurnStatus? status = null;
            // Keep the bound generous for a cold dotnet CLI startup on Windows runners.
            for (var attempt = 0; attempt < 2500; attempt++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The approved MAF command turn did not finish.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.FinalRequests);
            using var batchResult = JsonDocument.Parse(provider.LastToolResult);
            var executedCommand = Assert.Single(batchResult.RootElement.GetProperty("calls").EnumerateArray());
            Assert.Equal("run_command", executedCommand.GetProperty("tool").GetString());
            Assert.False(executedCommand.GetProperty("error").GetBoolean());
            using var commandResult = JsonDocument.Parse(executedCommand.GetProperty("result").GetString()!);
            Assert.Equal(0, commandResult.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Empty(await runtime.ListPendingFormsAsync(session, CancellationToken.None));
            Assert.DoesNotContain("dotnet --version", CommandExecutionPolicy.GetManuallyApprovedPrefixes(project));
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task MafRuntimeAsksUserMidTurnAndResumesTheSameTurnAfterReply()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-ask-user-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var llama = new ClientLlamaSwap
        {
            SkipRealProcess = true,
            UseOwnSwapper = false,
            ConfigFile = Path.Combine(temp, "llamaswap.yaml")
        };
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            WorkspaceMode = WorkstationWorkspaceMode.Snapshot,
            WorkspaceModeConfigured = true
        };
        var provider = new MafAskUserProvider();
        var runtime = new MafAgentRuntime(
            control,
            llama,
            new InlineLlamaSync(),
            () => settings,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(new EmptyMcpToolClient()));

        try
        {
            var session = await runtime.CreateSessionAsync("MAF ask user", CancellationToken.None);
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
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            IReadOnlyList<AgentRuntimeForm> forms = [];
            for (var attempt = 0; attempt < 250 && forms.Count == 0; attempt++)
            {
                forms = await runtime.ListPendingFormsAsync(session, CancellationToken.None);
                if (forms.Count == 0)
                    await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            var question = Assert.Single(forms);
            Assert.Equal("The agent needs your input", question.Title);
            Assert.Equal("Which target should I implement first?", question.Metadata);
            Assert.Equal(0, provider.FinalRequests);
            Assert.Contains("ask_user", provider.FirstSystemInstructions, StringComparison.Ordinal);

            // Two browser submissions racing the same form are accepted exactly once.
            var replies = await Task.WhenAll(
                runtime.ReplyFormAsync(session, question.Id, """{"target":"api"}""", CancellationToken.None),
                runtime.ReplyFormAsync(session, question.Id, """{"target":"web"}""", CancellationToken.None));
            Assert.Single(replies, value => value);

            AgentTurnStatus? status = null;
            for (var attempt = 0; attempt < 1000; attempt++)
            {
                status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
                if (status?.Ended == true)
                    break;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(status?.Ended, status?.Error ?? "The MAF chat turn did not resume after ask_user.");
            Assert.Equal("stop", status!.Finish);
            Assert.Equal(1, provider.FinalRequests);
            using var batchResult = JsonDocument.Parse(provider.LastToolResult);
            var callsElement = batchResult.RootElement.GetProperty("calls");
            using var nestedCalls = callsElement.ValueKind == JsonValueKind.String
                ? JsonDocument.Parse(callsElement.GetString() ?? "[]")
                : JsonDocument.Parse(callsElement.GetRawText());
            var askUserCall = Assert.Single(
                nestedCalls.RootElement.EnumerateArray(),
                call => string.Equals(call.GetProperty("tool").GetString(), "ask_user", StringComparison.Ordinal));
            Assert.False(askUserCall.GetProperty("error").GetBoolean(),
                "The MAF ask_user tool must complete successfully. Batch result: " + provider.LastToolResult);
            var answerText = askUserCall.GetProperty("result").GetString() ?? "{}";
            using var answer = JsonDocument.Parse(answerText);
            var selectedTarget = answer.RootElement.GetProperty("target").GetString();
            Assert.True(
                new[] { "api", "web" }.Contains(selectedTarget, StringComparer.Ordinal),
                "The tool batch must carry the form answer back to the model. Batch result: " + provider.LastToolResult);
            Assert.Empty(await runtime.ListPendingFormsAsync(session, CancellationToken.None));
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private sealed class MafAskUserProvider : IChatProvider
    {
        private int _requests;
        public int FinalRequests { get; private set; }
        public string FirstSystemInstructions { get; private set; } = string.Empty;
        public string LastToolResult { get; private set; } = string.Empty;

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _requests) == 1)
            {
                FirstSystemInstructions = request.Messages
                    .FirstOrDefault(message => message?["role"]?.GetValue<string>() == "system")?["content"]?
                    .GetValue<string>() ?? string.Empty;
                Assert.Contains("beacon_execute_tool_batch", request.Tools.ToJsonString(), StringComparison.Ordinal);
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "maf-ask-user-1",
                    ToolName: "beacon_execute_tool_batch",
                    ToolArguments: """
                    {"calls":[{"name":"ask_user","arguments":{
                      "question":"Which target should I implement first?",
                      "fields":[{"key":"target","title":"Target","type":"string","options":[
                        {"value":"api","label":"API"},
                        {"value":"web","label":"Web"}
                      ]}]
                    }}]}
                    """);
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            FinalRequests++;
            var toolMessages = request.Messages
                .Where(message => message?["role"]?.GetValue<string>() == "tool")
                .ToArray();
            LastToolResult = Assert.Single(toolMessages)!["content"]!.GetValue<string>();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "I will implement the selected target.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class CommandApprovalProvider : IChatProvider
    {
        private int _requests;
        public int FinalRequests { get; private set; }
        public string LastToolResult { get; private set; } = string.Empty;

        public async IAsyncEnumerable<ChatProviderEvent> StreamAsync(
            ChatProviderRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _requests) == 1)
            {
                Assert.Contains(request.Tools, tool =>
                    tool?["function"]?["name"]?.GetValue<string>() == "beacon_execute_tool_batch");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "maf-command-approval",
                    ToolName: "beacon_execute_tool_batch",
                    ToolArguments: """{"calls":[{"name":"run_command","arguments":{"argv":["dotnet","--version"]}}]}""");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            FinalRequests++;
            var toolMessage = Assert.Single(request.Messages, message =>
                message?["role"]?.GetValue<string>() == "tool");
            LastToolResult = toolMessage!["content"]!.GetValue<string>();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The command result was processed.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class EmptyMcpToolClient : IMcpToolClient
    {
        public JsonArray OpenAiTools { get; } = [];

        public Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
            => Task.FromResult(new McpToolResult(true, "No MCP tools are configured for this test."));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InlineLlamaSync : IDaemonLlamaSync
    {
        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => action();
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncNowAsync(CancellationToken ct) => Task.CompletedTask;
        public void Release() { }
    }
}
