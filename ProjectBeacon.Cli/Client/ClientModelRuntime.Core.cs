namespace ProjectBeacon.Cli.Client;

using Application.Runtime;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelSwapping;

public sealed partial class ClientModelRuntime
{
    /// <summary>Workstation runtime metrics sink (TZ §19); null keeps every recording call a no-op.</summary>
    internal RuntimeMetricsCollector? Metrics { get; set; }

    /// <summary>Whether a local model belongs to the resident group and may run alongside other models.</summary>
    internal bool IsModelConcurrent(string name)
        => GetModelResidency(name) == ModelResidencyPolicy.Resident;

    /// <summary>
    /// Residency policy of a configured local model. Unknown names and unparseable configuration
    /// resolve to exclusive, the safe default for the scheduler.
    /// </summary>
    internal ModelResidencyPolicy GetModelResidency(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || _lastSpecs is null)
            return ModelResidencyPolicy.Exclusive;

        var spec = _lastSpecs.FirstOrDefault(
            m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        return spec?.Residency ?? ModelResidencyPolicy.Exclusive;
    }

    /// <summary>
    /// Resolves an engine-qualified backend key. Legacy name-only references are accepted only
    /// when they identify exactly one configured local backend; ambiguous or stale selections fail closed.
    /// </summary>
    internal (string RuntimeKey, string ModelName) ResolveLocalModel(string selectedModel)
    {
        if (string.IsNullOrWhiteSpace(selectedModel))
            throw new InvalidOperationException("A local model selection is required.");
        var specs = _lastSpecs ?? throw new InvalidOperationException(
            "The local model runtime configuration has not been synchronized.");
        var requested = selectedModel.Trim();
        var exact = specs.Where(spec => string.Equals(spec.Name, requested, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length == 1)
            return (exact[0].Name, exact[0].ModelName);
        if (exact.Length > 1)
            throw new InvalidOperationException($"Local model runtime key '{requested}' is duplicated.");

        var legacy = specs.Where(spec => string.Equals(spec.ModelName, requested, StringComparison.OrdinalIgnoreCase))
            .GroupBy(spec => spec.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (legacy.Length == 1)
            return (legacy[0].Name, legacy[0].ModelName);
        if (legacy.Length > 1)
            throw new InvalidOperationException(
                $"Legacy local model reference '{requested}' is ambiguous across engines. Select the model again.");

        throw new InvalidOperationException(
            $"Selected local model '{requested}' is not present in the synchronized workstation runtime configuration.");
    }

    /// <summary>
    /// Resolves a model for an already queued chat turn. Older commands persisted the
    /// unqualified beacon-local/model form before engine-qualified ids were introduced.
    /// Preserve that legacy form only while no catalog has ever been synchronized; once a
    /// catalog exists, missing and ambiguous identities remain fail-closed.
    /// Pipeline launches use ResolveLocalModel directly after a fresh config sync.
    /// </summary>
    internal (string RuntimeKey, string ModelName) ResolveLocalModelForSession(string selectedModel)
    {
        if (string.IsNullOrWhiteSpace(selectedModel))
            throw new InvalidOperationException("A local model selection is required.");

        var requested = selectedModel.Trim();
        if (_lastSpecs is null && !requested.Contains('/', StringComparison.Ordinal))
            return (requested, requested);

        return ResolveLocalModel(requested);
    }

    /// <summary>
    /// Returns the actual llama-server endpoint for an in-process backend. The caller must hold
    /// the model execution scheduler's read lease so a lifecycle tick cannot replace its process.
    /// </summary>
    internal string GetModelBaseUrl(string name)
    {
        var specs = _lastSpecs ?? throw new InvalidOperationException("The local model configuration is not available.");

        var loaded = Status.LoadedModels?.FirstOrDefault(
            model => string.Equals(model.RuntimeKey ?? model.Name, name, StringComparison.OrdinalIgnoreCase));
        if (!string.Equals(loaded?.State, "ready", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Local model '{name}' is not loaded and ready.");

        var residentIndex = 0;
        foreach (var spec in specs)
        {
            if (spec.Residency == ModelResidencyPolicy.Resident)
            {
                if (string.Equals(spec.Name, name, StringComparison.OrdinalIgnoreCase))
                    return $"http://127.0.0.1:{ConcurrentPortBase + residentIndex}/v1";
                residentIndex++;
            }
            else if (string.Equals(spec.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return $"http://127.0.0.1:{_port}/v1";
            }
        }

        throw new InvalidOperationException($"Local model '{name}' is not present in the active model runtime configuration.");
    }

    /// <summary>
    /// Endpoint for running a local model. Before the first configuration sync every model
    /// behaves like an exclusive swap-slot model on the configured port, matching the
    /// <see cref="GetModelResidency"/> default.
    /// </summary>
    internal string GetLocalModelBaseUrl(string name)
        => _lastSpecs is null
            ? $"http://127.0.0.1:{_port}/v1"
            : GetModelBaseUrl(name);

    private enum AdmissionOutcome
    {
        Admitted,
        CapacityShort,
        ProbeFailed
    }

    private async Task<AdmissionOutcome> AdmitAsync(long need, CancellationToken ct)
    {
        if (need <= 0)
            return AdmissionOutcome.Admitted;
        VramReading reading;
        try
        {
            reading = await VramChecker.ReadFreeAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AdmissionOutcome.ProbeFailed;
        }

        if (reading.QueryFailed)
            return AdmissionOutcome.ProbeFailed;
        if (reading.FreeMb < 0)
            return AdmissionOutcome.Admitted;
        return reading.FreeMb >= need ? AdmissionOutcome.Admitted : AdmissionOutcome.CapacityShort;
    }

    private static long Footprint(IModelBackend backend, RuntimeModelSpec spec)
    {
        if (backend.ActualVramMb > 0)
            return backend.ActualVramMb;
        if (backend.EstimatedVramMb > 0)
            return backend.EstimatedVramMb;
        return VramEstimate.FromSpec(spec);
    }

    private long ReservedExcept(string name)
    {
        long sum = 0;
        foreach (var backend in _own.Values)
        {
            if (backend.Name == name)
                continue;
            if (backend.State is not (BackendState.Ready or BackendState.Starting))
                continue;
            sum += backend.ActualVramMb > 0 ? backend.ActualVramMb : backend.EstimatedVramMb;
        }

        return sum;
    }

    private bool IsEvicted(string name)
    {
        lock (_usageSync)
            return _evicted.Contains(name);
    }

    /// <summary>
    /// Unloads a loaded model whose catalog idle TTL elapsed without a new demand or request.
    /// TTL 0 keeps the loaded model (legacy semantics). An exclusive eviction also clears the
    /// swap preference; a resident eviction stays sticky until the model is touched again.
    /// </summary>
    private async Task EvictIdleAsync(CancellationToken ct)
    {
        if (_lastSpecs is null)
            return;
        var now = UtcNow();
        foreach (var (name, backend) in _own.ToList())
        {
            if (backend.State != BackendState.Ready)
                continue;
            var spec = _lastSpecs.FirstOrDefault(
                m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            if (spec is null || spec.TtlSeconds <= 0)
                continue;
            DateTimeOffset last;
            lock (_usageSync)
            {
                if (!_lastUsed.TryGetValue(name, out last))
                    continue;
            }
            var idle = now - last;
            if (idle < TimeSpan.FromSeconds(spec.TtlSeconds))
                continue;
            await EvictAsync(name, $"unloaded after {(int)idle.TotalSeconds}s idle (TTL {spec.TtlSeconds}s); the next request loads it again.", ct);
        }
    }

    private async Task EvictAsync(string name, string reason, CancellationToken ct)
    {
        if (!_own.TryGetValue(name, out var backend))
            return;
        var stopWatch = Stopwatch.StartNew();
        await backend.StopAsync(ct);
        Metrics?.RecordStop(stopWatch.Elapsed.TotalMilliseconds);
        backend.Dispose();
        _own.Remove(name);
        _coordinator.Unregister(name);
        lock (_usageSync)
        {
            _evicted.Add(name);
            if (string.Equals(_desiredSwapModel, name, StringComparison.OrdinalIgnoreCase))
                _desiredSwapModel = null;
        }
        Log?.Invoke($"{name}: {reason}");
    }

    /// <summary>
    /// Picks the least recently used loaded resident as an eviction candidate when a demanded
    /// model cannot be admitted; a model that was never touched sorts oldest.
    /// </summary>
    private bool PickResidentVictim(string demanded, out string? victim)
    {
        victim = null;
        var oldest = DateTimeOffset.MaxValue;
        foreach (var backend in _own.Values)
        {
            if (string.Equals(backend.Name, demanded, StringComparison.OrdinalIgnoreCase))
                continue;
            if (backend.State is not (BackendState.Ready or BackendState.Starting))
                continue;
            var spec = _lastSpecs?.FirstOrDefault(
                m => string.Equals(m.Name, backend.Name, StringComparison.OrdinalIgnoreCase));
            if (spec?.Residency != ModelResidencyPolicy.Resident)
                continue;
            lock (_usageSync)
            {
                var last = _lastUsed.TryGetValue(backend.Name, out var touched) ? touched : DateTimeOffset.MinValue;
                if (last < oldest)
                {
                    oldest = last;
                    victim = backend.Name;
                }
            }
        }

        return victim is not null;
    }

    private async Task StopOwnBackendsAsync(CancellationToken ct)
    {
        foreach (var backend in _own.Values)
        {
            await backend.StopAsync(ct);
            backend.Dispose();
            _coordinator.Deactivate(backend.Name);
        }
        _coordinator.UnregisterAll();
    }

    /// <summary>
    /// Remembers which swap-group model to keep resident; survives heartbeat ticks. Naming a
    /// model is a demand: it also refreshes the idle clock and clears a sticky eviction.
    /// </summary>
    internal void PreferSwapModel(string? name)
    {
        _desiredSwapModel = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        TouchModel(name);
    }

    internal Task EnsureSwapModelAsync(string? name, CancellationToken ct)
    {
        PreferSwapModel(name);
        if (_lastSpecs is not null)
            return TickCoreAsync(_lastSpecs, _port, ct);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Test seams for the readiness wait: how long a demand-driven ensure keeps re-ticking for a
    /// model that has not become ready yet, and the pause between re-ticks.
    /// </summary>
    internal TimeSpan ModelReadyWaitBudget { get; set; } = TimeSpan.FromSeconds(120);
    internal TimeSpan ModelReadyPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Names the model as the swap demand, ticks, and keeps re-ticking until the model is ready.
    /// One tick can only defer a start: a stale free-VRAM reading right after the previous model's
    /// process released its memory, or a busy swap group. A deferral is transient, so a request
    /// that needs the model waits for the runtime to load it instead of failing on the first
    /// deferred tick. Throws when the backend faults or the wait budget elapses.
    /// </summary>
    internal async Task EnsureModelReadyAsync(string? name, CancellationToken ct)
    {
        PreferSwapModel(name);
        if (_lastSpecs is null || string.IsNullOrWhiteSpace(name))
            return;

        var trimmed = name.Trim();
        var spec = _lastSpecs.FirstOrDefault(
            m => string.Equals(m.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        // An unknown or attached model is never process-managed here; leave the configuration
        // error to the caller instead of waiting out the budget for a model that cannot load.
        if (spec is null || spec.Residency == ModelResidencyPolicy.Attached)
            return;

        var pollInterval = ModelReadyPollInterval > TimeSpan.Zero
            ? ModelReadyPollInterval
            : TimeSpan.FromMilliseconds(10);
        var waitWatch = Stopwatch.StartNew();
        var firstTick = true;
        var announcedWait = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Only the first tick logs the admission deferral; the wait announcement below covers
            // the retry window so a long wait cannot spam one deferral line per re-tick.
            await TickCoreAsync(_lastSpecs, _port, ct, logAdmissionDeferral: firstTick);
            firstTick = false;

            var backend = OwnedBackend(trimmed);
            if (backend is { State: BackendState.Ready })
                return;
            if (backend is { State: BackendState.Faulted })
                throw new InvalidOperationException(
                    backend.Error is { Length: > 0 } error
                        ? $"Local model '{trimmed}' failed to start: {error}"
                        : $"Local model '{trimmed}' failed to start.");

            if (!announcedWait)
            {
                announcedWait = true;
                Log?.Invoke($"{trimmed}: not ready after the first tick; waiting up to {(int)ModelReadyWaitBudget.TotalSeconds}s for the runtime to load it.");
            }

            if (waitWatch.Elapsed >= ModelReadyWaitBudget)
                throw new InvalidOperationException(
                    $"Local model '{trimmed}' did not become ready within {(int)ModelReadyWaitBudget.TotalSeconds}s; the runtime keeps deferring its start (check free VRAM and the model configuration).");

            await Task.Delay(pollInterval, ct);
        }
    }

    private IModelBackend? OwnedBackend(string name)
    {
        foreach (var backend in _own.Values)
        {
            if (string.Equals(backend.Name, name, StringComparison.OrdinalIgnoreCase))
                return backend;
        }

        return null;
    }

    /// <summary>
    /// Mirrors the launch-template semantics: ${PORT} in a launch command becomes the port
    /// this device assigned to the model.
    /// </summary>
    internal static RuntimeModelSpec AssignPort(RuntimeModelSpec spec, int port) =>
        spec.LaunchCommand.Contains("${PORT}", StringComparison.Ordinal)
            ? spec with { LaunchCommand = spec.LaunchCommand.Replace("${PORT}", port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) }
            : spec;

    private async Task TickCoreAsync(IReadOnlyList<RuntimeModelSpec> specs, int port, CancellationToken ct, bool logAdmissionDeferral = true)
    {
        if (port > 0)
            _port = port;

        // Idle eviction runs before the desired set is computed: a TTL eviction clears the swap
        // preference, and the tick must not immediately reload what it just unloaded.
        await EvictIdleAsync(ct);

        // Demand-driven slot: the exclusive model loads only when a real request named it.
        // No demand means no load; an idle machine holds no model memory.
        var swapSpec = _desiredSwapModel is null
            ? null
            : specs.FirstOrDefault(s => string.Equals(s.Name, _desiredSwapModel, StringComparison.OrdinalIgnoreCase)
                                        && s.Residency != ModelResidencyPolicy.Resident);

        var desired = new Dictionary<string, (RuntimeModelSpec Spec, int Port)>(StringComparer.Ordinal);
        var residentIndex = 0;
        foreach (var spec in specs)
        {
            if (spec.Residency == ModelResidencyPolicy.Resident)
            {
                // An evicted resident keeps its port slot so the index mapping with
                // GetModelBaseUrl stays stable; it reloads on the next touch.
                var p = ConcurrentPortBase + residentIndex++;
                if (IsEvicted(spec.Name))
                    continue;
                desired[spec.Name] = (AssignPort(spec, p), p);
            }
            else if (swapSpec is not null && spec.Name == swapSpec.Name)
                desired[spec.Name] = (AssignPort(spec, _port), _port);
        }

        foreach (var name in _own.Keys.Where(k => !desired.ContainsKey(k)).ToList())
        {
            var stopWatch = Stopwatch.StartNew();
            await _own[name].StopAsync(ct);
            Metrics?.RecordStop(stopWatch.Elapsed.TotalMilliseconds);
            _own[name].Dispose();
            _own.Remove(name);
            _coordinator.Unregister(name);
        }

        foreach (var (name, (spec, p)) in desired)
        {
            _coordinator.Register(name, spec.Residency != ModelResidencyPolicy.Exclusive);

            if (spec.Residency == ModelResidencyPolicy.Exclusive && _coordinator.IsGroupBusy("swap"))
                continue;

            if (_own.TryGetValue(name, out var backend) && backend.Endpoint != p)
            {
                var stopWatch = Stopwatch.StartNew();
                await backend.StopAsync(ct);
                Metrics?.RecordStop(stopWatch.Elapsed.TotalMilliseconds);
                backend.Dispose();
                _coordinator.Deactivate(name);
                _own.Remove(name);
                backend = null;
            }

            var cost = backend is not null ? Footprint(backend, spec) : VramEstimate.FromSpec(spec);
            var outcome = await AdmitAsync(ReservedExcept(name) + cost, ct);
            if (outcome == AdmissionOutcome.CapacityShort)
            {
                // The named demand outranks idle residents: free the least recently used
                // resident hold, one at a time, until the demanded model fits. A probe
                // failure is not a capacity short and never evicts anything.
                while (PickResidentVictim(name, out var victim))
                {
                    await EvictAsync(victim!, "VRAM pressure: the demanded model needs the memory a resident holds.", ct);
                    outcome = await AdmitAsync(ReservedExcept(name) + cost, ct);
                    if (outcome != AdmissionOutcome.CapacityShort)
                        break;
                }
            }

            if (outcome != AdmissionOutcome.Admitted)
            {
                // A silent skip would look like the model simply never starts; chat would only
                // see "not loaded and ready" with no hint that VRAM admission refused it.
                Metrics?.RecordAdmissionRejected();
                if (logAdmissionDeferral)
                    Log?.Invoke($"{name}: start deferred, VRAM admission failed for the {cost} MiB estimate.");
                continue;
            }

            if (backend is null)
            {
                StartCount++;
                backend = CreateBackend(name, p, spec);
                _own[name] = backend;
            }
            var wasFaulted = backend.State == BackendState.Faulted;
            var startWatch = Stopwatch.StartNew();
            try
            {
                await backend.StartAsync(spec, ct);
                Metrics?.RecordStart(startWatch.Elapsed.TotalMilliseconds);
                if (backend.State == BackendState.Ready)
                {
                    // The idle clock starts at load completion; a request refreshes it via TouchModel.
                    TouchModel(name);
                    _coordinator.TryActivate(name);
                    if (wasFaulted)
                        Metrics?.RecordRecovery();
                    if (p == _port && Metrics is not null)
                    {
                        // The swap-slot model just became ready: that activation is the switch.
                        var from = Status.LoadedModel;
                        var elapsedMs = startWatch.Elapsed.TotalMilliseconds;
                        Metrics.RecordModelSwitch(elapsedMs);
                        Metrics.RecordSwitch(name, from, elapsedMs, "ready");
                    }
                }
                else if (backend.State == BackendState.Faulted)
                {
                    Metrics?.RecordStartFailure();
                    if (p == _port && Metrics is not null)
                        Metrics.RecordSwitch(name, Status.LoadedModel, startWatch.Elapsed.TotalMilliseconds, "failed");
                }
            }
            catch (Exception)
            {
                Metrics?.RecordStartFailure();
                // StartAsync already recorded the fault; the next tick retries.
            }
        }

        Status = BuildOwnStatus();
        if (Metrics is not null)
        {
            Metrics.SetResidentModels(_own.Count);
            var vramMb = _own.Values.Sum(backend => (long)backend.VramFootprintMb);
            Metrics.SetVramUsedBytes(vramMb * 1024L * 1024L);
        }
    }

    /// <summary>
    /// Selects the runtime adapter for the spec's engine (TZ §7.2–§7.5). The engine key comes
    /// from the device wire; llama.cpp stays the default adapter for legacy rows.
    /// </summary>
    internal IModelBackend CreateBackend(string name, int port, RuntimeModelSpec spec)
    {
        if (BackendFactory is { } factory)
            return factory(name, port, spec);
        return spec.Engine switch
        {
            RuntimeEngine.Basalt => new BasaltBackend
            {
                Name = name,
                Port = port,
                SkipRealProcess = SkipRealProcess,
                PortHolderProbe = PortHolderProbe ?? ProcessControl.FindListeningPortPid,
                Log = Log
            },
            RuntimeEngine.Strata => new StrataBackend
            {
                Name = name,
                Port = port,
                SkipRealProcess = SkipRealProcess,
                PortHolderProbe = PortHolderProbe ?? ProcessControl.FindListeningPortPid,
                Log = Log
            },
            _ => new LlamaServerBackend
            {
                Name = name,
                Port = port,
                SkipRealProcess = SkipRealProcess,
                PortHolderProbe = PortHolderProbe ?? ProcessControl.FindListeningPortPid,
                Log = Log
            }
        };
    }

    private ModelRuntimeStatusDto BuildOwnStatus()
    {
        if (_own.Count == 0)
            return new ModelRuntimeStatusDto(false, false, null, null, null, null);

        var backends = _own.Values.ToArray();
        var faulted = backends.Where(b => b.State == BackendState.Faulted).ToArray();
        var ready = backends.Where(b => b.State == BackendState.Ready).ToArray();
        var available = ready.Length > 0 || backends.Any(b => b.State == BackendState.Starting);
        var healthy = ready.Length > 0 && faulted.Length == 0;

        var active = ready.FirstOrDefault(b => b.Endpoint == _port) ?? ready.FirstOrDefault();
        var activeRuntimeKey = active?.Name;
        var activeSpec = _lastSpecs?.FirstOrDefault(spec =>
            string.Equals(spec.Name, activeRuntimeKey, StringComparison.OrdinalIgnoreCase));
        var loadedModel = activeSpec?.ModelName ?? activeRuntimeKey;
        if (!string.Equals(activeRuntimeKey, _lastLoaded, StringComparison.OrdinalIgnoreCase))
        {
            _lastSwap = DateTime.UtcNow;
            InvalidateContextWindowCache();
            _lastLoaded = activeRuntimeKey;
        }

        var reported = backends.Where(b => b.VramFootprintMb > 0).Sum(b => b.VramFootprintMb);
        var anyActual = backends.Any(b => b.ActualVramMb > 0);
        var memory = (anyActual ? "" : "est ") + reported.ToString(CultureInfo.InvariantCulture) + " MiB";
        var error = faulted.Length > 0 ? faulted[0].Error : null;

        var loadedModels = backends
            .OrderBy(b => b.Endpoint)
            .Select(backend =>
            {
                var spec = _lastSpecs?.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, backend.Name, StringComparison.OrdinalIgnoreCase));
                return new LoadedModelStatus(
                    spec?.ModelName ?? backend.Name,
                    backend.State.ToString().ToLowerInvariant(),
                    backend.Name);
            })
            .ToList();

        return new ModelRuntimeStatusDto(available, healthy, loadedModel, memory, _lastSwap, error, loadedModels);
    }

}
