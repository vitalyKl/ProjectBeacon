namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;

// TZ §13.6/§14.3 parity pins: both runtimes must read and write the assigned worktree
// through the same scoped tool dispatch without a per-file consent request, and an
// identical Harness Authorization must produce identical file-operation authority.
public sealed class WorkspaceFileAccessParityTests
{
    private const string NotePath = "notes/plan.txt";
    private const string NoteContent = "stage 4 parity";

    [Fact]
    public async Task NativeRuntime_UsesAssignedWorktree_WithoutPerFileConsent()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-native-file-access-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(temp, "project");
        Directory.CreateDirectory(project);
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        await using var llama = new ClientLlamaSwap();
        var provider = new WorktreeWriteProvider();
        var mcp = new RecordingFileToolClient();
        var runtime = new NativeAgentRuntime(
            control,
            llama,
            new InlineLlamaSync(),
            () => new WorkstationSettings { AgentDataDir = Path.Combine(temp, ".beacon-agent", "data") },
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));
        try
        {
            var session = await runtime.CreateSessionAsync("native file access", CancellationToken.None);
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
                IsolatedWorkspace: true);

            await runtime.SendPromptAsync(
                session,
                "Create the plan note inside the worktree.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            // A consent request would park the turn on a pending form; a completed turn with
            // no forms proves the worktree write never asked the user for permission.
            var status = await WaitForTurnEndAsync(runtime, session);
            Assert.True(status?.Ended, status?.Error ?? "The native file-write turn did not finish.");
            Assert.True(string.Equals(status!.Finish, "stop", StringComparison.Ordinal),
                $"The native file-write turn ended with '{status.Finish}': {status.Error ?? "(no error recorded)"}");

            var capabilities = (IAgentRuntimeCapabilities)runtime;
            Assert.Empty(await capabilities.ListPendingFormsAsync(session, CancellationToken.None));

            Assert.Equal(1, provider.FinalRequests);
            Assert.Equal("write_file", mcp.LastToolName);
            Assert.Equal(NotePath, mcp.LastArguments?["path"]?.GetValue<string>());
            Assert.Equal(NoteContent, mcp.LastArguments?["content"]?.GetValue<string>());
            Assert.Contains("worktree write succeeded", provider.LastToolResult, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public async Task MafRuntime_UsesAssignedWorktree_WithoutPerFileConsent()
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-maf-file-access-" + Guid.NewGuid().ToString("N"));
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
        var provider = new MafWorktreeWriteProvider();
        var mcp = new RecordingFileToolClient();
        var runtime = new MafAgentRuntime(
            control,
            llama,
            new InlineLlamaSync(),
            () => settings,
            providerFactory: (_, _, _) => provider,
            mcpClientFactory: (_, _) => Task.FromResult<IMcpToolClient>(mcp));

        try
        {
            var session = await runtime.CreateSessionAsync("MAF file access", CancellationToken.None);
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
                IsolatedWorkspace: true);

            await runtime.SendPromptAsync(
                session,
                "Create the plan note inside the worktree.",
                "beacon-local/test-model",
                CancellationToken.None,
                new AgentPromptControls(null, "medium", null) { HarnessAuthorization = authorization });

            var status = await WaitForTurnEndAsync(runtime, session);
            Assert.True(status?.Ended, status?.Error ?? "The MAF file-write turn did not finish.");
            Assert.True(string.Equals(status!.Finish, "stop", StringComparison.Ordinal),
                $"The MAF file-write turn ended with '{status.Finish}': {status.Error ?? "(no error recorded)"}");
            Assert.Empty(await runtime.ListPendingFormsAsync(session, CancellationToken.None));

            Assert.Equal(1, provider.FinalRequests);
            Assert.Equal("write_file", mcp.LastToolName);
            Assert.Equal(NotePath, mcp.LastArguments?["path"]?.GetValue<string>());
            Assert.Equal(NoteContent, mcp.LastArguments?["content"]?.GetValue<string>());

            using var batchResult = JsonDocument.Parse(provider.LastToolResult);
            var executed = Assert.Single(batchResult.RootElement.GetProperty("calls").EnumerateArray());
            Assert.Equal("write_file", executed.GetProperty("tool").GetString());
            Assert.False(executed.GetProperty("error").GetBoolean());
            Assert.Contains("worktree write succeeded", executed.GetProperty("result").GetString() ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task<AgentTurnStatus?> WaitForTurnEndAsync(IAgentRuntime runtime, string session)
    {
        AgentTurnStatus? status = null;
        // Keep the bound generous for a cold HarnessAgent startup; stub providers add no latency.
        for (var attempt = 0; attempt < 2500; attempt++)
        {
            status = await runtime.GetTurnStatusAsync(session, CancellationToken.None);
            if (status?.Ended == true)
                break;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        return status;
    }

    private sealed class WorktreeWriteProvider : IChatProvider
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
                    tool?["function"]?["name"]?.GetValue<string>() == "write_file");
                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "native-worktree-write",
                    ToolName: "write_file",
                    ToolArguments: JsonSerializer.Serialize(new { path = NotePath, content = NoteContent }));
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            FinalRequests++;
            var toolMessage = Assert.Single(request.Messages, message =>
                message?["role"]?.GetValue<string>() == "tool");
            LastToolResult = toolMessage!["content"]!.GetValue<string>();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The note was written.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            await Task.CompletedTask;
        }
    }

    private sealed class MafWorktreeWriteProvider : IChatProvider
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
                var batchSchema = request.Tools
                    .First(tool => string.Equals(
                        tool?["function"]?["name"]?.GetValue<string>(),
                        "beacon_execute_tool_batch",
                        StringComparison.Ordinal));
                var names = batchSchema!["function"]?["parameters"]?["properties"]?["calls"]?["items"]?["properties"]?["name"]?["enum"] as JsonArray;
                Assert.NotNull(names);
                Assert.Contains(names!, name => string.Equals(name?.GetValue<string>(), "write_file", StringComparison.Ordinal));

                yield return new ChatProviderEvent(
                    ChatProviderEventKind.ToolCallDelta,
                    ToolIndex: 0,
                    ToolCallId: "maf-worktree-write",
                    ToolName: "beacon_execute_tool_batch",
                    ToolArguments: JsonSerializer.Serialize(new
                    {
                        calls = new[]
                        {
                            new { name = "write_file", arguments = new { path = NotePath, content = NoteContent } }
                        }
                    }));
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "tool_calls");
                yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
                yield break;
            }

            FinalRequests++;
            var toolMessage = Assert.Single(request.Messages, message =>
                message?["role"]?.GetValue<string>() == "tool");
            LastToolResult = toolMessage!["content"]!.GetValue<string>();
            yield return new ChatProviderEvent(ChatProviderEventKind.TextDelta, Text: "The note was written.");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "stop");
            yield return new ChatProviderEvent(ChatProviderEventKind.Finished, FinishReason: "done");
            await Task.CompletedTask;
        }
    }

    private sealed class RecordingFileToolClient : IMcpToolClient
    {
        public JsonArray OpenAiTools { get; } =
        [
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "write_file",
                    ["description"] = "Write a file inside the assigned worktree.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string" },
                            ["content"] = new JsonObject { ["type"] = "string" }
                        },
                        ["required"] = new JsonArray { JsonValue.Create("path"), JsonValue.Create("content") }
                    }
                }
            }
        ];

        public string? LastToolName { get; private set; }
        public JsonObject? LastArguments { get; private set; }

        public Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            LastToolName = name;
            LastArguments = (JsonObject)arguments.DeepClone();
            return Task.FromResult(new McpToolResult(false, "worktree write succeeded"));
        }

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