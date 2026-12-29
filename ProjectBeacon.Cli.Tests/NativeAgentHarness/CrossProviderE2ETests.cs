namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.ModelRuntime;

/// <summary>
/// TZ §9.1/§9.5/§10 cross-provider end-to-end: alternating turns over the real wire shapes
/// (OpenAI-compatible SSE and Anthropic Messages SSE) through the production provider dispatch
/// keep one shared history on both runtimes, pin each turn to its own provider, admit local
/// turns through the workstation scheduler, and never touch local admission for remote turns.
/// The provider HTTP is served by a loopback TCP server; the control plane is stubbed.
/// </summary>
public sealed class CrossProviderE2ETests
{
    private const string OpenAiStream = """
        data: {"choices":[{"delta":{"content":"openai-ok"},"finish_reason":"stop"}]}

        data: [DONE]

        """;

    private const string AnthropicStream = """
        event: message_start
        data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"anthropic-ok"}}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":5,"output_tokens":3}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlternatingProviderTurns_ShareOneHistory_OverRealWireShapes(bool useMaf)
    {
        await using var server = new WireServer();
        server.Start();
        var recorder = new RecordingModelSync();
        await using var harness = await Harness.CreateAsync(useMaf, server, recorder);
        var runtime = harness.Runtime;
        var session = await runtime.CreateSessionAsync("cross-provider", CancellationToken.None);

        // Local llama.cpp turn first: the scheduler must admit it like any other exclusive task.
        await runtime.SendPromptAsync(session, "first question", "beacon-local/model-a", CancellationToken.None);
        await FinishTurnAsync(runtime, session);
        await runtime.SendPromptAsync(session, "second question", "openai/gpt-5-mini", CancellationToken.None);
        await FinishTurnAsync(runtime, session);
        await runtime.SendPromptAsync(session, "third question", "anthropic/claude-test", CancellationToken.None);
        await FinishTurnAsync(runtime, session);
        // A prompt without a model reuses the session's last selection — the Anthropic turn.
        await runtime.SendPromptAsync(session, "fourth question", null, CancellationToken.None);
        await FinishTurnAsync(runtime, session);

        var requests = server.Requests;
        Assert.Equal(4, requests.Count);

        // Each turn reached the protocol adapter its connection row selected.
        Assert.EndsWith("/chat/completions", requests[0].Path, StringComparison.Ordinal);
        Assert.EndsWith("/chat/completions", requests[1].Path, StringComparison.Ordinal);
        Assert.EndsWith("/messages", requests[2].Path, StringComparison.Ordinal);
        Assert.EndsWith("/messages", requests[3].Path, StringComparison.Ordinal);

        // Per-turn pinning travels to the wire: the bare local slot name, the provider model ids.
        Assert.Equal("model-a", ReadModel(requests[0]));
        Assert.Equal("gpt-5-mini", ReadModel(requests[1]));
        Assert.Equal("claude-test", ReadModel(requests[2]));
        Assert.Equal("claude-test", ReadModel(requests[3]));

        // Protocol identity: the local slot carries no credentials, Bearer marks the
        // OpenAI-compatible connection, x-api-key plus the version header the Anthropic one.
        Assert.False(requests[0].Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer openai-key", requests[1].Headers["Authorization"]);
        Assert.Equal("anthropic-key", requests[2].Headers["x-api-key"]);
        Assert.Equal("2023-06-01", requests[2].Headers["anthropic-version"]);
        Assert.Equal("anthropic-key", requests[3].Headers["x-api-key"]);
        Assert.False(requests[1].Headers.ContainsKey("x-api-key"));

        // One shared history across protocols: the last request carries every user turn and the
        // assistant replies produced by both wire shapes.
        var lastBody = requests[3].Body;
        Assert.Contains("first question", lastBody, StringComparison.Ordinal);
        Assert.Contains("second question", lastBody, StringComparison.Ordinal);
        Assert.Contains("third question", lastBody, StringComparison.Ordinal);
        Assert.Contains("fourth question", lastBody, StringComparison.Ordinal);
        Assert.Contains("openai-ok", lastBody, StringComparison.Ordinal);
        Assert.Contains("anthropic-ok", lastBody, StringComparison.Ordinal);

        // TZ §10: the gateway schedules every turn, but only the local turn takes an exclusive
        // admission slot; remote turns run as Attached and reserve no local VRAM.
        Assert.Equal(4, recorder.Tasks.Count);
        Assert.Equal((ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive), recorder.Tasks[0]);
        Assert.All(recorder.Tasks.Skip(1), scheduled =>
        {
            Assert.Equal(ModelResidencyPolicy.Attached, scheduled.Residency);
            Assert.Equal(ModelWorkPriority.Interactive, scheduled.Priority);
        });
        var admission = Assert.Single(recorder.Requests);
        Assert.Equal(ModelResidencyPolicy.Exclusive, admission);
    }

    [Theory]
    [InlineData(false, "openai/gpt-5-mini")]
    [InlineData(true, "openai/gpt-5-mini")]
    [InlineData(false, "anthropic/claude-test")]
    [InlineData(true, "anthropic/claude-test")]
    public async Task ProviderRejections_NormalizeToTheSameTurnErrorShape(bool useMaf, string model)
    {
        await using var server = new WireServer { FailWith = 400 };
        server.Start();
        var recorder = new RecordingModelSync();
        await using var harness = await Harness.CreateAsync(useMaf, server, recorder);
        var runtime = harness.Runtime;
        var session = await runtime.CreateSessionAsync("provider-rejection", CancellationToken.None);

        await runtime.SendPromptAsync(session, "doomed", model, CancellationToken.None);

        var status = await WaitEndedAsync(runtime, session);
        Assert.NotNull(status);
        // §9.5: a provider rejection ends the turn with the normalized provider error on both
        // runtimes and both wire shapes — never a hang and never a silent success.
        Assert.False(string.Equals(status!.Finish, "stop", StringComparison.Ordinal));
        Assert.Contains("HTTP 400", status.Error ?? string.Empty, StringComparison.Ordinal);
        // A remote rejection never touches local admission.
        var task = Assert.Single(recorder.Tasks);
        Assert.Equal(ModelResidencyPolicy.Attached, task.Residency);
        Assert.Empty(recorder.Requests);
    }

    private static string ReadModel(RecordedRequest request) =>
        JsonNode.Parse(request.Body)!["model"]!.GetValue<string>();

    private static async Task<AgentTurnStatus?> WaitEndedAsync(IBeaconAgentRuntime runtime, string sessionId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        AgentTurnStatus? status = null;
        while (DateTime.UtcNow < deadline)
        {
            status = await runtime.GetTurnStatusAsync(sessionId, CancellationToken.None);
            if (status is { Ended: true })
                return status;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The agent turn did not finish before the test deadline.");
    }

    private static async Task FinishTurnAsync(IBeaconAgentRuntime runtime, string sessionId)
    {
        var status = await WaitEndedAsync(runtime, sessionId);
        if (!string.Equals(status!.Finish, "stop", StringComparison.Ordinal))
            throw new InvalidOperationException($"The turn did not complete: finish={status.Finish}, error={status.Error}.");
    }

    private static IReadOnlyList<RuntimeModelSpec> LocalModelSpecs() =>
        [RuntimeModelSpec.FromLegacy(new ModelSpec("model-a", "llama-server -m a.gguf", 0, 300, []))];

    private sealed record RecordedRequest(
        string Path,
        IReadOnlyDictionary<string, string> Headers,
        string Body);

    /// <summary>
    /// Serves the two provider wire shapes on a loopback TCP port. Only chat paths are recorded;
    /// any other path (for example the local context-window probe) gets a plain 404.
    /// </summary>
    private sealed class WireServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private Task _loop = Task.CompletedTask;

        internal int Port { get; private set; }
        internal List<RecordedRequest> Requests { get; } = [];
        internal int FailWith { get; set; }

        internal void Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }

                try
                {
                    await HandleAsync(client);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ArgumentException)
                {
                    // A broken test client must not kill the server loop.
                }
                finally
                {
                    client.Dispose();
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            string? line;
            var requestLine = string.Empty;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var first = true;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                if (line.Length == 0)
                    break;
                if (first)
                {
                    requestLine = line;
                    first = false;
                    continue;
                }
                var split = line.IndexOf(':');
                if (split > 0)
                    headers[line[..split].Trim()] = line[(split + 1)..].Trim();
            }

            var path = requestLine.Split(' ')[1];
            if (!path.EndsWith("/chat/completions", StringComparison.Ordinal)
                && !path.EndsWith("/messages", StringComparison.Ordinal))
            {
                await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }

            var contentLength = headers.TryGetValue("Content-Length", out var length) && int.TryParse(length, out var parsed)
                ? parsed
                : 0;
            var body = contentLength > 0 ? await ReadExactAsync(reader, contentLength) : string.Empty;
            Requests.Add(new RecordedRequest(path, headers, body));

            if (FailWith != 0)
            {
                await WriteAsync(stream,
                    $"HTTP/1.1 {FailWith} Rejected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }

            var payload = path.EndsWith("/messages", StringComparison.Ordinal) ? AnthropicStream : OpenAiStream;
            var bytes = Encoding.UTF8.GetBytes(payload);
            await WriteAsync(stream,
                $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
        }

        private static async Task<string> ReadExactAsync(StreamReader reader, int count)
        {
            var buffer = new char[count];
            var read = 0;
            while (read < count)
            {
                var got = await reader.ReadAsync(buffer.AsMemory(read, count - read));
                if (got == 0)
                    break;
                read += got;
            }
            return new string(buffer, 0, read);
        }

        private static Task WriteAsync(Stream stream, string value) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(value)).AsTask();

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class RecordingModelSync : IDaemonModelSync
    {
        internal List<(ModelResidencyPolicy Residency, ModelWorkPriority Priority)> Tasks { get; } = [];
        internal List<ModelResidencyPolicy> Requests { get; } = [];

        public Task RunModelTaskAsync(
            ModelResidencyPolicy residency,
            ModelWorkPriority priority,
            Func<IModelTaskLease, Task> action,
            CancellationToken ct)
        {
            Tasks.Add((residency, priority));
            return action(NoopModelTaskLease.Instance);
        }

        public Task RunModelRequestAsync(
            Func<ModelResidencyPolicy> getResidency,
            Func<Task> action,
            CancellationToken ct)
        {
            Requests.Add(getResidency());
            return action();
        }

        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => action();
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncNowAsync(CancellationToken ct) => Task.CompletedTask;
        public void Release() { }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _temp = Path.Combine(
            Path.GetTempPath(), "beacon-cross-provider-" + Guid.NewGuid().ToString("N"));
        private readonly HttpClient _control;
        private readonly ClientModelRuntime _modelRuntime = new() { SkipRealProcess = true };

        private Harness(bool useMaf, WireServer server, IDaemonModelSync modelSync)
        {
            _control = new HttpClient(new ConnectionStubHandler(server.Port))
            {
                BaseAddress = new Uri("https://beacon.test/")
            };
            Runtime = useMaf
                ? new MafAgentRuntime(_control, _modelRuntime, modelSync, LoadSettings)
                : new NativeAgentRuntime(_control, _modelRuntime, modelSync, LoadSettings);
        }

        internal static async Task<Harness> CreateAsync(bool useMaf, WireServer server, IDaemonModelSync modelSync)
        {
            var harness = new Harness(useMaf, server, modelSync);
            // The local slot lives on the wire server's port so the production local-model
            // dispatch (exclusive residency, loopback base URL) resolves to the test endpoint.
            await harness._modelRuntime.TickAsync(LocalModelSpecs(), server.Port, CancellationToken.None);
            return harness;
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

    /// <summary>Answers the provider-connections lookup with one OpenAI-compatible and one Anthropic connection.</summary>
    private sealed class ConnectionStubHandler : HttpMessageHandler
    {
        private readonly int _port;

        internal ConnectionStubHandler(int port) => _port = port;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = $$"""
                {"value":[
                  {"providerId":"openai","baseUrl":"http://127.0.0.1:{{_port}}/v1","apiKey":"openai-key"},
                  {"providerId":"anthropic","protocol":"AnthropicMessages","baseUrl":"http://127.0.0.1:{{_port}}/v1","apiKey":"anthropic-key"}
                ]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}