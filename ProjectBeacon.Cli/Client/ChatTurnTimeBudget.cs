namespace ProjectBeacon.Cli.Client;

internal sealed class ChatTurnTimeBudget
{
    private readonly object _sync = new();
    private readonly TimeSpan _limit;
    private readonly TimeProvider _timeProvider;
    private TimeSpan _elapsed;
    private long _activeSince;
    private bool _paused;

    public ChatTurnTimeBudget(TimeSpan limit, TimeProvider? timeProvider = null)
    {
        if (limit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(limit));
        _limit = limit;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _activeSince = _timeProvider.GetTimestamp();
    }

    public void SetPaused(bool paused)
    {
        lock (_sync)
        {
            if (_paused == paused)
                return;
            if (paused)
            {
                _elapsed += _timeProvider.GetElapsedTime(_activeSince, _timeProvider.GetTimestamp());
                _paused = true;
            }
            else
            {
                _activeSince = _timeProvider.GetTimestamp();
                _paused = false;
            }
        }
    }

    public int GetRemainingSeconds()
    {
        lock (_sync)
        {
            var elapsed = _elapsed;
            if (!_paused)
                elapsed += _timeProvider.GetElapsedTime(_activeSince, _timeProvider.GetTimestamp());
            var remaining = _limit - elapsed;
            return remaining <= TimeSpan.Zero
                ? 0
                : (int)Math.Ceiling(remaining.TotalSeconds);
        }
    }
}
