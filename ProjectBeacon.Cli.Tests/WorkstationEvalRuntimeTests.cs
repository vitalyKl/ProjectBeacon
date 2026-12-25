namespace ProjectBeacon.Cli.Tests;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class WorkstationEvalRuntimeTests
{
    [Fact]
    public async Task RunEvalTurn_UsesPinnedNativeAuthorizationAndNativeTranscriptReference()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-eval-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtime = new CapturingRuntime();
        var authorization = new AgentHarnessAuthorization(
            "https://beacon.test",
            "one-shot-token",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            root,
            DateTime.UtcNow.AddMinutes(2),
            null,
            "Eval");

        try
        {
            var evalRunId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(new
            {
                evalRunId,
                prompt = "Read a file and report.",
                path = ".",
                model = "beacon-local/test-model",
                runtime = "native"
            });

            var result = await WorkstationEval.RunEvalTurnAsync(
                root,
                payload,
                runtime,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken,
                authorization);

            Assert.True(result.Success, result.Error);
            Assert.Equal(authorization, runtime.Controls!.HarnessAuthorization);
            Assert.Equal(evalRunId, runtime.Controls.MetricsCorrelationId);
            Assert.Equal("beacon-local/test-model", runtime.Model);
            Assert.Equal(1, runtime.StopServicesCount);
            using var document = JsonDocument.Parse(result.Value!);
            Assert.StartsWith("native:session/", document.RootElement.GetProperty("transcriptRef").GetString());
            Assert.False(document.RootElement.GetProperty("interrupted").GetBoolean());
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RunEvalTurn_WithInvalidContextLimit_FailsBeforeStartingRuntime(int contextLimit)
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-eval-context-limit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtime = new CapturingRuntime(runtimeId: "maf");

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                evalRunId = Guid.NewGuid(),
                prompt = "Read a file and report.",
                path = ".",
                model = "beacon-local/test-model",
                runtime = "maf",
                contextLimit
            });

            var result = await WorkstationEval.RunEvalTurnAsync(
                root,
                payload,
                runtime,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Equal("contextLimit must be a positive integer when supplied.", result.Error);
            Assert.Null(runtime.Controls);
            Assert.Equal(0, runtime.StopServicesCount);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task RunEvalTurn_WithMafRuntime_UsesMafTranscriptReference()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-eval-maf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtime = new CapturingRuntime(runtimeId: "maf");

        try
        {
            var evalRunId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(new
            {
                evalRunId,
                prompt = "Read a file and report.",
                path = ".",
                model = "beacon-local/test-model",
                runtime = "maf",
                contextLimit = 8192
            });

            var result = await WorkstationEval.RunEvalTurnAsync(
                root,
                payload,
                runtime,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            Assert.Equal(evalRunId, runtime.Controls!.MetricsCorrelationId);
            Assert.Equal(8192, runtime.Controls!.ContextLimit);
            Assert.Equal(1, runtime.StopServicesCount);
            using var document = JsonDocument.Parse(result.Value!);
            Assert.StartsWith("maf:session/", document.RootElement.GetProperty("transcriptRef").GetString());
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task RunEvalTurn_AbortsRuntimeWhenMaximumDurationExpires()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-eval-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtime = new CapturingRuntime(waitUntilAbort: true);

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                evalRunId = Guid.NewGuid(),
                prompt = "Keep working until interrupted.",
                path = ".",
                model = "beacon-local/test-model",
                runtime = "native"
            });
            var result = await WorkstationEval.RunEvalTurnAsync(
                root,
                payload,
                runtime,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromMilliseconds(1),
                TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            Assert.Equal(1, runtime.AbortCount);
            Assert.Equal(1, runtime.StopServicesCount);
            using var document = JsonDocument.Parse(result.Value!);
            Assert.True(document.RootElement.GetProperty("interrupted").GetBoolean());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunReviewCheck_BranchProofRejectsSubdirectoryScope()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-review-proof-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string checkCommand = "dotnet test";
        var commandHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(checkCommand))).ToLowerInvariant();
        var payload = JsonSerializer.Serialize(new
        {
            reviewRunId = Guid.NewGuid(),
            taskId = Guid.NewGuid(),
            checkCommand,
            checkCommandHash = commandHash,
            path = "src"
        });

        try
        {
            var result = await WorkstationEval.RunReviewCheckAsync(
                root, payload, Guid.NewGuid(), null, TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Contains("project root", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task RunEvalTurn_UsesIsolatedWorktreeAndDoesNotModifyOriginalCheckout()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-eval-worktree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "source.txt");
        await File.WriteAllTextAsync(source, "baseline", TestContext.Current.CancellationToken);
        await GitAsync(root, "init");
        await GitAsync(root, "config", "user.name", "ProjectBeacon Tests");
        await GitAsync(root, "config", "user.email", "tests@projectbeacon.local");
        await GitAsync(root, "add", "source.txt");
        await GitAsync(root, "commit", "-m", "eval baseline");
        var revision = await GitAsync(root, "rev-parse", "HEAD");

        var runtime = new CapturingRuntime(writeEvalFile: true);
        var authorization = new AgentHarnessAuthorization(
            "https://beacon.test",
            "one-shot-token",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            root,
            DateTime.UtcNow.AddMinutes(2));
        var evalRunId = Guid.NewGuid();

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                evalRunId,
                prompt = "Create an output file.",
                path = ".",
                model = "beacon-local/test-model",
                runtime = "native",
                controls = new { model = "beacon-local/test-model", repoRevision = revision }
            });

            var result = await WorkstationEval.RunEvalTurnAsync(
                root,
                payload,
                runtime,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken,
                authorization);

            Assert.True(result.Success, result.Error);
            Assert.NotEqual(root, runtime.CapturedWorkingDirectory);
            Assert.NotNull(runtime.CapturedWorkingDirectory);
            Assert.Contains("eval-worktrees", runtime.CapturedWorkingDirectory, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "eval-output.txt")));
            Assert.Equal("baseline", await File.ReadAllTextAsync(source, TestContext.Current.CancellationToken));
            Assert.Equal("", await GitAsync(root, "status", "--porcelain"));
            var worktrees = await GitAsync(root, "worktree", "list", "--porcelain");
            Assert.Equal(1, worktrees.Split("\n", StringSplitOptions.RemoveEmptyEntries)
                .Count(line => line.StartsWith("worktree ", StringComparison.Ordinal)));
        }
        finally
        {
            try { await GitAsync(root, "worktree", "prune"); }
            catch { /* Cleanup below still resets read-only Git metadata on Windows. */ }
            DeleteDirectory(root);
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(directory, FileAttributes.Normal); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        Directory.Delete(path, true);
    }

    private static async Task<string> GitAsync(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        var result = await ProcessRunner.RunAsync(start, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(result.TimedOut, $"git {string.Join(" ", arguments)} timed out: {result.StdErr}");
        Assert.True(result.ExitCode == 0, $"git {string.Join(" ", arguments)} failed: {result.StdErr}");
        return result.StdOut.Trim();
    }

    private sealed class CapturingRuntime : IBeaconAgentRuntime
    {
        private readonly bool _writeEvalFile;
        private readonly bool _waitUntilAbort;
        private readonly string _runtimeId;
        private bool _aborted;

        public CapturingRuntime(bool writeEvalFile = false, bool waitUntilAbort = false, string runtimeId = "native")
        {
            _writeEvalFile = writeEvalFile;
            _waitUntilAbort = waitUntilAbort;
            _runtimeId = runtimeId;
        }
        public string RuntimeId => _runtimeId;
        public string RuntimeVersion => _runtimeId == "maf" ? "test-maf" : "native";
        public int StopServicesCount { get; private set; }
        public Task StopServicesAsync(string sessionId, CancellationToken ct = default)
        {
            StopServicesCount++;
            return Task.CompletedTask;
        }
        public int AbortCount { get; private set; }
        public AgentPromptControls? Controls { get; private set; }
        public string? Model { get; private set; }
        public string? CapturedWorkingDirectory => Controls?.HarnessAuthorization?.WorkingDirectory;

        public bool SupportsForms => false;
        public bool SupportsAgentSwitch => false;
        public bool SupportsReasoningEffort => true;
        public bool SupportsLiveDeltas => true;

        public Task<string> CreateSessionAsync(string title, CancellationToken ct)
            => Task.FromResult("1234567890abcdef1234567890abcdef");

        public Task SendPromptAsync(string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null)
        {
            Model = model;
            Controls = controls;
            if (_writeEvalFile && controls?.HarnessAuthorization is { } authorization)
                File.WriteAllText(Path.Combine(authorization.WorkingDirectory, "eval-output.txt"), "isolated result");
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(
            string sessionId,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return new AgentMessagePart("assistant", "text", "Done.", "assistant-part-1");
            await Task.CompletedTask;
        }

        public Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<AgentTurnStatus?>(new AgentTurnStatus(
                !_waitUntilAbort || _aborted,
                _aborted ? "aborted" : _waitUntilAbort ? "running" : "stop",
                null,
                "assistant-part-1"));

        public Task AbortAsync(string sessionId, CancellationToken ct)
        {
            AbortCount++;
            StopServicesCount++;
            _aborted = true;
            return Task.CompletedTask;
        }

        public Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct)
            => Task.FromResult(new AgentSessionUsage(10, 5, 1, 0));

        public Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct)
            => Task.FromResult(new AgentRuntimeReadiness(true, null, workingDirectory));

        public Task StreamTextAsync(
            string sessionId,
            Func<string, string, int, string, CancellationToken, Task> onDelta,
            CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AgentRuntimeForm>>([]);

        public Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct)
            => Task.FromResult(false);

        public Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct)
            => Task.CompletedTask;

        public Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct)
            => Task.FromResult<int?>(null);

        public Task<IReadOnlyList<AgentHarnessTelemetryEvent>> ReadHarnessEventsAsync(string sessionId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<AgentHarnessTelemetryEvent>>([]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
