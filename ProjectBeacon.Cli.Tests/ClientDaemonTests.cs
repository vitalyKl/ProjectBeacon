namespace ProjectBeacon.Cli.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Application.Common;
using Application.Devices;
using Domain.Enums;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class ClientDaemonTests : IDisposable
{
    private readonly string _dir;

    public ClientDaemonTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "beacon-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void NeedsWizard_WhenMissingCredentials()
    {
        Assert.True(ClientStore.NeedsWizard(new ClientStore()));
        Assert.False(ClientStore.NeedsWizard(new ClientStore { Url = "http://localhost:5083", Token = "bcd_x" }));
    }

    [Fact]
    public void ClientOptions_ParsesHeadlessAndEnroll()
    {
        var headless = ClientOptions.Parse(["client", "--headless", "--url", "http://x"]);
        Assert.True(headless.Headless);
        Assert.Equal("http://x", headless.Url);

        var enroll = ClientOptions.Parse(["client", "enroll", "--url", "http://x", "--login", "a", "--password", "b"]);
        Assert.True(enroll.Enroll);
        Assert.Equal("a", enroll.Login);
        Assert.Equal("b", enroll.Password);
    }

    [Fact]
    public void Autostart_WritesAndRemovesScript()
    {
        WindowsAutostart.Enable(_dir, @"C:\beacon.exe", "client");
        var path = Path.Combine(_dir, WindowsAutostart.ShortcutName);
        Assert.True(File.Exists(path));
        var text = File.ReadAllText(path);
        Assert.Contains("@echo off", text);
        Assert.Contains(@"C:\beacon.exe", text);
        Assert.Contains("client", text);
        Assert.True(WindowsAutostart.IsEnabled(_dir));
        WindowsAutostart.Disable(_dir);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Autostart_RenderScript_QuotesFile()
    {
        var script = WindowsAutostart.RenderScript(@"C:\Program Files\dotnet\dotnet.exe", "\"app.dll\" client");
        Assert.StartsWith("@echo off", script);
        Assert.Contains("\"C:\\Program Files\\dotnet\\dotnet.exe\" \"app.dll\" client", script);
    }

    [Fact]
    public async Task SetControlPlane_UpdatesConnectionSnapshotAndState()
    {
        var connection = new DaemonConnectionHolder(new Uri("http://old.example/"), "bcd_old");
        using var http = new HttpClient { BaseAddress = new Uri("http://old.example/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings(), connection: connection);
        Assert.Equal("http://old.example", daemon.Snapshot.Url);
        daemon.SetControlPlane("http://localhost:5083");
        Assert.Equal(new Uri("http://localhost:5083/"), connection.Snapshot.BaseAddress);
        Assert.Equal("http://localhost:5083", daemon.Snapshot.Url);
    }

    [Fact]
    public async Task SetToken_UpdatesSnapshotTokenAndResetsConnection()
    {
        var connection = new DaemonConnectionHolder(new Uri("http://localhost:5083/"), "bcd_old");
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost:5083/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings(), connection: connection);
        daemon.SetToken("bcd_new");
        Assert.Equal("bcd_new", connection.Snapshot.Token);
        Assert.False(daemon.Snapshot.Connected);
    }

    [Fact]
    public void HostLoad_ParsesNvidiaSmiAndFormatsMemory()
    {
        var gpu = HostLoadSampler.ParseNvidiaSmi("NVIDIA GeForce RTX 4090, 12, 1024, 24564\n");
        Assert.NotNull(gpu);
        Assert.Equal("NVIDIA GeForce RTX 4090", gpu!.Name);
        Assert.Equal(12, gpu.UtilizationPercent);
        Assert.Equal(1024L * 1024 * 1024, gpu.MemoryUsedBytes);
        Assert.Equal(24564L * 1024 * 1024, gpu.MemoryTotalBytes);
        Assert.Equal("2.00 MB", HostLoadSampler.FormatMemory("2097152"));
        Assert.Equal("1.00 GB", HostLoadSampler.FormatMemory("1073741824"));
    }

    [Fact]
    public async Task ModelRuntime_TickAndReload_CreatesBackendOnceAndRecreatesOnReload()
    {
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        var specs = new[] { new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, []) };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Equal(1, modelRuntime.StartCount);
        await modelRuntime.TickAsync(specs, 8080, CancellationToken.None);
        Assert.Equal(1, modelRuntime.StartCount);
        await modelRuntime.ReloadAsync(CancellationToken.None);
        Assert.Equal(2, modelRuntime.StartCount);
    }

    [Fact]
    public async Task ModelRuntime_TickAsync_PortBusy_FaultsBackendAndReportsHolder()
    {
        await using var modelRuntime = new ClientModelRuntime
        {
            PortHolderProbe = _ => 4242,
        };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, [])], 9999, CancellationToken.None);
        Assert.False(modelRuntime.Status.Healthy);
        Assert.Contains("4242", modelRuntime.Status.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("in use", modelRuntime.Status.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ModelRuntime_TickAsync_PortBusy_RetriesOnTheNextTickWhenThePortFrees()
    {
        var probes = 0;
        await using var modelRuntime = new ClientModelRuntime
        {
            PortHolderProbe = _ => Interlocked.Increment(ref probes) == 1 ? 4242 : 0
        };
        var specs = new[] { new RuntimeModelSpec("qwen", "beacon-test-missing-exe -m x.gguf", 0, 0, []) };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync(specs, 9999, CancellationToken.None);
        Assert.Contains("4242", modelRuntime.Status.Error ?? string.Empty);

        await modelRuntime.TickAsync(specs, 9999, CancellationToken.None);
        Assert.DoesNotContain("in use", modelRuntime.Status.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Enroll_ReturnsToken_OnLoginAndCreate()
    {
        var handler = new RouteHandler
        {
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/v1/auth/login", StringComparison.Ordinal))
                    return Json(new { token = "jwt" });
                if (path.EndsWith("/v1/devices", StringComparison.Ordinal))
                    return Json(new { id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), token = "bcd_test" });
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };
        var result = await ClientEnrollment.EnrollAsync("http://localhost:5083", "u", "p", "pc", CancellationToken.None, handler);
        Assert.True(result.Ok);
        Assert.Equal("bcd_test", result.Token);
        Assert.Equal(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), result.Id);
    }

    [Fact]
    public async Task Enroll_Fails_OnBadLogin()
    {
        var handler = new RouteHandler
        {
            Impl = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        };
        var result = await ClientEnrollment.EnrollAsync("http://localhost:5083", "u", "p", "pc", CancellationToken.None, handler);
        Assert.False(result.Ok);
        Assert.Contains("Login", result.Error);
    }

    [Fact]
    public async Task ProbeUrl_ReportsStatus()
    {
        var handler = new RouteHandler
        {
            Impl = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            }
        };
        var (ok, message) = await ClientEnrollment.ProbeUrlAsync("http://localhost:5083", CancellationToken.None, handler);
        Assert.True(ok);
        Assert.Contains("200", message);
    }

    [Fact]
    public async Task Daemon_HeartbeatsThenCancels()
    {
        var handler = new RouteHandler
        {
            CommandsHold = TimeSpan.FromSeconds(2),
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path.Contains("heartbeat", StringComparison.Ordinal))
                    return Json(new { id = Guid.Empty });
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings())
        {
            // A real (non-zero) interval keeps the daemon from spawning a fresh nvidia-smi
            // process every loop turn, which would starve the polling below on loaded hosts.
            HeartbeatInterval = TimeSpan.FromMilliseconds(150)
        };
        // The first heartbeat may take up to ~55 s on a loaded host (eleven bounded
        // `where` launches in WorkstationProbe), so wait past that instead of 10 s.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var run = daemon.RunAsync(cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (handler.Heartbeats < 1 && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        Assert.True(handler.Heartbeats >= 1);
        Assert.True(daemon.Snapshot.Connected);
    }

    [Fact]
    public async Task Daemon_Heartbeat_InvalidSettingsFile_KeepsHeartbeatAliveAndReportsUnavailableRuntime()
    {
        var badSettings = Path.Combine(_dir, "bad-workstation.json");
        File.WriteAllText(badSettings, "<html></html>");
        string? heartbeatPayload = null;
        var handler = new RouteHandler
        {
            CommandsHold = TimeSpan.FromMilliseconds(20),
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path.Contains("heartbeat", StringComparison.Ordinal))
                {
                    heartbeatPayload = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                    return Json(new { id = Guid.Empty });
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => WorkstationSettings.Load(badSettings))
        {
            DelayAsync = (_, ct) => Task.Delay(1, ct),
            // A real (non-zero) interval keeps the daemon from spawning a fresh nvidia-smi
            // process every loop turn, which would starve the polling below on loaded hosts.
            HeartbeatInterval = TimeSpan.FromMilliseconds(150),
            CommandErrorDelay = TimeSpan.Zero
        };
        // The first heartbeat may take up to ~55 s on a loaded host (eleven bounded
        // `where` launches in WorkstationProbe), so wait past that instead of 10 s.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var run = daemon.RunAsync(cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while ((!daemon.Snapshot.Connected || handler.Heartbeats < 1) && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        cts.Cancel();
        try { await run; }
        catch (OperationCanceledException) { }

        Assert.True(handler.Heartbeats >= 1);
        Assert.True(daemon.Snapshot.Connected);
        Assert.NotNull(heartbeatPayload);
        using var heartbeat = JsonDocument.Parse(heartbeatPayload);
        Assert.Equal(JsonValueKind.Null, heartbeat.RootElement.GetProperty("workstationJson").ValueKind);
        var probeJson = heartbeat.RootElement.GetProperty("probeJson").GetString();
        Assert.False(string.IsNullOrWhiteSpace(probeJson));
        using var probe = JsonDocument.Parse(probeJson!);
        var runtime = probe.RootElement.GetProperty("agentRuntime");
        Assert.Equal("native", runtime.GetProperty("runtime").GetString());
        Assert.False(runtime.GetProperty("available").GetBoolean());
        Assert.False(runtime.GetProperty("healthy").GetBoolean());
        Assert.Contains(badSettings, runtime.GetProperty("error").GetString());
        Assert.Contains("Delete the file", runtime.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Daemon_ExecutesProbeAndCompletes()
    {
        var commandId = Guid.NewGuid();
        var sent = 0;
        var handler = new RouteHandler
        {
            // Mimics the real server's long-poll (?wait=25). Without the hold the
            // daemon tight-repolls 204s after the probe, flooding the thread pool
            // and starving the polling below on loaded hosts.
            CommandsHold = TimeSpan.FromSeconds(2),
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path.Contains("heartbeat", StringComparison.Ordinal))
                    return Json(new { id = Guid.Empty });
                if (path.Contains("/complete", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK);
                if (path.Contains("/commands", StringComparison.Ordinal) && Interlocked.Increment(ref sent) == 1)
                {
                    return Json(new
                    {
                        id = commandId,
                        kind = "Probe",
                        payloadJson = "{}"
                    });
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings())
        {
            DelayAsync = (_, ct) => Task.Delay(1, ct),
            // Heartbeat work (model sync, host/GPU sampling) runs in parallel with the
            // command loop and starves the claim->complete cycle on loaded CI hosts.
            // The test asserts no heartbeat state, so keep that loop quiet for the window.
            HeartbeatInterval = TimeSpan.FromSeconds(60)
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = daemon.RunAsync(cts.Token);
        // On a loaded 2-core GHA host every continuation in the cycle can be delayed
        // seconds, so the claim->execute->complete->publish cycle can exceed a tight
        // deadline even though nothing is broken. Healthy hosts finish in seconds,
        // because the loop exits as soon as the snapshot is published.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (daemon.Snapshot.LastCommand is null && DateTime.UtcNow < deadline)
            await Task.Delay(100, TestContext.Current.CancellationToken);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        Assert.True(handler.Completes >= 1);
        Assert.Equal("Probe", daemon.Snapshot.LastCommand);
        Assert.True(daemon.Snapshot.LastCommandOk);
    }

    [Fact]
    public async Task ExecuteAsync_ReloadProxy_RestartsLlama()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, [])], 8080, CancellationToken.None);
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings());
        var (ok, _, error) = await daemon.ExecuteAsync(
            new WorkstationDaemon.CommandWire
            {
                Id = Guid.NewGuid(),
                Kind = WorkstationCommandKind.ReloadProxy,
                ProjectId = Guid.NewGuid(),
                LocalRoot = _dir,
                PayloadJson = "{}"
            },
            CancellationToken.None);
        Assert.True(ok, error);
        Assert.Equal(2, modelRuntime.StartCount);
    }

    [Fact]
    public async Task ExecuteAsync_UnloadProxy_StopsLlama()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, [])], 8080, CancellationToken.None);
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings());
        var (ok, _, error) = await daemon.ExecuteAsync(
            new WorkstationDaemon.CommandWire
            {
                Id = Guid.NewGuid(),
                Kind = WorkstationCommandKind.UnloadProxy,
                ProjectId = Guid.NewGuid(),
                LocalRoot = _dir,
                PayloadJson = "{}"
            },
            CancellationToken.None);
        Assert.True(ok, error);
        Assert.False(modelRuntime.Status.Available);
        Assert.Null(modelRuntime.Status.LoadedModel);
    }

    [Fact]
    public async Task ExecuteAsync_ChatPrompt_RejectsAbsolutePathAndEscape()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => new WorkstationSettings());
        var absolute = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
        {
            Kind = WorkstationCommandKind.ChatPrompt,
            LocalRoot = _dir,
            PayloadJson = JsonSerializer.Serialize(new { path = _dir, chatSessionId = Guid.NewGuid(), externalSessionId = "oc-1", text = "hello" })
        }, CancellationToken.None);
        Assert.False(absolute.Ok);
        Assert.Contains("relative", absolute.Error);

        var escape = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
        {
            Kind = WorkstationCommandKind.ChatEnsureSession,
            LocalRoot = _dir,
            PayloadJson = JsonSerializer.Serialize(new { path = "../secret", title = "Chat" })
        }, CancellationToken.None);
        Assert.False(escape.Ok);
        Assert.Equal(WorkspacePath.ParentSegmentNotAllowed, escape.Error);

        var missing = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
        {
            Kind = WorkstationCommandKind.RunEvalTurn,
            PayloadJson = """{"evalRunId":"00000000-0000-0000-0000-000000000001","prompt":"hi"}"""
        }, CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Equal(CommandSandbox.RuntimeRequired, missing.Error);
    }

    [Fact]
    public async Task ExecuteAsync_ListDir_UsesLocalProjectsRoot_NotPayloadRoot()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        var settings = new WorkstationSettings { ProjectsRoot = _dir, ModelsRoot = _dir };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => settings);
        var outside = Path.Combine(Path.GetTempPath(), "beacon-payload-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var listed = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Kind = WorkstationCommandKind.ListDir,
                PayloadJson = JsonSerializer.Serialize(new { path = _dir, root = outside })
            }, CancellationToken.None);
            Assert.True(listed.Ok, listed.Error);

            var rejected = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Kind = WorkstationCommandKind.ListDir,
                PayloadJson = JsonSerializer.Serialize(new { path = outside, root = _dir })
            }, CancellationToken.None);
            Assert.False(rejected.Ok);
            Assert.Contains("escapes", rejected.Error);
        }
        finally
        {
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public async Task ExecuteAsync_ListDir_RootKindAny_ListsOutsideConfiguredRoots()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
        };
        var settings = new WorkstationSettings { ProjectsRoot = _dir, ModelsRoot = _dir };
        await using var daemon = new WorkstationDaemon(http, modelRuntime, () => settings);
        var outside = Path.Combine(Path.GetTempPath(), "beacon-any-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var listed = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Kind = WorkstationCommandKind.ListDir,
                PayloadJson = JsonSerializer.Serialize(new { path = outside, rootKind = "any" })
            }, CancellationToken.None);
            Assert.True(listed.Ok, listed.Error);

            // Without rootKind the configured roots still apply: the same path must escape.
            var rooted = await daemon.ExecuteAsync(new WorkstationDaemon.CommandWire
            {
                Kind = WorkstationCommandKind.ListDir,
                PayloadJson = JsonSerializer.Serialize(new { path = outside })
            }, CancellationToken.None);
            Assert.False(rooted.Ok);
        }
        finally
        {
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public async Task ModelSync_ConcurrentSyncs_Serialize()
    {
        var handler = new RouteHandler
        {
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                    return Json(new { port = 8080, models = new[] { new { name = "qwen", launchCommand = "llama-server -m q.gguf", contextSize = 0, ttl = 0, extraFlags = new string[0], concurrent = false } } });
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var state = new DaemonRuntimeState("http://localhost", null);
        var deps = new DaemonDependencies(http, modelRuntime, () => new WorkstationSettings(),
            _ => new ProjectBeacon.Cli.Client.AgentHarness.UnavailableAgentRuntime("Unused model-sync test runtime"));
        var sync = new DaemonModelSync(deps, state);
        try
        {
            modelRuntime.PreferSwapModel("qwen");
            var tasks = Enumerable.Range(0, 5).Select(_ => sync.SyncAsync(new WorkstationSettings(), CancellationToken.None)).ToArray();
            await Task.WhenAll(tasks);
        }
        finally
        {
            sync.Release();
        }
        Assert.Equal(1, modelRuntime.StartCount);
    }

    [Fact]
    public async Task ModelSync_SyncNow_UsesSameLock()
    {
        var handler = new RouteHandler
        {
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                    return Json(new { port = 8080, models = new[] { new { name = "qwen", launchCommand = "llama-server -m q.gguf", contextSize = 0, ttl = 0, extraFlags = new string[0], concurrent = false } } });
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var state = new DaemonRuntimeState("http://localhost", null);
        var deps = new DaemonDependencies(http, modelRuntime, () => new WorkstationSettings(),
            _ => new ProjectBeacon.Cli.Client.AgentHarness.UnavailableAgentRuntime("Unused model-sync test runtime"));
        var sync = new DaemonModelSync(deps, state);
        try
        {
            modelRuntime.PreferSwapModel("qwen");
            await sync.SyncNowAsync(CancellationToken.None);
            Assert.Equal(1, modelRuntime.StartCount);
            await sync.SyncNowAsync(CancellationToken.None);
            Assert.Equal(1, modelRuntime.StartCount);
        }
        finally
        {
            sync.Release();
        }
    }

    [Fact]
    public async Task ModelSync_StructuredModels_DriveInProcessRuntime()
    {
        var handler = new RouteHandler
        {
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                    return Json(new
                    {
                        port = 8080,
                        models = new[]
                        {
                            new { name = "embed", launchCommand = "llama-server -m e.gguf --port ${PORT}", contextSize = 0, ttl = 0, extraFlags = new string[0], concurrent = true },
                            new { name = "qwen", launchCommand = "llama-server -m q.gguf --port ${PORT}", contextSize = 0, ttl = 300, extraFlags = new string[0], concurrent = false }
                        }
                    });
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime
        {
            SkipRealProcess = true,
            ConcurrentPortBase = 9000
        };
        var state = new DaemonRuntimeState("http://localhost", null);
        var deps = new DaemonDependencies(http, modelRuntime,
            () => new WorkstationSettings { ConcurrentPortBase = 9000 },
            _ => new ProjectBeacon.Cli.Client.AgentHarness.UnavailableAgentRuntime("Unused model-sync test runtime"));
        var sync = new DaemonModelSync(deps, state);
        try
        {
            await sync.SyncNowAsync(CancellationToken.None);

            Assert.True(modelRuntime.Status.Available);
            Assert.True(modelRuntime.IsModelConcurrent("embed"));
            Assert.False(modelRuntime.IsModelConcurrent("qwen"));
            Assert.Equal("http://127.0.0.1:9000/v1", modelRuntime.GetModelBaseUrl("embed"));
            // The exclusive row waits for its first demand; the resident embed is already up.
            Assert.DoesNotContain(modelRuntime.Status.LoadedModels!, m => m.Name == "qwen");
            await modelRuntime.EnsureSwapModelAsync("qwen", CancellationToken.None);
            Assert.Equal("http://127.0.0.1:8080/v1", modelRuntime.GetModelBaseUrl("qwen"));
            Assert.False(File.Exists(Path.Combine(_dir, "config.yaml")));
        }
        finally
        {
            sync.Release();
        }
    }

    [Fact]
    public void ToRuntimeSpecs_MapsConcurrencyToResidencyPolicies()
    {
        var specs = DaemonModelSync.ToRuntimeSpecs([
            new WorkstationDaemon.DeviceModelConfigWire { Name = "embed", LaunchCommand = "llama-server -m e.gguf", Concurrent = true },
            new WorkstationDaemon.DeviceModelConfigWire { Name = "qwen", LaunchCommand = "llama-server -m q.gguf", ContextSize = 4096, Ttl = 300 }
        ]);

        Assert.Equal(ModelResidencyPolicy.Resident, specs[0].Residency);
        Assert.Equal(ModelResidencyPolicy.Exclusive, specs[1].Residency);
        Assert.Equal(4096, specs[1].ContextSize);
        Assert.Equal(300, specs[1].TtlSeconds);
    }

    [Fact]
    public void ToRuntimeSpecs_MapsEngineKeysAndDistinctRuntimeIdentity()
    {
        var specs = DaemonModelSync.ToRuntimeSpecs([
            new WorkstationDaemon.DeviceModelConfigWire
            {
                Name = "Muse", RuntimeKey = "basalt/Muse",
                LaunchCommand = "basalt serve --model muse.basalt", Engine = "basalt"
            },
            new WorkstationDaemon.DeviceModelConfigWire
            {
                Name = "Muse", RuntimeKey = "llama.cpp/Muse",
                LaunchCommand = "llama-server -m muse.gguf", Engine = "llama.cpp"
            },
            new WorkstationDaemon.DeviceModelConfigWire
            {
                Name = "strat", RuntimeKey = "strata/strat",
                LaunchCommand = "strata launch --model q2_0", Engine = "strata"
            },
            new WorkstationDaemon.DeviceModelConfigWire
            {
                Name = "legacy", LaunchCommand = "llama-server -m legacy.gguf", Engine = "mystery"
            }
        ]);

        Assert.Equal(RuntimeEngine.Basalt, specs[0].Engine);
        Assert.Equal(RuntimeEngine.LlamaCpp, specs[1].Engine);
        Assert.Equal(RuntimeEngine.Strata, specs[2].Engine);
        Assert.Equal(RuntimeEngine.LlamaCpp, specs[3].Engine);
        Assert.Equal("basalt/Muse", specs[0].Name);
        Assert.Equal("llama.cpp/Muse", specs[1].Name);
        Assert.Equal("Muse", specs[0].ModelName);
        Assert.Equal("Muse", specs[1].ModelName);
        Assert.NotEqual(specs[0].Name, specs[1].Name);
        Assert.Equal("legacy", specs[3].Name);
        Assert.Equal("legacy", specs[3].ModelName);
    }

    [Fact]
    public async Task ResolveLocalModel_RoutesSameAliasToDistinctEngineEndpointsAndRejectsAmbiguousLegacyAlias()
    {
        await using var runtime = new ClientModelRuntime { SkipRealProcess = true, ConcurrentPortBase = 9000 };
        var specs = DaemonModelSync.ToRuntimeSpecs([
            new WorkstationDaemon.DeviceModelConfigWire
            {
                Name = "Muse", RuntimeKey = "basalt/Muse",
                LaunchCommand = "basalt serve --model muse.basalt", Engine = "basalt", Concurrent = true
            },
            new WorkstationDaemon.DeviceModelConfigWire
            {
                Name = "Muse", RuntimeKey = "llama.cpp/Muse",
                LaunchCommand = "llama-server -m muse.gguf", Engine = "llama.cpp", Concurrent = true
            }
        ]);
        await runtime.TickAsync(specs, 8080, CancellationToken.None);

        Assert.Equal(("basalt/Muse", "Muse"), runtime.ResolveLocalModel("basalt/Muse"));
        Assert.Equal(("llama.cpp/Muse", "Muse"), runtime.ResolveLocalModel("llama.cpp/Muse"));
        Assert.Equal("http://127.0.0.1:9000/v1", runtime.GetModelBaseUrl("basalt/Muse"));
        Assert.Equal("http://127.0.0.1:9001/v1", runtime.GetModelBaseUrl("llama.cpp/Muse"));
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveLocalModel("Muse"));
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveLocalModel("strata/Muse"));
    }

    [Fact]
    public async Task ModelSync_ServerOutage_KeepsTheLastSyncedConfigAndServes()
    {
        var mode = 0;
        var handler = new RouteHandler
        {
            Impl = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("llamaswap-config", StringComparison.Ordinal))
                {
                    return mode switch
                    {
                        0 => Json(new
                        {
                            port = 8080,
                            models = new[]
                            {
                                new { name = "qwen", launchCommand = "llama-server -m q.gguf --port ${PORT}", contextSize = 0, ttl = 300, extraFlags = new string[0], concurrent = false }
                            }
                        }),
                        1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                        _ => throw new HttpRequestException("control plane unreachable")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true, ConcurrentPortBase = 9000 };
        var state = new DaemonRuntimeState("http://localhost", null);
        var deps = new DaemonDependencies(http, modelRuntime, () => new WorkstationSettings(),
            _ => new ProjectBeacon.Cli.Client.AgentHarness.UnavailableAgentRuntime("Unused model-sync test runtime"));
        var sync = new DaemonModelSync(deps, state);
        try
        {
            await sync.SyncNowAsync(CancellationToken.None);
            await modelRuntime.EnsureSwapModelAsync("qwen", CancellationToken.None);
            Assert.True(modelRuntime.Status.Available);
            var startCount = modelRuntime.StartCount;

            mode = 1;
            await sync.SyncNowAsync(CancellationToken.None);
            Assert.True(modelRuntime.Status.Available);
            Assert.Equal(startCount, modelRuntime.StartCount);

            mode = 2;
            await sync.SyncNowAsync(CancellationToken.None);
            Assert.True(modelRuntime.Status.Available);
            Assert.Equal(startCount, modelRuntime.StartCount);
            Assert.Equal("http://127.0.0.1:8080/v1", modelRuntime.GetModelBaseUrl("qwen"));
        }
        finally
        {
            sync.Release();
        }
    }

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private sealed class RouteHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Impl { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        // When non-zero, the /commands path holds the request this long, mimicking the real
        // server's long-poll (?wait=25). Without it the fake returns NoContent instantly and
        // the daemon's command loop tight-re-polls, starving other continuations in-process.
        public TimeSpan CommandsHold { get; set; } = TimeSpan.Zero;

        public int Heartbeats;
        public int Completes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.Contains("heartbeat", StringComparison.Ordinal))
                Interlocked.Increment(ref Heartbeats);
            if (path.Contains("/complete", StringComparison.Ordinal))
                Interlocked.Increment(ref Completes);
            if (CommandsHold > TimeSpan.Zero && path.Contains("/commands", StringComparison.Ordinal))
                await Task.Delay(CommandsHold, cancellationToken);
            return Impl(request);
        }
    }
}
