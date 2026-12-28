using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ProjectBeacon.Cli.Client;

namespace ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Manages a Strata server for one model spec through the Strata Terminal CLI (TZ §7.5). The
/// server is detached: Beacon starts it with <c>strata launch --yes --no-tui --output json
/// --port &lt;n&gt;</c> (the CLI downloads what is missing, serves, and returns), confirms
/// readiness through the OpenAI-compatible endpoint, and stops it with <c>strata launch
/// --stop</c>. Beacon never holds or kills the server process, so there is no process
/// supervision; a dead server is faulted by the readiness probe and relaunched on the next
/// configuration tick.
/// </summary>
public sealed class StrataBackend : IModelBackend
{
    private readonly HttpClient _http;
    private readonly ModelBackendFsm _fsm = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private int _stopRequested;
    private DateTimeOffset _readySince;

    public StrataBackend() : this(null)
    {
    }

    internal StrataBackend(HttpMessageHandler? handler)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(5);
    }

    internal TimeSpan HealthPollDelay { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan HealthTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Budget for one <c>strata launch</c> run. The first launch downloads the engine and the
    /// model pack (tens of GB), so the default is generous; tests lower it.
    /// </summary>
    internal TimeSpan LaunchTimeout { get; set; } = TimeSpan.FromMinutes(60);

    internal TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Test seam: replaces the blocking <c>strata launch</c> run. The default runs the CLI
    /// through <see cref="ProcessRunner.RunAsync"/>.
    /// </summary>
    internal Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut)>>? LaunchRunner { get; set; }

    public string Name { get; init; } = "";
    public int Port { get; init; }
    internal bool SkipRealProcess { get; init; }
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
        if (Volatile.Read(ref _stopRequested) == 1)
            return;

        if (_fsm.Current == BackendState.Ready)
        {
            if (await IsServingAsync(ct))
                return;
            // The detached server died; fault so the next tick relaunches through the CLI.
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: the Strata server stopped answering.");
            Log?.Invoke($"{Name}: server not answering — will relaunch");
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

        var plan = StrataLaunchPlan.TryBuild(spec, Port);
        if (plan is null)
        {
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: empty launch command.");
            Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — empty launch command");
            return;
        }

        // A listening port here means a stale or foreign server owns it (TZ §8.5); launching
        // into it would only produce an unexplained failure loop.
        var holder = ProbePortHolder();
        if (holder > 0)
        {
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: port {Port} is already in use by pid {holder}.");
            Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — port {Port} in use by pid {holder}");
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = StrataLaunchPlan.ResolveExe(plan.Exe),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var a in plan.Args)
            psi.ArgumentList.Add(a);

        try
        {
            var run = LaunchRunner;
            var (exitCode, stdout, stderr, timedOut) = run is null
                ? await ProcessRunner.RunAsync(psi, LaunchTimeout, ct)
                : await run(psi, LaunchTimeout, ct);
            if (timedOut)
            {
                _fsm.TryTransition(BackendState.Faulted, $"{Name}: strata launch timed out.");
                Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — launch timed out");
                return;
            }
            if (exitCode != 0)
            {
                _fsm.TryTransition(BackendState.Faulted,
                    $"{Name}: strata launch failed (exit {exitCode}): {Excerpt(stderr)}");
                Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — exit {exitCode}");
                return;
            }
            LogLaunchResult(stdout);

            var deadline = DateTimeOffset.UtcNow + HealthTimeout;
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                if (await IsServingAsync(ct))
                {
                    if (Volatile.Read(ref _stopRequested) == 1)
                    {
                        _fsm.ForceReset();
                        return;
                    }
                    _fsm.TryTransition(BackendState.Ready);
                    _readySince = DateTimeOffset.UtcNow;
                    ApplyEstimate(spec);
                    Log?.Invoke($"{Name}: start OK {sw.ElapsedMilliseconds}ms");
                    return;
                }
                await Task.Delay(HealthPollDelay, ct);
            }
        }
        catch (OperationCanceledException)
        {
            _fsm.TryTransition(BackendState.Faulted, $"{Name}: start cancelled.");
            throw;
        }

        _fsm.TryTransition(BackendState.Faulted, $"{Name}: did not become healthy.");
        Log?.Invoke($"{Name}: start FAILED {sw.ElapsedMilliseconds}ms — health timeout");
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        try
        {
            await _startGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_fsm.Current == BackendState.Ready)
                    _fsm.TryTransition(BackendState.Stopping);
                await RunStopAsync().ConfigureAwait(false);
                ClearFootprint();
                _readySince = default;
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

    /// <summary>
    /// <c>strata launch --stop</c> is the engine's official stop contract. It is best effort:
    /// a server that already died answers with an error the caller must not fail on.
    /// </summary>
    private async Task RunStopAsync()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = StrataLaunchPlan.ResolveExe("strata"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };
            psi.ArgumentList.Add("launch");
            psi.ArgumentList.Add("--stop");
            var (exitCode, _, stderr, timedOut) = await ProcessRunner.RunAsync(psi, StopTimeout).ConfigureAwait(false);
            if (timedOut || exitCode != 0)
                Log?.Invoke($"{Name}: stop reported exit {exitCode}{(timedOut ? " (timed out)" : $" {Excerpt(stderr)}".TrimEnd())}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"{Name}: stop failed: {ex.Message}");
        }
    }

    public async Task<bool> HealthCheckAsync(CancellationToken ct)
    {
        var healthy = await IsServingAsync(ct);
        if (healthy && _fsm.Current is BackendState.Starting or BackendState.Idle)
            _fsm.TryTransition(BackendState.Ready);
        return healthy;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        _http.Dispose();
        _startGate.Dispose();
    }

    /// <summary>
    /// Readiness through the OpenAI-compatible surface the Strata serve layer is confirmed to
    /// expose (TZ §7.5: the inference API, not just the port).
    /// </summary>
    private async Task<bool> IsServingAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"http://127.0.0.1:{Port}/v1/models", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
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

    /// <summary>
    /// The launch JSON shape is not confirmed field by field (stage-6 design §7 Q5): log the
    /// first address-like property found, or a short raw excerpt, and never fail on it.
    /// </summary>
    private void LogLaunchResult(string stdout)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "url", "address", "baseUrl", "base_url", "endpoint" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        Log?.Invoke($"{Name}: strata launch reported {key}={value.GetString()}");
                        return;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        var excerpt = Excerpt(stdout);
        if (!string.IsNullOrWhiteSpace(excerpt))
            Log?.Invoke($"{Name}: strata launch output: {excerpt}");
    }

    private static string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var trimmed = text.Trim();
        return trimmed.Length > 300 ? trimmed[..300] : trimmed;
    }

    private void ApplyEstimate(RuntimeModelSpec spec)
    {
        WorkingSetMb = 0;
        ActualVramMb = 0;
        EstimatedVramMb = VramEstimate.FromSpec(spec);
        VramFootprintMb = EstimatedVramMb;
    }

    private void ClearFootprint()
    {
        WorkingSetMb = 0;
        ActualVramMb = 0;
        EstimatedVramMb = 0;
        VramFootprintMb = 0;
    }
}

/// <summary>
/// The parsed Strata launch invocation. Beacon must control the machine-readable, non-interactive
/// form, so <c>--yes</c>, <c>--no-tui</c>, <c>--output</c>, <c>--port</c>, and the control verbs
/// (<c>--plan</c>, <c>--status</c>, <c>--stop</c>, <c>--show-key</c>) are stripped from the user's
/// arguments and re-added by the adapter; model selection flags and the catalog row's extra flags
/// ride the same pass-through (TZ §7.5; stage-6 design §7 Q6).
/// </summary>
internal sealed record StrataLaunchPlan(string Exe, IReadOnlyList<string> Args)
{
    internal static StrataLaunchPlan? TryBuild(RuntimeModelSpec spec, int port)
    {
        var (exe, args) = CommandLineSplit.Split(spec.LaunchCommand);
        if (string.IsNullOrWhiteSpace(exe))
            return null;

        // Extra flags ride the pass-through like command args; control tokens are stripped from
        // the merged list so Beacon's own machine-readable form always wins.
        var passThrough = args
            .Concat(spec.ExtraFlags.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()))
            .ToList();
        var kept = StripControlArgs(passThrough);
        kept.Add("--yes");
        kept.Add("--no-tui");
        kept.Add("--output");
        kept.Add("json");
        kept.Add("--port");
        kept.Add(port.ToString(CultureInfo.InvariantCulture));
        return new StrataLaunchPlan(exe, kept);
    }

    internal static List<string> StripControlArgs(IReadOnlyList<string> args)
    {
        var kept = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token is "--yes" or "--no-tui" or "--plan" or "--status" or "--stop" or "--show-key")
                continue;
            if (token == "--output" || token == "--port")
            {
                i++; // Value flag: the adapter re-adds its own.
                continue;
            }
            if (token.StartsWith("--output=", StringComparison.Ordinal)
                || token.StartsWith("--port=", StringComparison.Ordinal))
                continue;
            kept.Add(token);
        }
        return kept;
    }

    internal static string ResolveExe(string exe) =>
        exe.Contains('/') || exe.Contains('\\') ? exe : WorkstationProbe.Which(exe) ?? exe;
}