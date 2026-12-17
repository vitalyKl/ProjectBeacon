namespace ProjectBeacon.Application.Devices;

using Application.Persistence;
using Domain.Entities.Devices;

internal static class CommandCompletions
{
    private static readonly ICommandCompletion[] Effects =
    [
        new RepoPatchCompletion(),
        new EvalRunCompletion(),
        new ReviewCheckCompletion(),
        new GitLandCompletion(),
        new ReleasePrepareCompletion(),
        new ReleasePublishCompletion(),
        new DesiredStateCompletion(),
        new ChatSessionCompletion(),
        new PipelineSessionCompletion(),
        new ReadinessProbeCompletion()
    ];

    public static async Task ApplyAsync(
        IBeaconDb db, WorkstationCommand row, bool success, string? resultJson, string? error, CancellationToken ct,
        ICommandCompletion[]? effects = null)
    {
        foreach (var effect in effects ?? Effects)
            await effect.ApplyAsync(db, row, success, resultJson, error, ct);
    }

    /// <summary>
    /// A completion belongs to the attempt the row is currently on: the claim generation is
    /// <c>Attempts + 1</c>. A missing generation (legacy client) is accepted only on a row that
    /// was never re-queued, so a late completion from an older attempt can never finish a
    /// newer attempt of the same command.
    /// </summary>
    public static bool AcceptsGeneration(WorkstationCommand row, int? generation) =>
        generation is null ? row.Attempts == 0 : generation == row.Attempts + 1;
}
