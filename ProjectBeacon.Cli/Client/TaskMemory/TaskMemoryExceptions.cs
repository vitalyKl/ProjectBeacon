namespace ProjectBeacon.Cli.Client.TaskMemory;

/// <summary>
/// Raised when a mutating operation targeted a stale revision or version. Carries the current
/// revision so the caller can re-read the live state instead of overwriting a rival change.
/// </summary>
internal sealed class TaskMemoryConflictException : Exception
{
    public TaskMemoryConflictException(int currentRevision, string target)
        : base($"Task memory conflict: {target} changed since it was read; current revision is {currentRevision}. Re-read the current state before retrying.")
    {
        CurrentRevision = currentRevision;
    }

    public int CurrentRevision { get; }
}

/// <summary>Raised when an operation is structurally invalid (cycle, missing evidence, unknown id, bad scope).</summary>
internal sealed class TaskMemoryValidationException(string message) : Exception(message)
{
}