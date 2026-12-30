using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ProjectBeacon.Cli.Client;

namespace ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Runs the Basalt engine for one model spec (TZ §7.4). Beacon owns the process: it generates
/// the Basalt config file from the unified spec, launches <c>basalt serve</c> on the assigned
/// port, waits for <c>/health</c> to report the model loaded, and supervises the process with
/// the same restart discipline as llama-server. Basalt refuses a start for its settings with
/// exit code 78; that fault is permanent until an explicit stop/reset, not a restart candidate.
/// </summary>
public sealed class BasaltBackend : IModelBackend
{
    /// <summary>Basalt exits with 78 when the configured settings cannot be served (docs/running.md).</summary>
    internal const int RefusedConfigExitCode = 78;

    private const int MaxRestarts = 5;
    private static readonly TimeSpan[] Backoff = new[]
    {
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)
    };

    private readonly HttpClient _http;
    private readonly ModelBackendFsm _fsm = new();
    private readonly object _restartGate = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private Process? _process;
    private int _restartCount;
    private int _stopRequested;
    private bool _readersOpen;
    private OutputTail _outputTail = new();
    private DateTimeOffset _readySince;
    private CancellationTokenSource? _superviseCts;
    private Task? _superviseTask;
    private volatile bool _permanentFault;

    public BasaltBackend() : this(null)
    {
    }

    internal BasaltBackend(HttpMessageHandler? handler)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(5);
    }

    internal TimeSpan HealthPollDelay { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan HealthTimeout { get; set; } = TimeSpan.FromMinutes(5);
    internal TimeSpan SupervisePollDelay { get; set; } = TimeSpan.FromSeconds(2);
    internal Task? Supervision => _superviseTask;
    internal string? ConfigRoot { get; set; }

    public string Name { get; init; } = "";
    public int Port { get; init; }
    internal bool SkipRealProcess { get; init; }
    internal int RestartCount => _restartCount;
    internal Action<string>? Log { get; set; }
    internal Func<int, int>? PortHolderProbe { get; set; }

    public int Endpoint => Port;
    public BackendState State => _fsm.Current;
    public string? Error => _fsm.LastError;
    public long WorkingSetMb { get; private set; }
    public long ActualVramMb { get; private set; }
    public long EstimatedVramMb { get; private set; }
    public long VramFootprintMb { get; private set; }

    public async Task StartAsync(RuntimeModelSpec spec, CancellationToken ct)
    {
        await _startGate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _stopRequested) == 1)
                return;
            await StartCoreAsync(spec, ct);
        }
        finally
        {
            _startGate.Release();
        }
    }

    private async Task StartCoreAsync(RuntimeModelSpec spec, CancellationToken ct)
    {
        if (Volatile.Read(ref _stopRequested) == 1 || _permanentFault)
            return;

        if (_fsm.Current == BackendState.Ready && HasLiveProcess())
        {
            await HealthCheckAsync(ct);
            return;
        }

        if (_fsm.Current != BackendState.Idle && _fsm.Current != BackendState.Faulted)
            return;
        _fsm.TryTransition(BackendState.Starting);
        var sw = Stopwatch.StartNew();

        if (SkipRealProcess)
        {
            ApplyEstimate(spec);
            _fsm.TryTransition(BackendState.Ready);
            _readySince = DateTimeOffset.UtcNow;
            Log?.Invoke($"{Name}: start (skip) {sw.ElapsedMilliseconds}ms");
            return;
        }

        var plan = BasaltLaunchPlan.TryBuild(spec);
        if (plan is null)
        {
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: empty launch command.");
            Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — empty launch command");
            return;
        }
        if (plan.PackPath is null)
        {
            // Fail closed: Beacon never invents a model pack path (TZ §7.5).
            _fsm.TryTransition(BackendState.Faulted,
                $"{Name}: no Basalt model pack. Add a --model <path> entry to the launch command or extra flags.");
            Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — no --model pack path");
            return;
        }

        // A listening port here means a stale or foreign process owns it (TZ §8.5).
        var holder = ProbePortHolder();
        if (holder > 0)
        {
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: port {Port} is already in use by pid {holder}.");
            Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — port {Port} in use by pid {holder}");
            return;
        }

        var configPath = EnsureConfigFile(spec, plan.PackPath);
        var psi = new ProcessStartInfo
        {
            FileName = BasaltLaunchPlan.ResolveExe(plan.Exe),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in plan.ServeArgs)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(configPath);

        var tail = new OutputTail();
        var launched = ProcessRunner.TryStart(psi, tail.Append, tail.Append);
        if (launched.Error != ProcessLaunchError.None || launched.Process is null)
        {
            _fsm.TryTransition(BackendState.Faulted,
                launched.Error == ProcessLaunchError.None
                    ? $"{Name}: failed to start."
                    : launched.ExceptionMessage is null
                        ? $"{Name}: failed to start."
                        : $"{Name}: failed to start: {launched.ExceptionMessage}");
            Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — launch error {launched.Error}");
            return;
        }

        var process = launched.Process;
        await KillProcessAsync();
        _process = process;
        _readersOpen = true;
        _outputTail = tail;

        try
        {
            var deadline = DateTimeOffset.UtcNow + HealthTimeout;
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    var code = SafeExitCode(process);
                    await KillProcessAsync();
                    if (code == RefusedConfigExitCode)
                    {
                        _permanentFault = true;
                        _fsm.TryTransition(BackendState.Faulted,
                            _outputTail.Annotate($"{Name}: Basalt refused the configuration (exit {code}); fix the settings and reload."));
                        Log?.Invoke(_outputTail.Annotate($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — refused config (exit {code})"));
                    }
                    else
                    {
                        _fsm.TryTransition(BackendState.Faulted, _outputTail.Annotate($"{Name}: exited early (code {code})."));
                        Log?.Invoke(_outputTail.Annotate($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — exited early (code {code})"));
                    }
                    return;
                }
                if (await IsModelLoadedAsync(ct))
                {
                    if (Volatile.Read(ref _stopRequested) == 1)
                    {
                        await KillProcessAsync();
                        _fsm.ForceReset();
                        return;
                    }
                    _fsm.TryTransition(BackendState.Ready);
                    _readySince = DateTimeOffset.UtcNow;
                    await ApplyMeasuredAsync(process, spec, ct);
                    StartSupervision(spec);
                    Log?.Invoke($"{Name}: start OK {sw.ElapsedMilliseconds}ms");
                    return;
                }
                await Task.Delay(HealthPollDelay, ct);
            }
        }
        catch (OperationCanceledException)
        {
            await KillProcessAsync();
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: start cancelled.");
            throw;
        }

        await KillProcessAsync();
        _fsm.TryTransition(BackendState.Faulted, _outputTail.Annotate($"{Name}: did not become healthy."));
        Log?.Invoke(_outputTail.Annotate($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — health timeout"));
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        try
        {
            var supervise = DetachSupervision();
            if (supervise is not null)
            {
                try
                {
                    await supervise.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }

            await _startGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_fsm.Current == BackendState.Ready)
                    _fsm.TryTransition(BackendState.Stopping);
                await KillProcessAsync().ConfigureAwait(false);
                ClearFootprint();
                _restartCount = 0;
                _readySince = default;
                _permanentFault = false;
                _fsm.ForceReset();
                Log?.Invoke(SkipRealProcess ? $"{Name}: stop (skip)" : $"{Name}: stop");
            }
            finally
            {
                _startGate.Release();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _stopRequested, 0);
        }

        ct.ThrowIfCancellationRequested();
    }

    public async Task<bool> HealthCheckAsync(CancellationToken ct)
    {
        var healthy = await IsModelLoadedAsync(ct);
        if (healthy)
        {
            if (_fsm.Current is BackendState.Starting or BackendState.Idle)
                _fsm.TryTransition(BackendState.Ready);
            // The metrics endpoint answers while the model is loaded; refresh the measured
            // footprint on every health pass so the status surfaces stay current.
            ActualVramMb = await ReadActualVramMbAsync(ct);
            VramFootprintMb = ActualVramMb > 0 ? ActualVramMb : EstimatedVramMb;
        }
        else if (_process is { HasExited: true } && _fsm.Current != BackendState.Idle)
        {
            var code = SafeExitCode(_process);
            if (code == RefusedConfigExitCode)
                _permanentFault = true;
            _fsm.TryTransition(BackendState.Faulted, _outputTail.Annotate($"{Name}: process exited."));
        }
        return healthy;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        var supervise = DetachSupervision();
        try { supervise?.Wait(TimeSpan.FromSeconds(5)); } catch { }
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
            if (_readersOpen)
            {
                try { _process.CancelOutputRead(); } catch { }
                try { _process.CancelErrorRead(); } catch { }
            }
        }
        _process?.Dispose();
        _process = null;
        _http.Dispose();
        _startGate.Dispose();
    }

    /// <summary>
    /// Basalt answers /health while weights load; ready means the JSON body reports
    /// <c>"loaded": true</c>. A 503 (the --health-loading mode) or any unparsable body is
    /// not ready (TZ §7.4: readiness comes from the inference API, not just the port).
    /// </summary>
    private async Task<bool> IsModelLoadedAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"http://127.0.0.1:{Port}/health", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return false;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return IsLoadedBody(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    internal static bool IsLoadedBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("loaded", out var loaded)
                && loaded.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool HasLiveProcess() => _process is { HasExited: false };

    private async Task KillProcessAsync()
    {
        var process = _process;
        _process = null;
        if (process is null)
            return;
        await ProcessControl.KillAsync(process);
        _readersOpen = false;
        try { process.Dispose(); } catch { }
    }

    private int ProbePortHolder()
    {
        var probe = PortHolderProbe;
        if (probe is null)
            return 0;
        try
        {
            return probe(Port);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; } catch { return -1; }
    }

    private static long ReadWorkingSetMb(Process p)
    {
        try { return p.WorkingSet64 / (1024 * 1024); } catch { return 0; }
    }

    private string EnsureConfigFile(RuntimeModelSpec spec, string packPath)
    {
        var root = ConfigRoot ?? WorkstationSettings.DefaultModelsRoot;
        var dir = Path.Combine(root, SanitizeDirName(Name));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "basalt_config.json");
        File.WriteAllText(file, BuildConfigJson(spec, packPath, Port));
        return file;
    }

    private static string SanitizeDirName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "model" : cleaned;
    }

    /// <summary>
    /// The Basalt config file (version 2) for one model: the pack path, the alias inference
    /// clients address, the context cap, and the port Beacon assigned (docs: basalt_config.json).
    /// </summary>
    internal static string BuildConfigJson(RuntimeModelSpec spec, string packPath, int port)
    {
        var model = JsonSerializer.Serialize(packPath);
        var alias = JsonSerializer.Serialize(spec.ModelName);
        var maxContext = spec.ContextSize > 0
            ? $",{Environment.NewLine}      \"max-context\": {spec.ContextSize.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        var portText = port.ToString(CultureInfo.InvariantCulture);
        return "{" + Environment.NewLine
            + "  \"version\": 2," + Environment.NewLine
            + "  \"models\": [" + Environment.NewLine
            + "    {" + Environment.NewLine
            + "      \"model\": " + model + "," + Environment.NewLine
            + "      \"alias\": " + alias + maxContext + Environment.NewLine
            + "    }" + Environment.NewLine
            + "  ]," + Environment.NewLine
            + "  \"server\": {" + Environment.NewLine
            + "    \"port\": " + portText + Environment.NewLine
            + "  }" + Environment.NewLine
            + "}";
    }

    private void ApplyEstimate(RuntimeModelSpec spec)
    {
        WorkingSetMb = 0;
        ActualVramMb = 0;
        EstimatedVramMb = VramEstimate.FromSpec(spec);
        VramFootprintMb = EstimatedVramMb;
    }

    private async Task ApplyMeasuredAsync(Process process, RuntimeModelSpec spec, CancellationToken ct)
    {
        WorkingSetMb = ReadWorkingSetMb(process);
        EstimatedVramMb = VramEstimate.FromSpec(spec);
        ActualVramMb = await ReadActualVramMbAsync(ct).ConfigureAwait(false);
        VramFootprintMb = ActualVramMb > 0 ? ActualVramMb : EstimatedVramMb;
    }

    /// <summary>
    /// Basalt exposes the loaded-model VRAM through <c>/metrics?format=prometheus</c> as
    /// <c>basalt_gpu_memory_used_bytes{gpu,name}</c> samples (docs: running.md). The samples
    /// are summed across GPU labels; an unreachable or unparsable endpoint leaves the actual
    /// measurement at 0 and the estimate in charge of the footprint (TZ §7.4).
    /// </summary>
    private async Task<long> ReadActualVramMbAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http
                .GetAsync($"http://127.0.0.1:{Port}/metrics?format=prometheus", ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return 0;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var bytes = ParseGpuMemoryUsedBytes(body);
            return bytes > 0 ? bytes / (1024 * 1024) : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
    }

    internal static long ParseGpuMemoryUsedBytes(string prometheus)
    {
        const string metric = "basalt_gpu_memory_used_bytes";
        long total = 0;
        foreach (var raw in prometheus.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(metric, StringComparison.Ordinal))
                continue;
            // The *_peak variants share the metric prefix; only the exact sample matches.
            var afterName = line[metric.Length..];
            if (afterName.Length > 0 && afterName[0] != '{' && afterName[0] != ' ')
                continue;
            var close = line.IndexOf('}');
            var rest = close >= 0 ? line[(close + 1)..] : line[metric.Length..];
            var value = rest.Trim().Split(' ')[0];
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sample))
                total += (long)sample;
        }
        return total;
    }

    private void ClearFootprint()
    {
        WorkingSetMb = 0;
        ActualVramMb = 0;
        EstimatedVramMb = 0;
        VramFootprintMb = 0;
    }

    private void StartSupervision(RuntimeModelSpec spec)
    {
        if (Volatile.Read(ref _stopRequested) == 1)
            return;
        if (_superviseTask is { IsCompleted: false })
            return;
        _superviseCts?.Dispose();
        var cts = new CancellationTokenSource();
        _superviseCts = cts;
        _superviseTask = SuperviseLoopAsync(spec, cts.Token);
    }

    private Task? DetachSupervision()
    {
        var cts = _superviseCts;
        var task = _superviseTask;
        _superviseCts = null;
        _superviseTask = null;
        try { cts?.Cancel(); } catch { }
        if (task is null)
            cts?.Dispose();
        else
            _ = task.ContinueWith(_ => cts?.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return task;
    }

    private async Task SuperviseLoopAsync(RuntimeModelSpec spec, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _stopRequested) == 0)
            {
                try
                {
                    await Task.Delay(SupervisePollDelay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested || Volatile.Read(ref _stopRequested) == 1)
                    return;

                if (HasLiveProcess())
                {
                    if (_readySince != default && DateTimeOffset.UtcNow - _readySince > Backoff[^1])
                    {
                        lock (_restartGate)
                            _restartCount = 0;
                    }
                    continue;
                }

                var exitCode = _process is null ? -1 : SafeExitCode(_process);
                await KillProcessAsync().ConfigureAwait(false);

                if (exitCode == RefusedConfigExitCode)
                {
                    _permanentFault = true;
                    _fsm.TryTransition(BackendState.Faulted,
                        _outputTail.Annotate($"{Name}: Basalt refused the configuration (exit {exitCode}); fix the settings and reload."));
                    Log?.Invoke(_outputTail.Annotate($"{Name}: refused config (exit {exitCode}) — not restarting"));
                    return;
                }

                TimeSpan delay;
                lock (_restartGate)
                {
                    if (_restartCount >= MaxRestarts)
                    {
                        _fsm.TryTransition(BackendState.Faulted, _outputTail.Annotate($"{Name}: restart limit reached ({MaxRestarts})."));
                        Log?.Invoke(_outputTail.Annotate($"{Name}: crash — restart limit ({MaxRestarts}) reached, giving up"));
                        return;
                    }
                    delay = Backoff[_restartCount];
                    _restartCount++;
                    Log?.Invoke(_outputTail.Annotate($"{Name}: crash detected, restart {_restartCount}/{MaxRestarts} (backoff {delay.TotalSeconds:0}s)"));
                }

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested || Volatile.Read(ref _stopRequested) == 1)
                    return;

                _fsm.ForceReset();
                try
                {
                    await _startGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref _stopRequested) == 1)
                            return;
                        await StartCoreAsync(spec, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _startGate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>
/// The parsed serve invocation for one Basalt model. Beacon owns the config file and the API
/// port, so <c>--model</c> (the pack-path convention token), <c>--config</c>, and <c>--port</c>
/// are removed from the user's arguments; everything else passes through (TZ §7.4, stage-6
/// design §3.3). The prebuilt command line already carries the catalog row's extra flags, so
/// they are not appended a second time.
/// </summary>
internal sealed record BasaltLaunchPlan(string Exe, IReadOnlyList<string> ServeArgs, string? PackPath)
{
    internal static BasaltLaunchPlan? TryBuild(RuntimeModelSpec spec)
    {
        var (exe, args) = CommandLineSplit.Split(spec.LaunchCommand);
        if (string.IsNullOrWhiteSpace(exe))
            return null;

        // LaunchCommand is the prebuilt catalog line and already carries the row's extra flags.
        // Appending ExtraFlags again duplicates them, and a spaced entry ("--gpu 0") would become
        // one argv element the engine rejects as an unknown flag.
        string? packPath = null;
        var kept = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--model=", StringComparison.Ordinal))
            {
                packPath = token["--model=".Length..];
                continue;
            }
            if (token == "--model" && i + 1 < args.Length)
            {
                packPath = args[++i];
                continue;
            }
            if (token == "--config")
            {
                i++; // Beacon generates the config file; a user-supplied path is dropped.
                continue;
            }
            if (token.StartsWith("--config=", StringComparison.Ordinal)
                || token == "--port"
                || token.StartsWith("--port=", StringComparison.Ordinal))
            {
                if (token == "--port" && i + 1 < args.Length)
                    i++;
                continue;
            }
            kept.Add(token);
        }

        return new BasaltLaunchPlan(exe, kept, string.IsNullOrWhiteSpace(packPath) ? null : packPath!.Trim());
    }

    internal static string ResolveExe(string exe) =>
        exe.Contains('/') || exe.Contains('\\') ? exe : WorkstationProbe.Which(exe) ?? exe;
}