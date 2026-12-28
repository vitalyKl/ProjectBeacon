namespace ProjectBeacon.Cli.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Application.Common;
using Domain.Common;
using ProjectBeacon.Cli.Mcp;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class McpStdioServerTests
{

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("1.1.1.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2606:4700:4700::1111", true)]
    public void StreamableHttpMcpEndpoint_OnlyAcceptsPublicIpAddresses(string address, bool expected)
    {
        Assert.Equal(expected, McpStreamableHttpClient.IsPubliclyRoutable(IPAddress.Parse(address)));
    }

    [Fact]
    public void ExternalMcpStdioClient_DoesNotTreatServerRequestsAsResponses()
    {
        var request = JsonNode.Parse(
            """{"jsonrpc":"2.0","id":7,"method":"ping","params":{}}""")!.AsObject();
        var response = JsonNode.Parse(
            """{"jsonrpc":"2.0","id":7,"result":{}}""")!.AsObject();

        Assert.False(ExternalMcpStdioClient.IsResponseForRequest(request, 7));
        Assert.True(ExternalMcpStdioClient.IsResponseForRequest(response, 7));
        Assert.False(ExternalMcpStdioClient.IsResponseForRequest(response, 8));

        var pingReply = ExternalMcpStdioClient.CreateServerRequestResponse(request);
        Assert.Equal(7, pingReply!["id"]!.GetValue<int>());
        Assert.NotNull(pingReply["result"]);

        var unsupported = JsonNode.Parse(
            """{"jsonrpc":"2.0","id":"server-9","method":"sampling/createMessage"}""")!.AsObject();
        var unsupportedReply = ExternalMcpStdioClient.CreateServerRequestResponse(unsupported);
        Assert.Equal("server-9", unsupportedReply!["id"]!.GetValue<string>());
        Assert.Equal(-32601, unsupportedReply["error"]!["code"]!.GetValue<int>());

        var notification = JsonNode.Parse(
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{}}""")!.AsObject();
        Assert.Null(ExternalMcpStdioClient.CreateServerRequestResponse(notification));
    }

    [Fact]
    public async Task RunAsync_ProcessesIndependentToolCallsConcurrently()
    {
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        var handler = new ConcurrentApiHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://beacon.test/") };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-concurrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"model_status","arguments":{}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"model_status","arguments":{}}}""");
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(2, frames.Count);
            Assert.Equal(new[] { 1, 2 }, frames.Select(frame => frame["id"]!.GetValue<int>()).Order().ToArray());
            Assert.True(handler.MaxConcurrentModelRequests >= 2,
                $"Expected concurrent MCP tool execution, observed max concurrency {handler.MaxConcurrentModelRequests}.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_FiltersToolsUsingActiveSubtaskAllowlist()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var env = McpEnvironment.Of(
            ("BEACON_INTERACTIVE_CHAT", "true"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":["read_file"],"allowedPaths":["src"]}]}""".Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                Encoding.UTF8,
                "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            var toolsJson = frames[0]["result"]!["tools"]!.ToJsonString();
            Assert.Contains("read_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("write_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("task_pipeline_status", toolsJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TaskBoundInteractiveChatDoesNotAdvertiseToolsWhenTaskScopeCannotBeVerified()
    {
        var taskId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var env = McpEnvironment.Of(
            ("BEACON_INTERACTIVE_CHAT", "true"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PROJECT_ID", projectId.ToString("D")));
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-chat-list-fail-closed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api: null, env: env);

            output.Position = 0;
            var response = Assert.Single(await ReadAllFramesAsync(output));
            var tools = response["result"]?["tools"]?.AsArray();
            Assert.NotNull(tools);
            Assert.Empty(tools!);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TaskBoundInteractiveChatCannotCallLocalToolsWhenTaskScopeCannotBeVerified()
    {
        var taskId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var env = McpEnvironment.Of(
            ("BEACON_INTERACTIVE_CHAT", "true"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PROJECT_ID", projectId.ToString("D")));
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-chat-fail-closed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var secretPath = Path.Combine(root, "scope.txt");
        await File.WriteAllTextAsync(
            secretPath,
            "must not be read without verified task scope",
            TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "read_file",
                    arguments = new { path = "scope.txt" }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();

            // No API client means the local file tool must be denied too: an empty tools/list
            // response is not enough because clients can invoke hidden tool names directly.
            await McpStdioServer.RunAsync(root, input, output, api: null, env: env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            var response = Assert.Single(frames);
            Assert.True(response["result"]?["isError"]?.GetValue<bool>());
            var message = response["result"]?["content"]?[0]?["text"]?.GetValue<string>();
            Assert.Contains("task-bound chat subtask scope could not be loaded", message, StringComparison.Ordinal);
            Assert.DoesNotContain("must not be read", message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TaskBoundInteractiveChatCannotCallLocalToolsWhenPipelineScopeResponseIsMalformed()
    {
        var taskId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_INTERACTIVE_CHAT", "true"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_TASK_ID", taskId.ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            if (request.Method == HttpMethod.Get
                && request.RequestUri?.PathAndQuery == $"/v1/tasks/{taskId:D}/pipeline")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        subtasks = new[]
                        {
                            new
                            {
                                id = subtaskId.ToString("D"),
                                status = "InProgress",
                                allowedMcpTools = new[] { "read_file" },
                                allowedPaths = "not-an-array"
                            }
                        }
                    }), Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-chat-malformed-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "scope.txt"),
            "must not be read without a valid pipeline scope",
            TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new
                {
                    name = "read_file",
                    arguments = new { path = "scope.txt" }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(2, frames.Count);
            var listResponse = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 1);
            Assert.Empty(listResponse["result"]!["tools"]!.AsArray());
            var response = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 2);
            Assert.True(response["result"]?["isError"]?.GetValue<bool>());
            var message = ContentText(response);
            Assert.Contains("pipeline scope could not be loaded", message, StringComparison.Ordinal);
            Assert.DoesNotContain("must not be read", message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TaskBoundInteractiveChatUsesTheSameActiveSubtaskToolAndPathGuards()
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        var pipelineJson = JsonSerializer.Serialize(new
        {
            subtasks = new[]
            {
                new
                {
                    id = subtaskId.ToString("D"),
                    status = "InProgress",
                    allowedMcpTools = new[] { "read_file", "hash_file", "task_attach_file", "context_compile", "export_agents_md", "version_check" },
                    allowedPaths = new[] { "src" }
                }
            }
        });
        var requestPaths = new ConcurrentQueue<string>();
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_INTERACTIVE_CHAT", "true"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_TASK_ID", taskId.ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            requestPaths.Enqueue(path);
            if (request.Method == HttpMethod.Get && path == $"/v1/tasks/{taskId:D}/pipeline")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(pipelineJson, Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-chat-subtask-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "outside.txt"), "must remain unread by the scoped chat",
            TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new
                {
                    name = "read_file",
                    arguments = new { path = "outside.txt" }
                }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new
                {
                    name = "hash_file",
                    arguments = new { path = "outside.txt" }
                }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new
                {
                    name = "task_attach_file",
                    arguments = new { path = "outside.txt" }
                }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 5,
                method = "tools/call",
                @params = new
                {
                    name = "context_compile",
                    arguments = new
                    {
                        taskId,
                        repoId = projectId,
                        path = "outside.txt",
                        budgetTokens = 1024,
                        includeTreeCapsule = false,
                        includeChangedScope = false
                    }
                }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 6,
                method = "tools/call",
                @params = new
                {
                    name = "export_agents_md",
                    arguments = new { path = "outside.txt" }
                }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 7,
                method = "tools/call",
                @params = new
                {
                    name = "context_compile",
                    arguments = new
                    {
                        taskId = Guid.NewGuid(),
                        repoId = projectId,
                        path = "src/file.cs",
                        budgetTokens = 1024,
                        includeTreeCapsule = false,
                        includeChangedScope = false
                    }
                }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 8,
                method = "tools/call",
                @params = new
                {
                    name = "version_check",
                    arguments = new { }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(8, frames.Count);
            var listResponse = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 1);
            var toolsJson = listResponse["result"]!["tools"]!.ToJsonString();
            Assert.Contains("read_file", toolsJson, StringComparison.Ordinal);
            Assert.Contains("hash_file", toolsJson, StringComparison.Ordinal);
            Assert.Contains("task_attach_file", toolsJson, StringComparison.Ordinal);
            Assert.Contains("context_compile", toolsJson, StringComparison.Ordinal);
            Assert.Contains("export_agents_md", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("version_check", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("get_task", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("write_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("task_pipeline_status", toolsJson, StringComparison.Ordinal);

            foreach (var callId in new[] { 2, 3, 4, 5, 6 })
            {
                var callResponse = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == callId);
                Assert.True(callResponse["result"]?["isError"]?.GetValue<bool>());
                var errorText = callResponse["result"]?["content"]?[0]?["text"]?.GetValue<string>();
                Assert.Contains("outside the subtask allowlist", errorText, StringComparison.Ordinal);
                Assert.DoesNotContain("must remain unread", errorText, StringComparison.Ordinal);
            }
            Assert.Contains(requestPaths, requestPath => requestPath == $"/v1/tasks/{taskId:D}/pipeline");
            Assert.DoesNotContain(requestPaths, requestPath => requestPath == $"/v1/projects/{projectId:D}/context/compile");
            Assert.DoesNotContain(requestPaths, requestPath => requestPath.StartsWith("/v1/projects/", StringComparison.Ordinal)
                && requestPath.Contains("/context/export/agents-md", StringComparison.Ordinal));

            var mismatchedTask = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 7);
            Assert.True(mismatchedTask["result"]?["isError"]?.GetValue<bool>());
            Assert.Contains(
                "taskId must match BEACON_TASK_ID for the current task-bound chat",
                mismatchedTask["result"]?["content"]?[0]?["text"]?.GetValue<string>(),
                StringComparison.Ordinal);

            var versionCheck = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 8);
            Assert.True(versionCheck["result"]?["isError"]?.GetValue<bool>());
            Assert.Contains(
                "outside the subtask allowlist",
                versionCheck["result"]?["content"]?[0]?["text"]?.GetValue<string>(),
                StringComparison.Ordinal);
            Assert.DoesNotContain(requestPaths, requestPath =>
                requestPath == $"/v1/projects/{projectId:D}/version-policy");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TaskBoundInteractiveChatCannotSelectSiblingSubtaskGrants()
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var restrictedSubtaskId = Guid.NewGuid();
        var siblingSubtaskId = Guid.NewGuid();
        var pipelineJson = JsonSerializer.Serialize(new
        {
            subtasks = new[]
            {
                new
                {
                    id = restrictedSubtaskId.ToString("D"),
                    status = "InProgress",
                    allowedMcpTools = new[] { "read_file" },
                    allowedPaths = new[] { "src" }
                },
                new
                {
                    id = siblingSubtaskId.ToString("D"),
                    status = "InProgress",
                    allowedMcpTools = new[] { "read_file" },
                    allowedPaths = new[] { "tests" }
                }
            }
        });
        var requestPaths = new ConcurrentQueue<string>();
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_INTERACTIVE_CHAT", "true"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_TASK_ID", taskId.ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            requestPaths.Enqueue(path);
            if (request.Method == HttpMethod.Get && path == $"/v1/tasks/{taskId:D}/pipeline")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(pipelineJson, Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-chat-no-subtask-select-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "tests", "sibling-secret.txt"), "sibling subtask data",
            TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new
                {
                    name = "read_file",
                    arguments = new
                    {
                        path = "tests/sibling-secret.txt",
                        subtaskId = siblingSubtaskId
                    }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(2, frames.Count);

            var listResponse = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 1);
            Assert.Empty(listResponse["result"]!["tools"]!.AsArray());

            var callResponse = Assert.Single(frames, frame => frame["id"]?.GetValue<int>() == 2);
            Assert.True(callResponse["result"]?["isError"]?.GetValue<bool>());
            var errorText = callResponse["result"]?["content"]?[0]?["text"]?.GetValue<string>();
            Assert.Contains("cannot select an explicit subtask scope", errorText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sibling subtask data", errorText, StringComparison.Ordinal);
            Assert.DoesNotContain(requestPaths, path => path.Contains("sibling-secret.txt", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorCanCallAlwaysAvailableTaskPipelineStatusWithoutExplicitGrant()
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        var requestPaths = new ConcurrentQueue<string>();
        var pipelineJson = JsonSerializer.Serialize(new
        {
            subtasks = new[]
            {
                new
                {
                    id = subtaskId.ToString("D"),
                    status = "InProgress",
                    allowedMcpTools = Array.Empty<string>(),
                    allowedPaths = Array.Empty<string>()
                }
            }
        });
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            requestPaths.Enqueue(request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pipelineJson, Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-actor-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "task_pipeline_status",
                    ["arguments"] = new JsonObject()
                }
            };
            using var input = new MemoryStream();
            WriteFrame(input, request.ToJsonString());
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Null(frames[0]["result"]?["isError"]);
            Assert.Contains(requestPaths, path => path == $"/v1/tasks/{taskId:D}/pipeline");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("task_list_attachments")]
    [InlineData("task_read_attachment")]
    public async Task ActorCannotCallAttachmentToolsWithoutExplicitSubtaskGrant(string toolName)
    {
        var projectId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var taskId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var attachmentId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var requestPaths = new ConcurrentQueue<string>();
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            requestPaths.Enqueue(path);
            if (request.Method == HttpMethod.Get && path == $"/v1/tasks/{taskId:D}/pipeline")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            subtasks = new[]
                            {
                                new
                                {
                                    id = subtaskId.ToString("D"),
                                    status = "InProgress",
                                    allowedMcpTools = Array.Empty<string>(),
                                    allowedPaths = Array.Empty<string>()
                                }
                            }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-actor-attachments-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var arguments = toolName == "task_read_attachment"
                ? new JsonObject { ["attachmentId"] = attachmentId.ToString("D") }
                : new JsonObject();
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = arguments
                }
            };
            using var input = new MemoryStream();
            WriteFrame(input, request.ToJsonString());
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Contains("not allowed for this subtask", frames[0].ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(new[] { $"/v1/tasks/{taskId:D}/pipeline" }, requestPaths.ToArray());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_EvalRoleKeepsWorkspaceToolsButHidesPipelineLifecycleTools()
    {
        var taskId = Guid.NewGuid();
        var apiCalls = 0;
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Eval"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ =>
        {
            apiCalls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "note.txt"), "eval workspace tools are available", TestContext.Current.CancellationToken);
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"read_file","arguments":{"path":"note.txt"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"task_create_subtask","arguments":{"instructions":"not allowed"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"model_delete","arguments":{"modelBackendId":"00000000-0000-0000-0000-000000000001"}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);

            Assert.Equal(4, frames.Count);
            var tools = frames[0]["result"]!["tools"]!.ToJsonString();
            Assert.Contains("read_file", tools, StringComparison.Ordinal);
            Assert.Contains("write_file", tools, StringComparison.Ordinal);
            Assert.DoesNotContain("task_create_subtask", tools, StringComparison.Ordinal);
            Assert.DoesNotContain("task_review_verdict", tools, StringComparison.Ordinal);
            Assert.DoesNotContain("model_status", tools, StringComparison.Ordinal);
            Assert.Contains("eval workspace tools are available", frames[1].ToJsonString(), StringComparison.Ordinal);
            Assert.Contains("not allowed for the Eval", frames.Single(frame => frame["id"]!.GetValue<int>() == 3).ToJsonString(), StringComparison.Ordinal);
            Assert.Contains("not allowed for the Eval", frames.Single(frame => frame["id"]!.GetValue<int>() == 4).ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(0, apiCalls);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_PlannerKeepsSupervisorToolsButNotActorFileWrites()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Planner"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":["read_file"],"allowedPaths":["src"]}]}"""
                    .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                Encoding.UTF8,
                "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            var toolsJson = frames[0]["result"]!["tools"]!.ToJsonString();
            Assert.Contains("read_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("write_file", toolsJson, StringComparison.Ordinal);
            Assert.Contains("task_create_subtask", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("pipeline_start_actor", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("pipeline_launch_session", toolsJson, StringComparison.Ordinal);
            Assert.Contains("task_pipeline_status", toolsJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PlannerCannotInvokeHiddenActorLaunchTool()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var sessionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var launchPath = $"/v1/sessions/{sessionId:D}/launch";
        var launchCalled = false;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Planner"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == launchPath)
            {
                launchCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == $"/v1/tasks/{taskId:D}/pipeline")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"sessions":[{"id":"SESSION_ID"}],"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":["read_file"],"allowedPaths":["src"]}]}"""
                            .Replace("SESSION_ID", sessionId.ToString("D"), StringComparison.Ordinal)
                            .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "pipeline_launch_session",
                    arguments = new { sessionId = sessionId.ToString("D") }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.False(launchCalled);
            Assert.Contains("not allowed for the Planner pipeline role", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_ReviewerGetsReadOnlyWorkspaceAndReviewControlsOnly()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Review"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"subtasks":[{"id":"SUBTASK_ID","status":"Done","allowedMcpTools":[],"allowedPaths":[]}]}"""
                    .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                Encoding.UTF8,
                "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            var tools = (JsonArray)frames[0]["result"]!["tools"]!;
            var toolNames = tools
                .Select(tool => tool?["name"]?.GetValue<string>())
                .Where(name => name is not null)
                .Select(name => name!)
                .ToArray();
            Assert.Contains("read_file", toolNames);
            Assert.Contains("task_pipeline_status", toolNames);
            Assert.Contains("task_review_verdict", toolNames);
            Assert.DoesNotContain("pipeline_approve", toolNames);
            Assert.Contains("get_task_version_impact", toolNames);
            Assert.Contains("version_check", toolNames);
            Assert.Contains("release_context", toolNames);
            Assert.Contains("review_version_impact", toolNames);
            Assert.DoesNotContain("get_task", toolNames);
            Assert.DoesNotContain("version_impact", toolNames);
            Assert.DoesNotContain("write_file", toolNames);
            Assert.DoesNotContain("task_create_subtask", toolNames);
            Assert.DoesNotContain("pipeline_start_actor", toolNames);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PlannerCannotOverridePipelineTaskWithToolArguments()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var otherTaskId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var apiCallCount = 0;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Planner"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ =>
        {
            apiCallCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "pipeline_start_actor",
                    arguments = new
                    {
                        taskId = otherTaskId.ToString("D"),
                        subtaskId = subtaskId.ToString("D")
                    }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal(0, apiCallCount);
            Assert.Contains("not allowed for the Planner pipeline role", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PlannerCannotLaunchSessionOutsideCurrentTask()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var unrelatedSessionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var launchCalled = false;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Planner"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == $"/v1/tasks/{taskId:D}/pipeline")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"sessions":[{"id":"33333333-3333-3333-3333-333333333333"}],"subtasks":[]}""", Encoding.UTF8, "application/json")
                };
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == $"/v1/sessions/{unrelatedSessionId:D}/launch")
            {
                launchCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "pipeline_launch_session",
                    arguments = new { sessionId = unrelatedSessionId.ToString("D") }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.False(launchCalled);
            Assert.Contains("not allowed for the Planner pipeline role", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_ActorWithEmptyToolAllowlistExposesOnlyLifecycleTools()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":[],"allowedPaths":[]}]}"""
                    .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                Encoding.UTF8,
                "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            var toolsJson = frames[0]["result"]!["tools"]!.ToJsonString();
            Assert.Contains("subtask_report_result", toolsJson, StringComparison.Ordinal);
            Assert.Contains("pipeline_fail_subtask", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("read_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("write_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("apply_patch", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("get_tree", toolsJson, StringComparison.Ordinal);

            var tools = frames[0]["result"]!["tools"]!.AsArray();
            foreach (var name in new[] { "subtask_report_result", "pipeline_fail_subtask" })
            {
                var tool = tools.Single(item => item?["name"]?.GetValue<string>() == name);
                var required = tool!["inputSchema"]!["required"]!.AsArray()
                    .Select(item => item!.GetValue<string>());
                Assert.DoesNotContain("subtaskId", required);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_ActorReceivesGrantedWorkspaceAttachmentAndContextToolsAlongsideLifecycleTools()
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        var grants = new[]
        {
            McpToolNames.ReadFile,
            McpToolNames.GetTree,
            McpToolNames.SearchCode,
            McpToolNames.TaskListAttachments,
            McpToolNames.TaskReadAttachment,
            McpToolNames.GetContextNode,
            McpToolNames.ListContextNodes,
            McpToolNames.WorkspaceIndex,
            McpToolNames.WorkspaceRead
        };
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"));
        var pipelineBody = JsonSerializer.Serialize(new
        {
            subtasks = new[]
            {
                new
                {
                    id = subtaskId,
                    status = "InProgress",
                    allowedMcpTools = grants,
                    allowedPaths = Array.Empty<string>()
                }
            }
        });
        var requestedPath = string.Empty;
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            requestedPath = request.RequestUri?.AbsolutePath ?? string.Empty;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pipelineBody, Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-actor-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal($"/v1/tasks/{taskId:D}/pipeline", requestedPath);
            var tools = frames[0]["result"]!["tools"]!.AsArray();
            var names = tools.Select(tool => tool?["name"]?.GetValue<string>())
                .Where(name => name is not null)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var expected in grants)
                Assert.Contains(expected, names);
            Assert.Contains(McpToolNames.SubtaskReportResult, names);
            Assert.Contains(McpToolNames.PipelineFailSubtask, names);
            Assert.Contains(McpToolNames.TaskPipelineStatus, names);
            Assert.DoesNotContain(McpToolNames.WriteFile, names);
            Assert.DoesNotContain(McpToolNames.ApplyPatch, names);
            Assert.DoesNotContain(McpToolNames.TaskReviewVerdict, names);
            Assert.DoesNotContain(McpToolNames.PipelineApprove, names);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_ActorWithLegacyWorkspaceGrantExposesTheSplitNoteTools()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":["workspace_write"],"allowedPaths":[]}]}"""
                    .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                Encoding.UTF8,
                "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            var toolsJson = frames[0]["result"]!["tools"]!.ToJsonString();
            Assert.Contains("workspace_create_note", toolsJson, StringComparison.Ordinal);
            Assert.Contains("workspace_append_note", toolsJson, StringComparison.Ordinal);
            Assert.Contains("workspace_replace_note", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("\"workspace_write\"", toolsJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorCannotWriteFileWithoutExplicitToolGrant()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var apiCalls = 0;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ =>
        {
            apiCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":[],"allowedPaths":[]}]}"""
                        .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "note.txt");
        await File.WriteAllTextAsync(file, "safe", TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "write_file",
                    arguments = new { path = "note.txt", content = "overwritten" }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal(1, apiCalls);
            Assert.Equal("safe", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Contains("not allowed for this subtask", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorCannotLaunchAnotherPipelineSessionEvenWhenSubtaskAllowlistIsEmpty()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var ownSubtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var otherSessionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var launchCalled = false;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", ownSubtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == $"/v1/sessions/{otherSessionId:D}/launch")
            {
                launchCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "pipeline_launch_session",
                    arguments = new { sessionId = otherSessionId.ToString("D") }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.False(launchCalled);
            Assert.Contains("not allowed for the Actor pipeline role", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorCannotWriteAfterItsSubtaskHasFinished()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var subtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var apiCalls = 0;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", subtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ =>
        {
            apiCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"subtasks":[{"id":"SUBTASK_ID","status":"Done","allowedMcpTools":["write_file"],"allowedPaths":[]}]}"""
                        .Replace("SUBTASK_ID", subtaskId.ToString("D"), StringComparison.Ordinal),
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "note.txt");
        await File.WriteAllTextAsync(file, "safe", TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "write_file",
                    arguments = new { path = "note.txt", content = "overwritten" }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal(1, apiCalls);
            Assert.Equal("safe", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
            Assert.Contains("Actor subtask is no longer active", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorCannotChooseSubtaskScopeThroughToolArguments()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var otherSubtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var apiCalls = 0;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ =>
        {
            apiCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":["read_file"],"allowedPaths":["src"]}]}"""
                        .Replace("SUBTASK_ID", otherSubtaskId.ToString("D"), StringComparison.Ordinal),
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        await File.WriteAllTextAsync(Path.Combine(root, "src", "note.txt"), "private", TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "read_file",
                    arguments = new
                    {
                        path = "src/note.txt",
                        subtaskId = otherSubtaskId.ToString("D")
                    }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal(1, apiCalls);
            Assert.Contains("explicit subtask scope", frames[0].ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("private", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorCannotReportResultForAnotherSubtask()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var ownSubtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var otherSubtaskId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var apiCallCount = 0;
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", ownSubtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ =>
        {
            apiCallCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "subtask_report_result",
                    arguments = new
                    {
                        subtaskId = otherSubtaskId.ToString("D"),
                        diffRef = "working-tree",
                        summary = "completed"
                    }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal(0, apiCallCount);
            Assert.Contains("only report the current subtask", frames[0].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorLifecycleTools_DefaultToAssignedSubtaskWhenIdIsOmitted()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var ownSubtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var apiCalls = new ConcurrentBag<(string Method, string Path, string Body)>();
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", ownSubtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            apiCalls.Add((request.Method.Method, path, body));
            if (request.Method == HttpMethod.Get && path == $"/v1/tasks/{taskId:D}/pipeline")
            {
                var pipeline = """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":[],"allowedPaths":[]}]}"""
                    .Replace("SUBTASK_ID", ownSubtaskId.ToString("D"), StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(pipeline, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-actor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"subtask_report_result","arguments":{"diffRef":"working-tree","summary":"Implemented and verified."}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"pipeline_fail_subtask","arguments":{"reason":"Could not complete safely."}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);

            Assert.Equal(2, frames.Count);
            Assert.All(frames, frame => Assert.DoesNotContain(
                "\"isError\":true", frame.ToJsonString(), StringComparison.OrdinalIgnoreCase));

            var resultCall = Assert.Single(apiCalls, call => call.Method == "POST"
                && call.Path == $"/v1/tasks/{taskId:D}/subtasks/{ownSubtaskId:D}/result");
            var failCall = Assert.Single(apiCalls, call => call.Method == "POST"
                && call.Path == $"/v1/tasks/{taskId:D}/subtasks/{ownSubtaskId:D}/fail");
            Assert.Contains(ownSubtaskId.ToString("D"), resultCall.Body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(ownSubtaskId.ToString("D"), failCall.Body, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, apiCalls.Count(call => call.Method == "GET"
                && call.Path == $"/v1/tasks/{taskId:D}/pipeline"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActorReadOnlyAlwaysTool_IsCallableInsideRestrictedSubtaskScope()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var ownSubtaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_SUBTASK_ID", ownSubtaskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Actor"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            // The narrowed grant deliberately excludes task_pipeline_status, which
            // tools/list always advertises to an Actor.
            var pipeline = """{"subtasks":[{"id":"SUBTASK_ID","status":"InProgress","allowedMcpTools":["read_file","subtask_report_result"],"allowedPaths":[]}]}"""
                .Replace("SUBTASK_ID", ownSubtaskId.ToString("D"), StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pipeline, Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-actor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"task_pipeline_status","arguments":{}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);

            Assert.Single(frames);
            var response = frames[0].ToJsonString();
            Assert.DoesNotContain("\"isError\":true", response, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not allowed for this subtask", response, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_EmptySubtaskListExposesPlannerTools()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PIPELINE_ROLE", "Planner"),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"subtasks":[]}""", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            var toolsJson = frames[0]["result"]!["tools"]!.ToJsonString();
            Assert.Contains("task_create_subtask", toolsJson, StringComparison.Ordinal);
            Assert.Contains("context_compile", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("pipeline_start_actor", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("pipeline_launch_session", toolsJson, StringComparison.Ordinal);
            Assert.Contains("read_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("write_file", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("apply_patch", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("pipeline_approve", toolsJson, StringComparison.Ordinal);
            Assert.DoesNotContain("create_task", toolsJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_EmptySubtaskListWithoutPlannerRoleFailsClosed()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"subtasks":[]}""", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal("[]", frames[0]["result"]!["tools"]!.ToJsonString());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_MalformedPipelineResponseFailsClosed()
    {
        var taskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var env = McpEnvironment.Of(
            ("BEACON_TASK_ID", taskId.ToString("D")),
            ("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        using var http = new HttpClient(new StubApiHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"unexpected":[]}""", Encoding.UTF8, "application/json")
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, api, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Equal("[]", frames[0]["result"]!["tools"]!.ToJsonString());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ToolsList_IncludesWrite_AndNoShell_ThenExitsWhenStdinCloses()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            input.Position = 0;

            using var output = new MemoryStream();
            var code = await McpStdioServer.RunAsync(root, input, output);
            Assert.Equal(0, code);

            output.Position = 0;
            var listed = await ReadAllFramesAsync(output);
            Assert.Equal(2, listed.Count);
            var toolsJson = listed[1].ToJsonString();
            Assert.Contains("write_file", toolsJson, StringComparison.Ordinal);
            Assert.Contains("read_file", toolsJson, StringComparison.Ordinal);
            Assert.Contains("apply_patch", toolsJson, StringComparison.Ordinal);
            AssertNoShellOrExecTools(toolsJson);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ReadFile_PaginatesLargeFilesAndExplainsExactContinuation()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-read-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "large.md");
        var firstPageSize = ProjectBeacon.Application.Mcp.FileWorkspace.DefaultReadPageSize;
        var content = new string('x', firstPageSize) + "TAIL-CONTENT";
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"read_file","arguments":{"path":"large.md"}}}""");
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new
                {
                    name = "read_file",
                    arguments = new { path = "large.md", offset = firstPageSize, limit = firstPageSize }
                }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(3, frames.Count);

            var definition = frames[0].ToJsonString();
            Assert.Contains("offset", definition, StringComparison.Ordinal);
            Assert.Contains("limit", definition, StringComparison.Ordinal);

            var firstPage = ContentText(frames[1])!;
            Assert.Contains($"Character range: [0, {firstPageSize}) of {content.Length}", firstPage, StringComparison.Ordinal);
            Assert.Contains("[TRUNCATED", firstPage, StringComparison.Ordinal);
            Assert.Contains($"offset={firstPageSize}, limit={firstPageSize}", firstPage, StringComparison.Ordinal);
            Assert.DoesNotContain("TAIL-CONTENT", firstPage, StringComparison.Ordinal);

            var secondPage = ContentText(frames[2])!;
            Assert.Contains("[END OF FILE]", secondPage, StringComparison.Ordinal);
            Assert.Contains("TAIL-CONTENT", secondPage, StringComparison.Ordinal);
            Assert.DoesNotContain("[TRUNCATED", secondPage, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WriteFile_ThenParentEscape_IsError()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"write_file","arguments":{"path":"ok.txt","content":"yes"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"write_file","arguments":{"path":"../nope.txt","content":"bad"}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(2, frames.Count);
            Assert.DoesNotContain("\"isError\":true", frames[0].ToJsonString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(WorkspacePath.ParentSegmentNotAllowed, ContentText(frames[1]));
            Assert.True(File.Exists(Path.Combine(root, "ok.txt")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // TZ §13.6: an absolute path outside the assigned worktree (for example a foreign
    // AppData directory) must be rejected before any file system access, on every file tool.
    [Fact]
    public async Task FileTools_WithAbsoluteOutsidePath_AreRejected_AndNothingIsCreated()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // Stay on the root's drive so the version-source pre-check computes a relative path
        // deterministically; the boundary rejection itself is drive-independent.
        var outside = Path.Combine(
            Path.GetPathRoot(root)!,
            "beacon-absolute-escape-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "write_file", arguments = new { path = outside, content = "bad" } }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new { name = "read_file", arguments = new { path = outside } }
            }));
            WriteFrame(input, JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "apply_patch", arguments = new { path = outside, oldText = "a", newText = "b" } }
            }));
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(3, frames.Count);
            foreach (var frame in frames)
                Assert.Equal(WorkspacePath.RelativePathRequired, ContentText(frame));
            Assert.False(File.Exists(outside));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task IndexTools_AreListed_AndTreeSearchWork()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "app.cs"), "hello beacon\n");
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_tree","arguments":{}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search_code","arguments":{"query":"hello beacon"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"search_code","arguments":{"query":"no-such-token-xyz"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"get_changed_scope","arguments":{}}}""");
            input.Position = 0;

            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(5, frames.Count);

            var toolsJson = frames[0].ToJsonString();
            Assert.Contains("get_tree", toolsJson, StringComparison.Ordinal);
            Assert.Contains("search_code", toolsJson, StringComparison.Ordinal);
            Assert.Contains("get_changed_scope", toolsJson, StringComparison.Ordinal);
            AssertNoShellOrExecTools(toolsJson);

            var tree = frames[1].ToJsonString();
            Assert.Contains("# Tree (2 entries)", tree, StringComparison.Ordinal);
            Assert.Contains("src/", tree, StringComparison.Ordinal);
            Assert.Contains("app.cs", tree, StringComparison.Ordinal);
            Assert.DoesNotContain("\"isError\":true", tree, StringComparison.OrdinalIgnoreCase);

            var found = frames[2].ToJsonString();
            Assert.Contains("src/app.cs:1: hello beacon", found, StringComparison.Ordinal);
            Assert.DoesNotContain("\"isError\":true", found, StringComparison.OrdinalIgnoreCase);

            var none = frames[3].ToJsonString();
            Assert.Contains("No matches", none, StringComparison.Ordinal);
            Assert.DoesNotContain("\"isError\":true", none, StringComparison.OrdinalIgnoreCase);

            var changed = frames[4].ToJsonString();
            Assert.Contains("\"isError\":true", changed, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task HashRange_IsListed_AndReturnsBareHex()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "app.cs"), "alpha\nbeta\ngamma\n");
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"hash_range","arguments":{"path":"src/app.cs","startLine":1,"endLine":3}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"hash_range","arguments":{"path":"src/app.cs","startLine":2,"endLine":2}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"hash_range","arguments":{"path":"src/app.cs","startLine":1,"endLine":99}}}""");
            input.Position = 0;

            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(4, frames.Count);

            var toolsJson = frames[0].ToJsonString();
            Assert.Contains("hash_range", toolsJson, StringComparison.Ordinal);

            var full = frames[1].ToJsonString();
            Assert.DoesNotContain("\"isError\":true", full, StringComparison.OrdinalIgnoreCase);
            var hashText = frames[1]!["result"]!["content"]![0]!["text"]!.GetValue<string>()!;
            Assert.Matches("^[0-9a-f]{64}$", hashText);

            var single = frames[2].ToJsonString();
            Assert.DoesNotContain("\"isError\":true", single, StringComparison.OrdinalIgnoreCase);
            var singleHash = frames[2]!["result"]!["content"]![0]!["text"]!.GetValue<string>()!;
            Assert.Matches("^[0-9a-f]{64}$", singleHash);
            Assert.NotEqual(hashText, singleHash);

            var overflow = frames[3].ToJsonString();
            Assert.Contains("\"isError\":true", overflow, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task HashFileAndHashText_AreListedAndReturnExactUtf8Sha256()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-hash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        const string text = "# Proposed document\nExact UTF-8 bytes.\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(Path.Combine(root, "docs", "guide.md"), bytes);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"hash_file","arguments":{"path":"docs/guide.md"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"hash_text","arguments":{"content":"# Proposed document\nExact UTF-8 bytes.\n"}}}""");
            input.Position = 0;

            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(3, frames.Count);
            var advertised = frames[0]!.ToJsonString();
            Assert.Contains("hash_file", advertised, StringComparison.Ordinal);
            Assert.Contains("hash_text", advertised, StringComparison.Ordinal);

            var expected = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var fileHash = frames[1]!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            var textHash = frames[2]!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Equal(expected, fileHash);
            Assert.Equal(expected, textHash);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void McpToolSchemas_DeclareStringArrayItemsAndSubtaskGrantArrays()
    {
        var tools = McpStdioServer.Tools();
        JsonObject FindTool(string name) => tools.OfType<JsonObject>()
            .Single(tool => string.Equals(tool["name"]?.GetValue<string>(), name, StringComparison.Ordinal));

        var subtaskProperties = FindTool("task_create_subtask")["inputSchema"]!["properties"]!;
        foreach (var name in new[] { "allowedMcpTools", "allowedPaths", "optionalMcpTools" })
        {
            Assert.Equal("array", subtaskProperties[name]!["type"]!.GetValue<string>());
            Assert.Equal("string", subtaskProperties[name]!["items"]!["type"]!.GetValue<string>());
        }

        var modelFlags = FindTool("model_upsert")["inputSchema"]!["properties"]!["extraFlags"]!;
        Assert.Equal("string", modelFlags["items"]!["type"]!.GetValue<string>());
        var dependencies = FindTool("set_task_dependencies")["inputSchema"]!["properties"]!["dependentTaskIds"]!;
        Assert.Equal("string", dependencies["items"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void TaskCreateSubtask_ParsesStringArraysAndLegacyDelimitedValues()
    {
        var arrayArguments = JsonNode.Parse(
            """{"allowedMcpTools":["workspace_read","task_pipeline_status"]}""")!.AsObject();
        Assert.True(McpStdioServer.TryReadStringListArg(
            arrayArguments, "allowedMcpTools", out var values, out var error), error);
        Assert.Equal(new[] { "workspace_read", "task_pipeline_status" }, values);

        var legacyArguments = JsonNode.Parse(
            """{"allowedPaths":"src/,tests/"}""")!.AsObject();
        Assert.True(McpStdioServer.TryReadStringListArg(
            legacyArguments, "allowedPaths", out var legacyValues, out error), error);
        Assert.Equal(new[] { "src/", "tests/" }, legacyValues);

        var invalidArguments = JsonNode.Parse(
            """{"allowedMcpTools":["workspace_read",42]}""")!.AsObject();
        Assert.False(McpStdioServer.TryReadStringListArg(
            invalidArguments, "allowedMcpTools", out _, out error));
        Assert.Contains("only non-empty strings", error);
    }

    [Fact]
    public async Task ToolsList_IncludesFileAndPipelineTools()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            input.Position = 0;

            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            var toolsJson = frames[0].ToJsonString();

            var expected = new[]
            {
                "read_file", "write_file", "apply_patch", "get_tree", "search_code", "get_changed_scope",
                "model_bind", "model_status", "task_create_subtask",
                "subtask_report_result", "task_review_verdict", "task_pipeline_status"
            };
            foreach (var tool in expected)
                Assert.Contains(tool, toolsJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ControlPlaneTools_WithoutApiCredentials_ReturnError()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"model_status","arguments":{}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"model_bind","arguments":{"role":"actor","modelBackendId":"11111111-1111-1111-1111-111111111111"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"task_pipeline_status","arguments":{}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(3, frames.Count);
            foreach (var frame in frames)
            {
                var json = frame.ToJsonString();
                Assert.Contains("\"isError\":true", json, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("BEACON_API_URL and BEACON_API_TOKEN are required", json, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PipelineTools_WithoutApiCredentials_ReturnError()
    {
        var env = McpEnvironment.Of(("BEACON_PROJECT_ID", Guid.NewGuid().ToString("D")));
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"task_create_subtask","arguments":{"instructions":"do it"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"subtask_report_result","arguments":{"subtaskId":"11111111-1111-1111-1111-111111111111","diffRef":"refs/heads/x","summary":"done"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"task_review_verdict","arguments":{"verdict":"approve","note":"lgtm"}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"task_pipeline_status","arguments":{}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, null, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(4, frames.Count);
            foreach (var frame in frames)
            {
                var json = frame.ToJsonString();
                Assert.Contains("\"isError\":true", json, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("BEACON_API_URL and BEACON_API_TOKEN are required", json, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PartialApiCredentialsFailForControlPlaneButFileToolsRemainAvailable()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "hello.txt"), "file tools still work", TestContext.Current.CancellationToken);
        try
        {
            var env = McpEnvironment.Of(("BEACON_API_URL", "http://localhost:5083"));
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"model_status","arguments":{}}}""");
            WriteFrame(input, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"read_file","arguments":{"path":"hello.txt"}}}""");
            input.Position = 0;
            using var output = new MemoryStream();
            await McpStdioServer.RunAsync(root, input, output, null, env);
            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Equal(2, frames.Count);
            Assert.Contains("BEACON_API_URL and BEACON_API_TOKEN must both be set", frames[0].ToJsonString(), StringComparison.Ordinal);
            Assert.Contains("file tools still work", frames[1].ToJsonString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WriteFile_CannotModifyBeaconReleaseManifestEvenWithoutProjectApi()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-release-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".beacon"));
        var manifest = Path.Combine(root, ".beacon", "release.json");
        await File.WriteAllTextAsync(manifest, """{"releaseId":"server-owned"}""", TestContext.Current.CancellationToken);
        var env = McpEnvironment.Of(("BEACON_WORKSPACE_ROOT", root));
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"write_file","arguments":{"path":".beacon/release.json","content":"{}"}}}""");
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, null, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Contains("Beacon-managed release manifest", frames[0].ToJsonString(), StringComparison.Ordinal);
            Assert.Equal("""{"releaseId":"server-owned"}""", await File.ReadAllTextAsync(manifest, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WriteFile_FailsClosedWhenProjectVersionPolicyCannotBeRead()
    {
        var projectId = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-version-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "Directory.Build.props");
        await File.WriteAllTextAsync(file, "<Project />", TestContext.Current.CancellationToken);
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_WORKSPACE_ROOT", root));
        using var http = new HttpClient(new StubApiHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        http.BaseAddress = new Uri("https://beacon.test/");
        var api = new BeaconApiClient(http, env);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"write_file","arguments":{"path":"Directory.Build.props","content":"<Project><PropertyGroup><Version>9.9.9</Version></PropertyGroup></Project>"}}}""");
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Contains("could not be verified", frames[0].ToJsonString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("<Project />", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WriteFile_CannotModifyConfiguredVersionSource()
    {
        var projectId = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "beacon-mcp-version-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "Directory.Build.props");
        await File.WriteAllTextAsync(file, "<Project />", TestContext.Current.CancellationToken);
        var env = McpEnvironment.Of(
            ("BEACON_API_URL", "https://beacon.test/"),
            ("BEACON_API_TOKEN", "test-token"),
            ("BEACON_PROJECT_ID", projectId.ToString("D")),
            ("BEACON_WORKSPACE_ROOT", root));
        using var http = new HttpClient(new StubApiHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/v1/projects/{projectId:D}/version-policy", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"sources":[{"path":"Directory.Build.props","format":"Xml","selector":"//Version"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        {
            BaseAddress = new Uri("https://beacon.test/")
        };
        var api = new BeaconApiClient(http, env);
        try
        {
            using var input = new MemoryStream();
            WriteFrame(input, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"write_file","arguments":{"path":"Directory.Build.props","content":"<Project><PropertyGroup><Version>9.9.9</Version></PropertyGroup></Project>"}}}""");
            input.Position = 0;
            using var output = new MemoryStream();

            await McpStdioServer.RunAsync(root, input, output, api, env);

            output.Position = 0;
            var frames = await ReadAllFramesAsync(output);
            Assert.Single(frames);
            Assert.Contains("configured as a protected version source", frames[0].ToJsonString(), StringComparison.Ordinal);
            Assert.Equal("<Project />", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ConcurrentApiHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _activeModelRequests;
        private int _maxConcurrentModelRequests;

        public int MaxConcurrentModelRequests => Volatile.Read(ref _maxConcurrentModelRequests);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/v1/models")
            {
                var active = Interlocked.Increment(ref _activeModelRequests);
                int current;
                do
                {
                    current = Volatile.Read(ref _maxConcurrentModelRequests);
                    if (active <= current) break;
                } while (Interlocked.CompareExchange(ref _maxConcurrentModelRequests, active, current) != current);

                if (active >= 2)
                    _bothStarted.TrySetResult(true);
                try
                {
                    await _bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    await Task.Delay(10, cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                }
                finally
                {
                    Interlocked.Decrement(ref _activeModelRequests);
                }
            }

            if (request.RequestUri?.AbsolutePath == "/v1/models/proxy/status")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class StubApiHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responseFactory(request));
    }

    private static void WriteFrame(Stream stream, string json)
    {
        var body = Encoding.UTF8.GetBytes(json + "\n");
        stream.Write(body);
    }

    private static string? ContentText(JsonNode frame)
        => frame?["result"]?["content"]?[0]?["text"]?.GetValue<string>();

    private static async Task<List<JsonNode>> ReadAllFramesAsync(Stream stream)
    {
        var frames = new List<JsonNode>();
        var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null)
                return frames;
            if (line.Length == 0)
                continue;
            var node = JsonNode.Parse(line);
            if (node is not null)
                frames.Add(node);
        }
    }

    // Catalog guard: the tools list must not advertise shell/exec capabilities. A raw
    // "exec" substring check also trips on legitimate prose (the Executing pipeline
    // stage), so prose is checked whole-word and tool names are checked by substring.
    private static void AssertNoShellOrExecTools(string toolsJson)
    {
        Assert.DoesNotContain("shell", toolsJson, StringComparison.OrdinalIgnoreCase);
        Assert.False(Regex.IsMatch(toolsJson, @"(?i)\bexec\b"),
            "The tool catalog must not advertise exec-style capabilities.");
        var tools = JsonNode.Parse(toolsJson)?["result"]?["tools"]?.AsArray();
        Assert.NotNull(tools);
        Assert.All(tools!, tool =>
            Assert.DoesNotContain("exec", tool?["name"]?.GetValue<string>() ?? string.Empty,
                StringComparison.OrdinalIgnoreCase));
    }
}
