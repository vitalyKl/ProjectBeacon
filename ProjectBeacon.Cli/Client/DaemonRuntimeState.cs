namespace ProjectBeacon.Cli.Client;

using Application.Runtime;

internal interface IDaemonRuntimeState
{
    DaemonStatus Snapshot { get; }
    void Log(string message);
    void Publish(Func<DaemonStatus, DaemonStatus> update);
    void RequestStop();
}

internal sealed class DaemonRuntimeState : IDaemonRuntimeState
{
    private readonly Action<string>? _log;
    private readonly Action? _requestStop;
    private readonly object _gate = new();
    private readonly Queue<string> _logLines = new();
    private DaemonStatus _status;

    public DaemonRuntimeState(string url, Action<string>? log, Action? requestStop = null)
    {
        _log = log;
        _requestStop = requestStop;
        _status = new DaemonStatus { Url = url };
    }

    public DaemonStatus Snapshot
    {
        get { lock (_gate) return _status; }
    }

    public void Log(string message)
    {
        lock (_gate)
        {
            _logLines.Enqueue($"{DateTime.Now:HH:mm:ss} {message}");
            while (_logLines.Count > 40)
                _logLines.Dequeue();
            _status = _status with { Log = _logLines.ToArray() };
        }
        _log?.Invoke(message);
    }

    public void RequestStop() => _requestStop?.Invoke();

    public void Publish(Func<DaemonStatus, DaemonStatus> update)
    {
        lock (_gate)
        {
            _status = update(_status);
        }
    }
}

/// <summary>
/// Snapshot the TUI shows: connection, last heartbeat, last command, local model runtime, and host load.
/// </summary>
public sealed record DaemonStatus
{
    public string Url { get; init; } = "";
    public bool Connected { get; init; }
    public int? HeartbeatStatus { get; init; }
    public DateTimeOffset? LastHeartbeatAt { get; init; }
    public string? LastCommand { get; init; }
    public DateTimeOffset? LastCommandAt { get; init; }
    public bool LastCommandOk { get; init; }
    public string? Error { get; init; }
    public ModelRuntimeStatusDto? ModelRuntime { get; init; }
    public HostLoadDto? Host { get; init; }
    public ClientUpdateProgress? UpdateProgress { get; init; }
    public IReadOnlyList<string> Log { get; init; } = [];
}
