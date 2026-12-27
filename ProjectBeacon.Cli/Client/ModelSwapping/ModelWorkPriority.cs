namespace ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Work classes of the shared local task queue (TZ §8.5). Queued tickets are dispatched in
/// ascending enum value, so an interactive chat prompt precedes pipeline work and long
/// pipeline tasks cannot starve the UI. The active ticket is never preempted.
/// </summary>
public enum ModelWorkPriority
{
    /// <summary>Human-driven chat prompt; produced by the chat session path.</summary>
    Interactive = 0,

    /// <summary>Task-bound agent turn without a pipeline role.</summary>
    AgentTurn = 1,

    /// <summary>Turn of a pipeline role execution.</summary>
    Pipeline = 2,

    /// <summary>Warmup and background work; dispatched last. Reserved for future producers.</summary>
    Background = 3
}