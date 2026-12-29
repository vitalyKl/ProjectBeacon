namespace ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Bounded tail of a supervised process's output lines. Failure paths annotate their message
/// with the captured tail so an early exit, refused config, or crash keeps the engine's own
/// diagnostics instead of losing them with the process.
/// </summary>
internal sealed class OutputTail
{
    private const int MaxLines = 8;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();

    internal void Append(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > MaxLines)
                _lines.Dequeue();
        }
    }

    /// <summary>The captured lines joined on one diagnostic line; empty when nothing arrived.</summary>
    internal string Snapshot()
    {
        lock (_gate)
            return string.Join(" | ", _lines);
    }

    /// <summary>The message with the captured tail appended as "last output"; unchanged when the tail is empty.</summary>
    internal string Annotate(string message)
    {
        var tail = Snapshot();
        return tail.Length == 0 ? message : $"{message.TrimEnd('.')} — last output: {tail}.";
    }
}