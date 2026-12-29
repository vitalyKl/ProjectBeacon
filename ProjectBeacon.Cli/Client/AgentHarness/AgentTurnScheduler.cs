namespace ProjectBeacon.Cli.Client.AgentHarness;

using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// The single execution gateway shared by both agent runtimes (TZ §9.5): it resolves the selected
/// model string into local residency and work priority, then schedules the turn through the
/// workstation's one model task scheduler. Runtimes keep their own session and turn semantics;
/// the gateway owns only the resolution and scheduling decisions Native and MAF must agree on.
/// </summary>
internal sealed class AgentTurnScheduler
{
    internal const string LocalModelPrefix = "beacon-local/";

    private readonly ClientModelRuntime _modelRuntime;
    private readonly IDaemonModelSync _modelSync;

    internal AgentTurnScheduler(ClientModelRuntime modelRuntime, IDaemonModelSync modelSync)
    {
        _modelRuntime = modelRuntime;
        _modelSync = modelSync;
    }

    internal static bool IsLocalModel(string selectedModel)
        => selectedModel.StartsWith(LocalModelPrefix, StringComparison.OrdinalIgnoreCase);

    internal static string LocalModelName(string selectedModel)
        => selectedModel[LocalModelPrefix.Length..];

    internal ModelResidencyPolicy ResolveResidency(string selectedModel)
    {
        // Remote models are externally managed: like Attached, they skip the local task queue.
        return IsLocalModel(selectedModel)
            ? _modelRuntime.GetModelResidency(LocalModelName(selectedModel))
            : ModelResidencyPolicy.Attached;
    }

    internal static ModelWorkPriority ResolveWorkPriority(AgentPromptControls? controls)
    {
        // Work class from the daemon-derived authorization: pipeline turns yield to interactive
        // chat and plain task turns (TZ §8.5).
        return controls?.HarnessAuthorization is { } harnessAuth
            ? harnessAuth.PipelineRole is not null ? ModelWorkPriority.Pipeline : ModelWorkPriority.AgentTurn
            : ModelWorkPriority.Interactive;
    }

    internal Task ScheduleAsync(
        string selectedModel,
        AgentPromptControls? controls,
        Func<IModelTaskLease, Task> turn,
        CancellationToken ct)
    {
        try
        {
            return _modelSync.RunModelTaskAsync(
                ResolveResidency(selectedModel),
                ResolveWorkPriority(controls),
                turn,
                ct);
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }
}