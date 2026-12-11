namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class NativeCommandRunnerTests
{
    [Fact]
    public void ObviousDangerousCommandsAreRejectedBeforeStartingAProcess()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.False(CommandExecutionPolicy.TryValidate(["sudo", "dotnet", "test"], root, out var sudoError));
            Assert.Contains("blocked", sudoError, StringComparison.OrdinalIgnoreCase);

            Assert.False(CommandExecutionPolicy.TryValidate(["git", "push", "origin", "main"], root, out var pushError));
            Assert.Contains("git push", pushError, StringComparison.OrdinalIgnoreCase);

            Assert.False(CommandExecutionPolicy.TryValidate(["npm", "install", "-g", "tool"], root, out var globalError));
            Assert.Contains("Global", globalError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ArgvCommandRunsWithoutShellAndReturnsStructuredResultAndLogId()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        try
        {
            var args = new JsonObject
            {
                ["argv"] = new JsonArray { JsonValue.Create("dotnet"), JsonValue.Create("--version") },
                ["timeoutSeconds"] = 60
            };
            var result = await NativeCommandRunner.ExecuteAsync(root, sessionId, args, CancellationToken.None);
            Assert.False(result.IsError, result.Text);

            using var document = JsonDocument.Parse(result.Text);
            var payload = document.RootElement;
            Assert.False(payload.GetProperty("timedOut").GetBoolean(),
                $"dotnet --version timed out after {payload.GetProperty("durationMs").GetInt64()}ms: {payload.GetProperty("outputTail").GetString()}");
            Assert.Equal(0, payload.GetProperty("exitCode").GetInt32());
            Assert.True(payload.GetProperty("durationMs").GetInt64() >= 0);
            Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("outputTail").GetString()));
            var runId = payload.GetProperty("runId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(runId));

            var log = await NativeCommandRunner.ReadLogAsync(sessionId,
                new JsonObject { ["runId"] = runId, ["maxLines"] = 20 }, CancellationToken.None);
            Assert.False(log.IsError, log.Text);
            using var logDocument = JsonDocument.Parse(log.Text);
            Assert.Equal(runId, logDocument.RootElement.GetProperty("runId").GetString());
            Assert.True(logDocument.RootElement.GetProperty("lines").GetArrayLength() > 0);
        }
        finally
        {
            NativeCommandRunner.CleanupSession(sessionId);
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("--project=../outside.csproj")]
    [InlineData("--logger:file=../../outside.log")]
    [InlineData("--project=/outside/project.csproj")]
    [InlineData("--project=C:\\outside\\project.csproj")]
    public async Task EmbeddedAbsoluteAndParentTraversalArgumentsAreRejected(string argument)
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var args = new JsonObject
            {
                ["argv"] = new JsonArray { JsonValue.Create("dotnet"), JsonValue.Create("test"), JsonValue.Create(argument) }
            };
            var result = await NativeCommandRunner.ExecuteAsync(root, Guid.NewGuid().ToString("N"), args, CancellationToken.None);
            Assert.True(result.IsError);
            Assert.Contains("not a filesystem sandbox", result.Text, StringComparison.Ordinal);
            Assert.Contains("workstation user's operating-system permissions", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }


    [Fact]
    public void GitInspectionStartInfoDisablesRepositoryHooksFsmonitorAndExternalDiff()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        try
        {
            var start = NativeCommandRunner.CreateStartInfo(root, sessionId, ["git", "status", "--short"]);
            var args = start.ArgumentList.ToArray();
            Assert.Equal("git", Path.GetFileNameWithoutExtension(start.FileName));
            Assert.Equal("--no-pager", args[0]);
            Assert.Contains("core.fsmonitor=false", args);
            Assert.Contains("diff.external=", args);
            Assert.Contains("core.pager=cat", args);
            Assert.Contains(args, value => value.StartsWith("core.hooksPath=", StringComparison.Ordinal));
            Assert.True(Directory.Exists(Path.Combine(
                NativeCommandRunner.SessionHomePath(sessionId), "home", "git-hooks-empty")));
            Assert.Equal("cat", start.Environment["GIT_PAGER"]);
            Assert.Equal("1", start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"]);
            Assert.Equal("1", start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
            Assert.Equal("1", start.Environment["DOTNET_NOLOGO"]);
            Assert.False(start.Environment.ContainsKey("GIT_EXTERNAL_DIFF"));
            Assert.Equal("status", args[^2]);
            Assert.Equal("--short", args[^1]);
        }
        finally
        {
            NativeCommandRunner.CleanupSession(sessionId);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExecutableResolutionDoesNotSearchTheProjectWorktree()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        var tools = Path.Combine(Path.GetTempPath(), "beacon-command-tools-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(tools);
        try
        {
            var fakeInWorktree = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var trustedExecutable = Path.Combine(tools, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            File.WriteAllText(fakeInWorktree, "repository-controlled executable");
            File.WriteAllText(trustedExecutable, "trusted executable");

            var pathOverride = root + Path.PathSeparator + tools;
            var start = NativeCommandRunner.CreateStartInfo(root, sessionId, ["dotnet", "--version"], pathOverride);

            Assert.Equal(Path.GetFullPath(trustedExecutable), Path.GetFullPath(start.FileName));
            Assert.DoesNotContain(root, start.Environment["PATH"], OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
        }
        finally
        {
            NativeCommandRunner.CleanupSession(sessionId);
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }

    [Fact]
    public void WindowsBatchPackageManagerShimsUseTheFixedCmdAdapter()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        var shimDirectory = Path.Combine(Path.GetTempPath(), "beacon-command-shims-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(shimDirectory);
        try
        {
            var shim = Path.Combine(shimDirectory, "npm.cmd");
            File.WriteAllText(shim, "@echo off\r\necho shim\r\n");

            var start = NativeCommandRunner.CreateStartInfo(
                root, sessionId, ["npm", "test"], shimDirectory);

            Assert.EndsWith("cmd.exe", start.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/d /v:off /s /c", start.Arguments, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(shim, start.Arguments, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"test\"", start.Arguments, StringComparison.Ordinal);
            Assert.False(start.UseShellExecute);
        }
        finally
        {
            NativeCommandRunner.CleanupSession(sessionId);
            Directory.Delete(root, recursive: true);
            Directory.Delete(shimDirectory, recursive: true);
        }
    }

    [Fact]
    public void ProcessStartInfoUsesCleanSessionEnvironmentAndPreservesArgv()
    {
        var root = Path.Combine(Path.GetTempPath(), "beacon-command-test-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        var oldSecret = Environment.GetEnvironmentVariable("BEACON_TEST_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("BEACON_TEST_SECRET", "must-not-leak");
            var start = NativeCommandRunner.CreateStartInfo(root, sessionId, ["dotnet", "test", "--no-restore"]);

            Assert.False(start.UseShellExecute);
            Assert.True(Path.IsPathFullyQualified(start.FileName));
            Assert.Equal("dotnet", Path.GetFileNameWithoutExtension(start.FileName));
            Assert.Equal(["test", "--no-restore"], start.ArgumentList);
            Assert.False(start.Environment.ContainsKey("BEACON_TEST_SECRET"));
            Assert.Equal(Path.Combine(NativeCommandRunner.SessionHomePath(sessionId), "home"), start.Environment["HOME"]);
            Assert.Equal(Path.Combine(NativeCommandRunner.SessionHomePath(sessionId), "tmp"), start.Environment["TMP"]);

            var projectCache = NativeCommandRunner.ProjectCachePath("project-123");
            var projectStart = NativeCommandRunner.CreateStartInfo(
                root, sessionId, ["dotnet", "test"], cacheScope: "project-123");
            Assert.Equal(Path.Combine(projectCache, "nuget", "packages"), projectStart.Environment["NUGET_PACKAGES"]);
            Assert.Equal(Path.Combine(projectCache, "npm"), projectStart.Environment["npm_config_cache"]);
            Assert.Equal(Path.Combine(projectCache, "pip"), projectStart.Environment["PIP_CACHE_DIR"]);
            Assert.Equal(Path.Combine(projectCache, "go-mod"), projectStart.Environment["GOMODCACHE"]);
            Assert.Equal(Path.Combine(NativeCommandRunner.SessionHomePath(sessionId), "home", ".cargo"),
                projectStart.Environment["CARGO_HOME"]);
            Assert.NotEqual(projectCache, projectStart.Environment["HOME"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEACON_TEST_SECRET", oldSecret);
            NativeCommandRunner.CleanupSession(sessionId);
            var cache = NativeCommandRunner.ProjectCachePath("project-123");
            if (Directory.Exists(cache))
                Directory.Delete(cache, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunLogRejectsPathsAndUnknownRunIds()
    {
        var session = Guid.NewGuid().ToString("N");
        var missing = await NativeCommandRunner.ReadLogAsync(session,
            new JsonObject { ["runId"] = "../outside" }, CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Contains("invalid", missing.Text, StringComparison.Ordinal);
        NativeCommandRunner.CleanupSession(session);
    }
}
