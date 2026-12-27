namespace ProjectBeacon.Cli.Client;

using Application.Runtime;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Infrastructure.LlamaSwap;
using ModelSwapping;

public sealed partial class ClientLlamaSwap
{
    /// <summary>Whether a local model belongs to the resident group and may run alongside other models.</summary>
    internal bool IsModelConcurrent(string name)
        => GetModelResidency(name) == ModelResidencyPolicy.Resident;

    /// <summary>
    /// Residency policy of a configured local model. Unknown names and unparseable configuration
    /// resolve to exclusive, the safe default for the scheduler.
    /// </summary>
    internal ModelResidencyPolicy GetModelResidency(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return ModelResidencyPolicy.Exclusive;

        if (UseOwnSwapper && _ownLastSpecs is not null)
        {
            var resident = _ownLastSpecs.FirstOrDefault(
                m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            return resident?.Residency ?? ModelResidencyPolicy.Exclusive;
        }

        // Legacy fallback: pre-tick state or the external swapper reads the on-disk config file.
        string yaml;
        try
        {
            if (!File.Exists(ConfigFile))
                return ModelResidencyPolicy.Exclusive;
            yaml = File.ReadAllText(ConfigFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"could not read model residency config: {ex.Message}");
            return ModelResidencyPolicy.Exclusive;
        }

        if (string.IsNullOrWhiteSpace(yaml))
            return ModelResidencyPolicy.Exclusive;

        try
        {
            var spec = LlamaSwapConfigParser.Parse(yaml)
                .FirstOrDefault(model => string.Equals(model.Name, name, StringComparison.OrdinalIgnoreCase));
            return spec is null
                ? ModelResidencyPolicy.Exclusive
                : RuntimeModelSpec.FromLegacy(spec).Residency;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            Log?.Invoke($"could not read model residency config: {ex.Message}");
            return ModelResidencyPolicy.Exclusive;
        }
    }

    /// <summary>
    /// Returns the actual llama-server endpoint for an in-process backend. The caller must hold
    /// the model execution scheduler's read lease so a lifecycle tick cannot replace its process.
    /// </summary>
    internal string GetOwnModelBaseUrl(string name)
    {
        if (!UseOwnSwapper)
            throw new InvalidOperationException("A direct model endpoint is only available with the in-process swapper.");

        IReadOnlyList<RuntimeModelSpec> specs;
        if (_ownLastSpecs is not null)
        {
            specs = _ownLastSpecs;
        }
        else
        {
            // Legacy fallback: pre-tick state reads the on-disk config file.
            string yaml;
            try
            {
                if (!File.Exists(ConfigFile))
                    throw new InvalidOperationException("The local model configuration is not available.");
                yaml = File.ReadAllText(ConfigFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("The local model configuration is not available.", ex);
            }

            if (string.IsNullOrWhiteSpace(yaml))
                throw new InvalidOperationException("The local model configuration is not available.");

            try { specs = LlamaSwapConfigParser.Parse(yaml).Select(RuntimeModelSpec.FromLegacy).ToList(); }
            catch (Exception ex) when (ex is FormatException or InvalidDataException)
            {
                throw new InvalidOperationException("The local model configuration could not be parsed.", ex);
            }
        }

        var loaded = Status.LoadedModels?.FirstOrDefault(
            model => string.Equals(model.Name, name, StringComparison.OrdinalIgnoreCase));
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

        throw new InvalidOperationException($"Local model '{name}' is not present in the active LlamaSwap configuration.");
    }

    internal string GetLocalModelBaseUrl(string name)
        => UseOwnSwapper
            ? GetOwnModelBaseUrl(name)
            : $"http://127.0.0.1:{_port}/v1";

    private async Task<bool> TryAdmitAsync(long need, CancellationToken ct)
    {
        if (need <= 0)
            return true;
        VramReading reading;
        try
        {
            reading = await VramChecker.ReadFreeAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        if (reading.QueryFailed)
            return false;
        if (reading.FreeMb < 0)
            return true;
        return reading.FreeMb >= need;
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

    /// <summary>Remembers which swap-group model to keep resident; survives heartbeat ticks.</summary>
    internal void PreferSwapModel(string? name) => _desiredSwapModel = string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    internal Task EnsureSwapModelAsync(string? name, CancellationToken ct)
    {
        PreferSwapModel(name);
        if (UseOwnSwapper && _ownLastSpecs is not null)
            return TickCoreAsync(_ownLastSpecs, _port, ct);
        return Task.CompletedTask;
    }

    private async Task TickOwnAsync(string yaml, int port, CancellationToken ct)
    {
        IReadOnlyList<LlamaSwapModelSpec> legacy;
        try
        {
            legacy = LlamaSwapConfigParser.Parse(yaml);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Status = new LlamaSwapStatusDto(false, false, null, null, null, $"config parse failed: {ex.Message}");
            return;
        }

        // The YAML shape stops here: everything downstream consumes the unified runtime spec.
        _ownLastSpecs = legacy.Select(RuntimeModelSpec.FromLegacy).ToList();
        await TickCoreAsync(_ownLastSpecs, port, ct);
    }

    /// <summary>
    /// Mirrors llama-swap's template semantics: ${PORT} in a launch command becomes the port
    /// this device assigned to the model.
    /// </summary>
    internal static RuntimeModelSpec AssignPort(RuntimeModelSpec spec, int port) =>
        spec.LaunchCommand.Contains("${PORT}", StringComparison.Ordinal)
            ? spec with { LaunchCommand = spec.LaunchCommand.Replace("${PORT}", port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) }
            : spec;

    private async Task TickCoreAsync(IReadOnlyList<RuntimeModelSpec> specs, int port, CancellationToken ct)
    {
        if (port > 0)
            _port = port;

        var swapSpec = specs.FirstOrDefault(s => s.Residency == ModelResidencyPolicy.Exclusive && string.Equals(s.Name, _desiredSwapModel, StringComparison.OrdinalIgnoreCase))
            ?? specs.FirstOrDefault(s => s.Residency == ModelResidencyPolicy.Exclusive);

        var desired = new Dictionary<string, (RuntimeModelSpec Spec, int Port)>(StringComparer.Ordinal);
        var residentIndex = 0;
        foreach (var spec in specs)
        {
            if (spec.Residency == ModelResidencyPolicy.Resident)
            {
                var p = ConcurrentPortBase + residentIndex++;
                desired[spec.Name] = (AssignPort(spec, p), p);
            }
            else if (spec.Name == swapSpec?.Name)
                desired[spec.Name] = (AssignPort(spec, _port), _port);
        }

        foreach (var name in _own.Keys.Where(k => !desired.ContainsKey(k)).ToList())
        {
            await _own[name].StopAsync(ct);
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
                await backend.StopAsync(ct);
                backend.Dispose();
                _coordinator.Deactivate(name);
                _own.Remove(name);
                backend = null;
            }

            var cost = backend is not null ? Footprint(backend, spec) : VramEstimate.FromSpec(spec);
            if (!await TryAdmitAsync(ReservedExcept(name) + cost, ct))
                continue;

            if (backend is null)
            {
                backend = new LlamaServerBackend
                {
                    Name = name,
                    Port = p,
                    SkipRealProcess = SkipRealProcess,
                    PortHolderProbe = PortHolderProbe ?? ProcessControl.FindListeningPortPid,
                    Log = Log
                };
                _own[name] = backend;
            }
            try
            {
                await backend.StartAsync(spec, ct);
                if (backend.State == BackendState.Ready)
                    _coordinator.TryActivate(name);
            }
            catch (Exception)
            {
                // StartAsync already recorded the fault; the next tick retries.
            }
        }

        Status = BuildOwnStatus();
    }

    private LlamaSwapStatusDto BuildOwnStatus()
    {
        if (_own.Count == 0)
            return new LlamaSwapStatusDto(false, false, null, null, null, null);

        var backends = _own.Values.ToArray();
        var faulted = backends.Where(b => b.State == BackendState.Faulted).ToArray();
        var ready = backends.Where(b => b.State == BackendState.Ready).ToArray();
        var available = ready.Length > 0 || backends.Any(b => b.State == BackendState.Starting);
        var healthy = ready.Length > 0 && faulted.Length == 0;

        var active = ready.FirstOrDefault(b => b.Endpoint == _port) ?? ready.FirstOrDefault();
        var loadedModel = active?.Name;
        if (loadedModel != null && loadedModel != _lastLoaded)
        {
            _lastSwap = DateTime.UtcNow;
            InvalidateContextWindowCache();
        }

        var reported = backends.Where(b => b.VramFootprintMb > 0).Sum(b => b.VramFootprintMb);
        var anyActual = backends.Any(b => b.ActualVramMb > 0);
        var memory = (anyActual ? "" : "est ") + reported.ToString(CultureInfo.InvariantCulture) + " MiB";
        var error = faulted.Length > 0 ? faulted[0].Error : null;

        var loadedModels = backends
            .OrderBy(b => b.Endpoint)
            .Select(b => new LoadedModelStatus(b.Name, b.State.ToString().ToLowerInvariant()))
            .ToList();

        return new LlamaSwapStatusDto(available, healthy, loadedModel, memory, _lastSwap, error, loadedModels);
    }

}
