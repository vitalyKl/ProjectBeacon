namespace ProjectBeacon.Cli.Client.ModelSwapping;

using System.Collections.Concurrent;

/// <summary>
/// Workstation runtime metrics for the heartbeat (TZ §19). Counters are process-lifetime,
/// gauges keep the latest value, and the switch ring is bounded. Every recording call is
/// non-blocking and a metrics fault must never break a model turn.
/// </summary>
internal sealed class RuntimeMetricsCollector
{
    private const int SwitchRingCapacity = 20;

    private readonly object _switchSync = new();
    private readonly List<RuntimeSwitchEvent> _switches = [];
    private readonly ConcurrentDictionary<string, long> _providerFailures = new(StringComparer.Ordinal);

    private long _activeRequests;
    private long _residentModels;
    private long _vramUsedBytes;
    private long _startFailures;
    private long _recoveries;
    private long _admissionRejected;
    private long _providerRequests;
    private double _modelSwitchMs;
    private double _startMs;
    private double _stopMs;
    private double _readyMs;
    private double _queueWaitMs;
    private double _firstTokenMs;

    public long ActiveRequests => Interlocked.Read(ref _activeRequests);

    public IReadOnlyList<RuntimeSwitchEvent> RecentSwitches
    {
        get
        {
            lock (_switchSync)
            {
                return _switches.ToArray();
            }
        }
    }

    public void BeginRequest() => Interlocked.Increment(ref _activeRequests);

    public void EndRequest() => Interlocked.Decrement(ref _activeRequests);

    public void RecordQueueWait(double milliseconds) => Volatile.Write(ref _queueWaitMs, milliseconds);

    public void RecordModelSwitch(double milliseconds) => Volatile.Write(ref _modelSwitchMs, milliseconds);

    public void RecordStart(double milliseconds) => Volatile.Write(ref _startMs, milliseconds);

    public void RecordStop(double milliseconds) => Volatile.Write(ref _stopMs, milliseconds);

    public void RecordReady(double milliseconds) => Volatile.Write(ref _readyMs, milliseconds);

    public void RecordFirstToken(double milliseconds) => Volatile.Write(ref _firstTokenMs, milliseconds);

    public void SetResidentModels(long count) => Volatile.Write(ref _residentModels, count);

    public void SetVramUsedBytes(long bytes) => Volatile.Write(ref _vramUsedBytes, bytes);

    public void RecordStartFailure() => Interlocked.Increment(ref _startFailures);

    public void RecordRecovery() => Interlocked.Increment(ref _recoveries);

    public void RecordAdmissionRejected() => Interlocked.Increment(ref _admissionRejected);

    public void RecordProviderRequest() => Interlocked.Increment(ref _providerRequests);

    public void RecordProviderFailure(string category)
    {
        RecordProviderRequest();
        _providerFailures.AddOrUpdate(category, 1, static (_, value) => value + 1);
    }

    public void RecordSwitch(string model, string? from, double durationMs, string outcome)
    {
        lock (_switchSync)
        {
            _switches.Add(new RuntimeSwitchEvent(
                model, from, durationMs, outcome, DateTime.UtcNow));
            if (_switches.Count > SwitchRingCapacity)
                _switches.RemoveAt(0);
        }
    }

    /// <summary>Wire shape for the heartbeat probe section; keys mirror the TZ §19 metric names.</summary>
    public IDictionary<string, object?> Wire()
    {
        lock (_switchSync)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["model_switch_duration_ms"] = Volatile.Read(ref _modelSwitchMs),
                ["runtime_start_duration_ms"] = Volatile.Read(ref _startMs),
                ["runtime_stop_duration_ms"] = Volatile.Read(ref _stopMs),
                ["runtime_model_ready_duration_ms"] = Volatile.Read(ref _readyMs),
                ["scheduler_queue_wait_ms"] = Volatile.Read(ref _queueWaitMs),
                ["runtime_active_requests"] = Interlocked.Read(ref _activeRequests),
                ["runtime_resident_models"] = Interlocked.Read(ref _residentModels),
                ["runtime_vram_used_bytes"] = Interlocked.Read(ref _vramUsedBytes),
                ["runtime_resource_admission_rejected_total"] = Interlocked.Read(ref _admissionRejected),
                ["runtime_start_failures_total"] = Interlocked.Read(ref _startFailures),
                ["runtime_recovery_total"] = Interlocked.Read(ref _recoveries),
                ["provider_request_failures_total"] = _providerFailures
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => (object)pair.Value, StringComparer.Ordinal),
                ["provider_first_token_latency_ms"] = Volatile.Read(ref _firstTokenMs),
                ["recent_switches"] = _switches.Select(snapshot => (object)new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["model"] = snapshot.Model,
                    ["from"] = snapshot.From,
                    ["duration_ms"] = snapshot.DurationMs,
                    ["outcome"] = snapshot.Outcome,
                    ["at"] = snapshot.AtUtc.ToString("O"),
                }).ToList(),
            };
        }
    }
}

/// <summary>One recorded model switch event for the bounded diagnostics ring.</summary>
/// <param name="Model">The model that became the active swap-slot model.</param>
/// <param name="From">The previously active model, when one was loaded.</param>
/// <param name="DurationMs">Time from the switch tick start to the model becoming ready.</param>
/// <param name="Outcome">"ready" or "failed".</param>
/// <param name="AtUtc">When the switch completed.</param>
internal sealed record RuntimeSwitchEvent(
    string Model,
    string? From,
    double DurationMs,
    string Outcome,
    DateTime AtUtc);