using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;

public sealed class DaemonChatSessionTests : IAsyncLifetime
{
    private readonly List<CapturedPost> _posts = [];
    private readonly HttpClient _http;
    private readonly ClientModelRuntime _modelRuntime;
    private readonly string _dir;

    public DaemonChatSessionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "beacon-dcs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        _http = new HttpClient(new CapturingHandler(_posts)) { BaseAddress = new Uri("http://localhost/") };
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _modelRuntime.DisposeAsync();
        _http.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task Prompt_SendsProjectHeaderOnPartsAndIdle()
    {
        var chatId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        await RunPromptAsync(JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            projectId,
            text = "hello",
            model = (string?)null
        }));

        var part = _posts.Single(p => p.Path == $"/v1/chat/sessions/{chatId}/parts");
        Assert.Equal(projectId.ToString(), part.ProjectHeader);
        var idle = _posts.Single(p => p.Path == $"/v1/chat/sessions/{chatId}/idle");
        Assert.Equal(projectId.ToString(), idle.ProjectHeader);
    }

    [Fact]
    public async Task Prompt_AppliesPersistedAgentModeBeforeSending()
    {
        var chatId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var runtime = new AgentSwitchRuntime();
        var chat = BuildSession(runtime);

        var (ok, _, error) = await chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            projectId,
            text = "outline the changes",
            model = (string?)null,
            agentMode = "plan"
        }), CancellationToken.None);

        Assert.True(ok, error);
        Assert.Equal("plan", runtime.SwitchedAgent);
        Assert.Equal("plan", runtime.AgentAtPrompt);
    }

    [Fact]
    public async Task Prompt_WithoutProject_OmitsHeader()
    {
        var chatId = Guid.NewGuid();
        await RunPromptAsync(JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            text = "hello",
            model = (string?)null
        }));

        Assert.NotEmpty(_posts);
        Assert.All(_posts, p => Assert.Null(p.ProjectHeader));
    }

    [Fact]
    public async Task Prompt_PublishesStreamedSnapshotThenFinalPartOnSameKey()
    {
        var chatId = Guid.NewGuid();
        var timing = new DaemonTiming
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromMilliseconds(1),
            DelayAsync = (_, ct) => Task.CompletedTask
        };
        var runtime = new FinalPartRuntime();
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);
        var (ok, _, error) = await chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            text = "hello",
            model = (string?)null
        }), CancellationToken.None);
        Assert.True(ok, error);

        var partPosts = _posts.Where(p => p.Path == $"/v1/chat/sessions/{chatId}/parts").ToList();
        Assert.Equal(2, partPosts.Count);
        using var streamed = JsonDocument.Parse(partPosts[0].Body!);
        Assert.Equal("Hel", streamed.RootElement.GetProperty("body").GetString());
        Assert.Equal("m1:text:0", streamed.RootElement.GetProperty("externalId").GetString());
        Assert.False(streamed.RootElement.GetProperty("complete").GetBoolean());
        using var final = JsonDocument.Parse(partPosts[1].Body!);
        Assert.Equal("hello", final.RootElement.GetProperty("body").GetString());
        Assert.Equal("m1:text:0", final.RootElement.GetProperty("externalId").GetString());
        Assert.True(final.RootElement.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task Prompt_PublishesIncompleteToolPartAndUpdatesItWhenComplete()
    {
        var chatId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var runtime = new ToolLifecycleRuntime();
        var timing = new DaemonTiming
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromSeconds(5),
            DelayAsync = (_, ct) => Task.CompletedTask
        };
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime), new StubModelSync(), new StubState(), timing);
        var (ok, _, error) = await chat.PromptAsync(
            _dir,
            JsonSerializer.Serialize(new
            {
                chatSessionId = chatId,
                externalSessionId = "native-session-1",
                projectId,
                text = "run a tool",
                model = (string?)null
            }),
            CancellationToken.None);
        Assert.True(ok, error);
        var posts = _posts.Where(p => p.Path == $"/v1/chat/sessions/{chatId}/parts").ToList();
        Assert.Equal(2, posts.Count);
        using var started = JsonDocument.Parse(posts[0].Body!);
        using var completed = JsonDocument.Parse(posts[1].Body!);
        Assert.Equal("tool-1", started.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("running", started.RootElement.GetProperty("toolStatus").GetString());
        Assert.False(started.RootElement.GetProperty("complete").GetBoolean());
        Assert.Equal("tool-1", completed.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("completed", completed.RootElement.GetProperty("toolStatus").GetString());
        Assert.True(completed.RootElement.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task Prompt_PostsSessionUsageBeforeIdle()
    {
        var chatId = Guid.NewGuid();
        await RunPromptAsync(JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            text = "hello",
            model = (string?)null,
            contextLimit = 65536
        }));

        var usage = _posts.Single(p => p.Path == $"/v1/chat/sessions/{chatId}/usage");
        using var doc = JsonDocument.Parse(usage.Body!);
        Assert.Equal(1, doc.RootElement.GetProperty("promptTokens").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("completionTokens").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("assistantMessages").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("totalCost").GetDouble());
        Assert.Equal(2.5, doc.RootElement.GetProperty("generationSeconds").GetDouble());
        Assert.Equal(65536, doc.RootElement.GetProperty("contextLimit").GetInt32());
        // The usage report lands before the idle marker so the UI shows totals as soon as idle arrives.
        var idle = _posts.Single(p => p.Path == $"/v1/chat/sessions/{chatId}/idle");
        Assert.True(_posts.IndexOf(usage) < _posts.IndexOf(idle));
    }

    [Fact]
    public async Task Prompt_StayAwakeUntilMaxDurationWhenNoPartsArrive()
    {
        var chatId = Guid.NewGuid();
        var clock = new ManualTimeProvider();
        var runtime = new SilentRuntime();
        var timing = new DaemonTiming(clock)
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromMilliseconds(1),
            ChatMaxDuration = TimeSpan.FromMilliseconds(10),
            DelayAsync = (delay, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                clock.Advance(delay);
                return Task.CompletedTask;
            }
        };
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);
        var (ok, result, error) = await chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            text = "hello",
            model = (string?)null
        }), CancellationToken.None);
        Assert.True(ok, error);
        // The quiet timeout must not close a turn that has no assistant part yet: the
        // shared active-time budget stopped it after the baseline and ten 1ms polls.
        Assert.Contains(@"""interrupted"":true", result!);
        Assert.Equal(11, runtime.StatusCalls);
        Assert.DoesNotContain(_posts, x => x.Path == $"/v1/chat/sessions/{chatId}/parts");
        Assert.Single(_posts, x => x.Path == $"/v1/chat/sessions/{chatId}/idle");
    }

    [Fact]
    public async Task Prompt_StopsAtActiveBudgetWhenStatusPollingConsumesTheRemainingTime()
    {
        var clock = new ManualTimeProvider();
        var runtime = new SlowStatusRuntime(clock);
        var timing = new DaemonTiming(clock)
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromHours(1),
            ChatMaxDuration = TimeSpan.FromSeconds(10),
            DelayAsync = (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }
        };
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);

        var (ok, result, error) = await chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = Guid.NewGuid(),
            externalSessionId = "native-session-slow-poll",
            text = "continue while the tool call is running",
            model = (string?)null
        }), CancellationToken.None);

        Assert.True(ok, error);
        using var resultDocument = JsonDocument.Parse(result!);
        Assert.True(resultDocument.RootElement.GetProperty("interrupted").GetBoolean());
        Assert.Equal(10, runtime.RemainingAtPromptStart);
        Assert.Equal(4, runtime.ActiveStatusCalls);
        Assert.Equal(5, runtime.StatusCalls); // one baseline read plus four active polls
        Assert.Equal(1, runtime.AbortCalls);
    }

    [Fact]
    public async Task Abort_CancelsActivePromptWithoutMarkingItIdle()
    {
        var chatId = Guid.NewGuid();
        var runtime = new BlockingRuntime();
        var chat = BuildSession(runtime);
        var promptTask = chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            text = "keep working",
            model = (string?)null
        }), CancellationToken.None);

        await runtime.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var (abortOk, _, abortError) = await chat.AbortAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1"
        }), CancellationToken.None);
        Assert.True(abortOk, abortError);

        var (promptOk, _, _) = await promptTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(promptOk);
        Assert.DoesNotContain(_posts, post => post.Path == $"/v1/chat/sessions/{chatId}/idle");
        Assert.True(runtime.AbortCalls > 0);
    }

    [Fact]
    public async Task Prompt_KeepsSessionStreamingUntilAnEndedTurnFormIsAnswered()
    {
        var chatId = Guid.NewGuid();
        var runtime = new LateEndRuntime();
        var timing = new DaemonTiming
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromSeconds(10),
            DelayAsync = (delay, ct) => Task.Delay(delay, ct)
        };
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);
        var promptTask = chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            text = "hello",
            model = (string?)null
        }), CancellationToken.None);

        // The runtime reports its provider response as ended, but the ask_user tool call
        // is still awaiting the human. The daemon must not mark the ChatSession idle yet.
        await runtime.EndedWhileWaiting.Task.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(promptTask.IsCompleted);
        Assert.DoesNotContain(_posts, post => post.Path == $"/v1/chat/sessions/{chatId}/idle");

        var (replyOk, _, replyError) = await chat.ReplyFormAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1",
            formId = "f1",
            answerJson = """{"choice":"continue"}"""
        }), CancellationToken.None);
        Assert.True(replyOk, replyError);

        // First status after the reply is deliberately stale Ended=true. It must not
        // complete the prompt until the runtime reports that the tool continuation resumed.
        await runtime.StaleEndedAfterReply.Task.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        runtime.AllowStaleStatus.TrySetResult(true);
        await runtime.ResumedAfterReply.Task.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(promptTask.IsCompleted);
        Assert.DoesNotContain(_posts, post => post.Path == $"/v1/chat/sessions/{chatId}/idle");
        runtime.AllowFinalEnd.TrySetResult(true);

        var (ok, _, error) = await promptTask.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.True(ok, error);

        // The same form is surfaced repeatedly while pending but is persisted only once.
        var questionPosts = _posts
            .Where(x => x.Path == $"/v1/chat/sessions/{chatId}/parts" && x.Body!.Contains("question"))
            .ToList();
        Assert.Single(questionPosts);
        using var doc = JsonDocument.Parse(questionPosts[0].Body!);
        Assert.Equal("form:f1", doc.RootElement.GetProperty("externalId").GetString());
        Assert.True(doc.RootElement.GetProperty("complete").GetBoolean());
        using var body = JsonDocument.Parse(doc.RootElement.GetProperty("body").GetString()!);
        Assert.Equal("f1", body.RootElement.GetProperty("id").GetString());
        Assert.Equal("Pick an option", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("string", body.RootElement.GetProperty("fields")[0].GetProperty("type").GetString());
        Assert.True(_posts.IndexOf(questionPosts[0]) < _posts.IndexOf(
            _posts.Single(x => x.Path == $"/v1/chat/sessions/{chatId}/idle")));
    }

    [Fact]
    public async Task PromptBudgetTracksActiveWorkButExcludesPendingFormWaits()
    {
        var clock = new ManualTimeProvider();
        var runtime = new BudgetProbeRuntime(clock);
        var timing = new DaemonTiming(clock)
        {
            ChatPollInterval = TimeSpan.FromSeconds(60),
            ChatIdleTimeout = TimeSpan.FromMinutes(5),
            ChatMaxDuration = TimeSpan.FromMinutes(10),
            DelayAsync = (delay, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                clock.Advance(delay);
                return Task.CompletedTask;
            }
        };
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);
        var (ok, result, error) = await chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = Guid.NewGuid(),
            externalSessionId = "native-session-budget",
            text = "inspect, ask a question and continue",
            model = (string?)null
        }), CancellationToken.None);

        Assert.True(ok, error);
        using var resultDocument = JsonDocument.Parse(result!);
        Assert.False(resultDocument.RootElement.GetProperty("interrupted").GetBoolean());
        Assert.Equal(600, runtime.RemainingAtPromptStart);
        Assert.Equal(570, runtime.RemainingAfterInitialWork);
        Assert.Equal(570, runtime.RemainingAfterDirectUserWait);

        // Two 60-second polling intervals happen while the same form is pending, and
        // the additional two minutes before the first poll are excluded by the direct callback.
        // Neither the budget values observed by the active turn nor the resumed model
        // request lose those 120 seconds. The final 60-second interval is active work.
        Assert.Equal(new int?[] { 570, 570, 570, 510 }, runtime.RemainingAtStatusChecks);
        Assert.Equal(2, runtime.PendingFormPolls);
        Assert.Single(_posts, post =>
            post.Path.EndsWith("/parts", StringComparison.Ordinal)
            && post.Body?.Contains("\"question\"", StringComparison.Ordinal) == true);
        Assert.Single(_posts, post => post.Path.EndsWith("/idle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SwitchAgent_UsesNativeRuntimeCapability()
    {
        var runtime = new AgentSwitchRuntime();
        var chat = BuildSession(runtime);
        var (ok, result, error) = await chat.SwitchAgentAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1",
            chatSessionId = Guid.NewGuid(),
            projectId = Guid.NewGuid(),
            agent = "plan"
        }), CancellationToken.None);

        Assert.True(ok, error);
        Assert.Equal("{}", result);
        Assert.Equal("plan", runtime.SwitchedAgent);
    }

    [Fact]
    public async Task SwitchAgent_MissingAgent_Rejected()
    {
        var chat = BuildSession();
        var (ok, _, error) = await chat.SwitchAgentAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1",
            agent = (string?)null
        }), CancellationToken.None);
        Assert.False(ok);
        Assert.Equal("externalSessionId and agent are required.", error);
    }

    [Fact]
    public async Task SwitchAgent_RuntimeFailurePostsErrorPart()
    {
        var chatId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var runtime = new AgentSwitchRuntime { FailSwitch = true };
        var chat = BuildSession(runtime);
        var (ok, _, error) = await chat.SwitchAgentAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1",
            chatSessionId = chatId,
            projectId,
            agent = "plan"
        }), CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("Selected agent is unavailable", error);
        var part = _posts.Single(x => x.Path == $"/v1/chat/sessions/{chatId}/parts");
        Assert.Equal(projectId.ToString(), part.ProjectHeader);
        using var doc = JsonDocument.Parse(part.Body!);
        Assert.Equal("error", doc.RootElement.GetProperty("kind").GetString());
        Assert.StartsWith("agent:", doc.RootElement.GetProperty("externalId").GetString());
        Assert.Contains("Selected agent is unavailable", doc.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task ReplyForm_ReportsAlreadySettledByNativeRuntime()
    {
        var runtime = new AgentSwitchRuntime();
        var chat = BuildSession(runtime);
        var (ok, result, error) = await chat.ReplyFormAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1",
            formId = "f1",
            answerJson = JsonSerializer.Serialize(new { choice = "b" })
        }), CancellationToken.None);

        Assert.True(ok, error);
        Assert.Contains("alreadySettled", result!);
        Assert.Contains("true", result!);
    }

    [Fact]
    public async Task ReplyForm_MissingPayload_Rejected()
    {
        var chat = BuildSession();
        var (ok, _, error) = await chat.ReplyFormAsync(JsonSerializer.Serialize(new
        {
            externalSessionId = "native-session-1",
            formId = (string?)null,
            answerJson = (string?)null
        }), CancellationToken.None);
        Assert.False(ok);
        Assert.Equal("externalSessionId, formId, and answerJson are required.", error);
    }

    [Fact]
    public async Task Prompt_SurfacesHarnessEventsAsToolParts()
    {
        var chatId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var runtime = new HarnessTelemetryRuntime();
        var chat = BuildSession(runtime);

        var (ok, _, error) = await chat.PromptAsync(_dir, JsonSerializer.Serialize(new
        {
            chatSessionId = chatId,
            externalSessionId = "native-session-1",
            projectId,
            text = "hello",
            model = (string?)null
        }), CancellationToken.None);
        Assert.True(ok, error);

        var harnessPosts = 0;
        string? tool = null;
        string? body = null;
        string? externalId = null;
        string? projectHeader = null;
        foreach (var post in _posts.Where(p => p.Path == $"/v1/chat/sessions/{chatId}/parts"))
        {
            using var doc = JsonDocument.Parse(post.Body!);
            var root = doc.RootElement;
            if (!string.Equals(root.GetProperty("kind").GetString(), "tool", StringComparison.Ordinal))
                continue;
            harnessPosts++;
            tool = root.GetProperty("tool").GetString();
            body = root.GetProperty("body").GetString();
            externalId = root.GetProperty("externalId").GetString();
            projectHeader = post.ProjectHeader;
        }

        Assert.Equal(1, harnessPosts);
        Assert.Equal("compaction", tool);
        Assert.Contains("summarized 6 messages", body);
        Assert.StartsWith("harness:", externalId);
        Assert.Equal(projectId.ToString(), projectHeader);
    }

    private DaemonDependencies NewDependencies(IAgentRuntime runtime)
        => new(_http, _modelRuntime, () => new WorkstationSettings(), _ => runtime);

    private DaemonChatSession BuildSession(IAgentRuntime? suppliedRuntime = null)
    {
        var runtime = suppliedRuntime ?? new StubRuntime();
        var timing = new DaemonTiming
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromMilliseconds(1),
            DelayAsync = (_, ct) => Task.CompletedTask
        };
        return new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);
    }

    private async Task RunPromptAsync(string payload)
    {
        var runtime = new StubRuntime();
        var timing = new DaemonTiming
        {
            ChatPollInterval = TimeSpan.FromMilliseconds(1),
            ChatIdleTimeout = TimeSpan.FromMilliseconds(1),
            DelayAsync = (_, ct) => Task.CompletedTask
        };
        var chat = new DaemonChatSession(
            NewDependencies(runtime),
            new StubGate(runtime),
            new StubModelSync(),
            new StubState(),
            timing);
        var (ok, _, error) = await chat.PromptAsync(_dir, payload, CancellationToken.None);
        Assert.True(ok, error);
    }

    private sealed record CapturedPost(string Method, string Path, string? ProjectHeader, string? Body);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<CapturedPost> _posts;

        public CapturingHandler(List<CapturedPost> posts) => _posts = posts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            _posts.Add(new CapturedPost(request.Method.Method, request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("X-Project-Id", out var values) ? string.Join(",", values) : null, body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private class StubRuntime : IAgentRuntime
    {
        private int _statusCalls;

        public Task<string> CreateSessionAsync(string title, CancellationToken ct) => Task.FromResult("native-session-1");

        public virtual Task SendPromptAsync(string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null) => Task.CompletedTask;

        public virtual async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new AgentMessagePart("assistant", "text", "hello", "p1");
        }

        // The first call is the pre-prompt baseline; later calls report a new finished message.
        public virtual Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<AgentTurnStatus?>(Interlocked.Increment(ref _statusCalls) == 1
                ? new AgentTurnStatus(true, "stop", null, "m1")
                : new AgentTurnStatus(true, "stop", null, "m2"));

        public Task AbortAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(1, 1, 1, 0, 2.5));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class HarnessTelemetryRuntime : StubRuntime, IAgentHarnessTelemetry
    {
        private IReadOnlyList<AgentHarnessTelemetryEvent> _events = [];

        public override async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(
            string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            // The runtime records context telemetry while the turn streams; the daemon must
            // surface it as a tool part instead of leaving the pause unexplained.
            _events =
            [
                new AgentHarnessTelemetryEvent(
                    "compaction",
                    "about 3000 of 8192 tokens used; summarized 6 messages and kept 2",
                    DateTimeOffset.UtcNow)
            ];
            await Task.CompletedTask;
            yield return new AgentMessagePart("assistant", "text", "hello", "p1");
        }

        public Task<IReadOnlyList<AgentHarnessTelemetryEvent>> ReadHarnessEventsAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(_events);
    }

    private sealed class AgentSwitchRuntime : StubRuntime, IAgentRuntimeCapabilities
    {
        public string? SwitchedAgent { get; private set; }
        public string? AgentAtPrompt { get; private set; }
        public bool SupportsForms => true;
        public bool SupportsAgentSwitch => true;
        public bool FailSwitch { get; init; }
        public bool SupportsReasoningEffort => true;
        public bool SupportsLiveDeltas => false;

        public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
            => Task.FromResult(new AgentRuntimeReadiness(true, null, workingDirectory));

        public Task StreamTextAsync(
            string sessionId,
            Func<string, string, int, string, CancellationToken, Task> onDelta,
            CancellationToken ct)
            => Task.CompletedTask;

        public Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AgentRuntimeForm>>([]);

        public Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct)
            => Task.FromResult(false);

        public Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct)
        {
            if (FailSwitch)
                throw new InvalidOperationException("Selected agent is unavailable.");
            SwitchedAgent = agent;
            return Task.CompletedTask;
        }

        public Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct)
            => Task.FromResult<int?>(null);

        public override Task SendPromptAsync(
            string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null)
        {
            AgentAtPrompt = SwitchedAgent;
            return base.SendPromptAsync(sessionId, text, model, ct, controls);
        }
    }

    private sealed class BlockingRuntime : IAgentRuntime
    {
        private int _statusCalls;
        private int _abortCalls;
        public TaskCompletionSource<bool> PromptStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AbortCalls => Volatile.Read(ref _abortCalls);

        public Task<string> CreateSessionAsync(string title, CancellationToken ct) => Task.FromResult("native-session-1");

        public Task SendPromptAsync(string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null)
        {
            PromptStarted.TrySetResult(true);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _statusCalls) == 1)
                return new AgentTurnStatus(true, "stop", null, "baseline");
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        }

        public Task AbortAsync(string sessionId, CancellationToken ct)
        {
            Interlocked.Increment(ref _abortCalls);
            return Task.CompletedTask;
        }

        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(0, 0, 0, 0));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ToolLifecycleRuntime : StubRuntime
    {
        private int _streamCalls;
        private int _statusCalls;
        public override async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var complete = Interlocked.Increment(ref _streamCalls) > 1;
            yield return new AgentMessagePart("assistant", "tool", "", "tool-1", complete,
                "shell", complete ? "completed" : "running", "dotnet test", complete ? "passed" : null);
        }
        public override Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _statusCalls);
            return Task.FromResult<AgentTurnStatus?>(call < 3
                ? new AgentTurnStatus(false, null, null, "m1")
                : new AgentTurnStatus(true, "stop", null, "m2"));
        }
    }

    private sealed class FinalPartRuntime : StubRuntime, IAgentRuntimeCapabilities
    {
        public bool SupportsForms => false;
        public bool SupportsAgentSwitch => false;
        public bool SupportsReasoningEffort => true;
        public bool SupportsLiveDeltas => true;

        public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
            => Task.FromResult(new AgentRuntimeReadiness(true, null, workingDirectory));

        public Task StreamTextAsync(
            string sessionId,
            Func<string, string, int, string, CancellationToken, Task> onDelta,
            CancellationToken ct)
            => onDelta("text", "m1", 0, "Hel", ct);

        public Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AgentRuntimeForm>>([]);

        public Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct)
            => Task.FromResult(false);

        public Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct) => Task.CompletedTask;
        public Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct) => Task.FromResult<int?>(null);

        public override async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new AgentMessagePart("assistant", "text", "hello", "m1:text:0");
        }
    }

    /// <summary>No parts and no turn status ever: only the max duration may end the prompt.</summary>
    private sealed class SilentRuntime : IAgentRuntime
    {
        public int StatusCalls;

        public Task<string> CreateSessionAsync(string title, CancellationToken ct) => Task.FromResult("native-session-1");

        public Task SendPromptAsync(string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null) => Task.CompletedTask;

        public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
        {
            Interlocked.Increment(ref StatusCalls);
            return Task.FromResult<AgentTurnStatus?>(null);
        }

        public Task AbortAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(0, 0, 0, 0));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Simulates long-running tool/API work during each active daemon poll.</summary>
    private sealed class SlowStatusRuntime(ManualTimeProvider clock) : IAgentRuntime
    {
        private int _statusCalls;
        private int _activeStatusCalls;
        private int _abortCalls;

        public int? RemainingAtPromptStart { get; private set; }
        public int StatusCalls => Volatile.Read(ref _statusCalls);
        public int ActiveStatusCalls => Volatile.Read(ref _activeStatusCalls);
        public int AbortCalls => Volatile.Read(ref _abortCalls);

        public Task<string> CreateSessionAsync(string title, CancellationToken ct)
            => Task.FromResult("native-session-slow-poll");

        public Task SendPromptAsync(
            string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null)
        {
            RemainingAtPromptStart = controls?.ChatTurnRemainingSecondsProvider?.Invoke();
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(
            string sessionId,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _statusCalls);
            if (call > 1)
            {
                Interlocked.Increment(ref _activeStatusCalls);
                clock.Advance(TimeSpan.FromSeconds(3));
            }
            return Task.FromResult<AgentTurnStatus?>(null);
        }

        public Task AbortAsync(string sessionId, CancellationToken ct)
        {
            Interlocked.Increment(ref _abortCalls);
            return Task.CompletedTask;
        }

        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(0, 0, 0, 0));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The turn ends on the 10th status call (poll i=8), so the form polls at i=0 and
    /// i=8 both see the pending form and the second must dedupe it.</summary>
    private sealed class LateEndRuntime : IAgentRuntime, IAgentRuntimeCapabilities
    {
        private int _formAnswered;
        private int _postAnswerStatusCalls;
        public int StatusCalls;
        public TaskCompletionSource<bool> EndedWhileWaiting { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> StaleEndedAfterReply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowStaleStatus { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ResumedAfterReply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowFinalEnd { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SupportsForms => true;
        public bool SupportsAgentSwitch => false;
        public bool SupportsReasoningEffort => true;
        public bool SupportsLiveDeltas => false;

        public Task<string> CreateSessionAsync(string title, CancellationToken ct) => Task.FromResult("native-session-1");
        public Task SendPromptAsync(string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null) => Task.CompletedTask;

        public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref StatusCalls);
            if (Volatile.Read(ref _formAnswered) == 0 && n >= 10)
            {
                EndedWhileWaiting.TrySetResult(true);
                return new AgentTurnStatus(true, "stop", null, "m2");
            }
            if (Volatile.Read(ref _formAnswered) == 0)
                return new AgentTurnStatus(false, null, null, "m1");

            // A stale Ended=true can be visible briefly after ReplyFormAsync completes,
            // before the runtime resumes the tool continuation and starts the next step.
            var afterAnswer = Interlocked.Increment(ref _postAnswerStatusCalls);
            if (afterAnswer == 1)
            {
                StaleEndedAfterReply.TrySetResult(true);
                await AllowStaleStatus.Task.WaitAsync(ct);
                return new AgentTurnStatus(true, "stop", null, "m2");
            }
            if (afterAnswer == 2)
            {
                ResumedAfterReply.TrySetResult(true);
                return new AgentTurnStatus(false, null, null, "m2");
            }

            await AllowFinalEnd.Task.WaitAsync(ct);
            return new AgentTurnStatus(true, "stop", null, "m3");
        }

        public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
            => Task.FromResult(new AgentRuntimeReadiness(true, null, workingDirectory));

        public Task StreamTextAsync(
            string sessionId,
            Func<string, string, int, string, CancellationToken, Task> onDelta,
            CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AgentRuntimeForm>>(Volatile.Read(ref _formAnswered) == 0
                ? [new AgentRuntimeForm("f1", "Pick an option", "{}", @"[{""key"":""choice"",""type"":""string""}]")]
                : []);

        public Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct)
        {
            if (formId != "f1" || Interlocked.Exchange(ref _formAnswered, 1) != 0)
                return Task.FromResult(false);
            return Task.FromResult(true);
        }

        public Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct) => Task.CompletedTask;
        public Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct) => Task.FromResult<int?>(null);
        public Task AbortAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(0, 0, 0, 0));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BudgetProbeRuntime(ManualTimeProvider clock) : IAgentRuntime, IAgentRuntimeCapabilities
    {
        private Func<int>? _remainingSeconds;
        private Action<bool>? _userWaitStateChanged;
        private int _statusCalls;
        private int _formPolls;

        public int? RemainingAtPromptStart { get; private set; }
        public int? RemainingAfterInitialWork { get; private set; }
        public int? RemainingAfterDirectUserWait { get; private set; }
        public List<int?> RemainingAtStatusChecks { get; } = [];
        public int PendingFormPolls { get; private set; }

        public bool SupportsForms => true;
        public bool SupportsAgentSwitch => false;
        public bool SupportsReasoningEffort => true;
        public bool SupportsLiveDeltas => false;

        public Task<string> CreateSessionAsync(string title, CancellationToken ct)
            => Task.FromResult("native-session-budget");

        public Task SendPromptAsync(
            string sessionId,
            string text,
            string? model,
            CancellationToken ct,
            AgentPromptControls? controls = null)
        {
            _remainingSeconds = controls?.ChatTurnRemainingSecondsProvider;
            _userWaitStateChanged = controls?.ChatTurnUserWaitStateChanged;
            RemainingAtPromptStart = _remainingSeconds?.Invoke();
            // Simulate 30 seconds of active model/tool work before the first question.
            clock.Advance(TimeSpan.FromSeconds(30));
            RemainingAfterInitialWork = _remainingSeconds?.Invoke();
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(
            string sessionId,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
        {
            if (_remainingSeconds is not null)
                RemainingAtStatusChecks.Add(_remainingSeconds());
            var call = Interlocked.Increment(ref _statusCalls);
            return Task.FromResult<AgentTurnStatus?>(call == 1
                ? new AgentTurnStatus(true, "stop", null, "m1")
                : call >= 5
                    ? new AgentTurnStatus(true, "stop", null, "m2")
                    : new AgentTurnStatus(false, null, null, "m1"));
        }

        public Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct)
        {
            var poll = Interlocked.Increment(ref _formPolls);
            if (poll == 1)
            {
                // Simulate two minutes between exact form registration and the first poll.
                // The callback pauses immediately, so this wait is not charged to the turn.
                _userWaitStateChanged?.Invoke(true);
                clock.Advance(TimeSpan.FromMinutes(2));
                RemainingAfterDirectUserWait = _remainingSeconds?.Invoke();
            }
            if (poll == 3)
                _userWaitStateChanged?.Invoke(false);

            if (poll <= 2)
            {
                PendingFormPolls++;
                return Task.FromResult<IReadOnlyList<AgentRuntimeForm>>(
                [
                    new AgentRuntimeForm(
                        "budget-form",
                        "The agent needs your input",
                        "Which implementation should come first?",
                        """[{"key":"choice","title":"Choice","type":"string"}]""")
                ]);
            }
            return Task.FromResult<IReadOnlyList<AgentRuntimeForm>>([]);
        }

        public Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct)
            => Task.FromResult(false);

        public Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct)
            => Task.CompletedTask;

        public Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct)
            => Task.FromResult<int?>(null);

        public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
            => Task.FromResult(new AgentRuntimeReadiness(true, null, workingDirectory));

        public Task StreamTextAsync(
            string sessionId,
            Func<string, string, int, string, CancellationToken, Task> onDelta,
            CancellationToken ct)
            => Task.CompletedTask;

        public Task AbortAsync(string sessionId, CancellationToken ct)
            => Task.CompletedTask;

        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(0, 0, 0, 0));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void Advance(TimeSpan amount)
            => Interlocked.Add(ref _timestamp, amount.Ticks);
    }

    private sealed class StubGate : IDaemonAgentRuntimeGate
    {
        public StubGate(IAgentRuntime runtime) => Runtime = runtime;
        public IAgentRuntime Runtime { get; }
        public string? RuntimeWorkingDirectory => null;
        public object RuntimeStatusWire() => new { runtime = "native", available = true, healthy = true };
        public void ReportUnavailable(string error) { }
        public Task TryTickAsync(string? workingDirectory, CancellationToken ct) => Task.CompletedTask;
        public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
            => Runtime is IAgentRuntimeCapabilities capabilities
                ? capabilities.EnsureReadyAsync(workingDirectory, ct)
                : Task.FromResult(new AgentRuntimeReadiness(true, null, workingDirectory));
        public Task RunExclusiveAsync(Func<Task> action, CancellationToken ct) => action();
        public Task<T> RunExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct) => action();
        public void Release() { }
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

    private sealed class StubState : IDaemonRuntimeState
    {
        public DaemonStatus Snapshot => new();
        public void Log(string message) { }
        public void Publish(Func<DaemonStatus, DaemonStatus> update) { }
        public void RequestStop() { }
    }
}
