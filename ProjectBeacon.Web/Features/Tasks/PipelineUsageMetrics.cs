namespace ProjectBeacon.Web.Features.Tasks;

using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Common;

/// <summary>
/// Aggregated provider-reported token spend for all pipeline attempts belonging to a task.
/// Average speed is weighted by provider-reported generation duration and is not an instantaneous rate.
/// </summary>
public sealed record PipelineUsageMetrics(
    long InputTokens,
    long OutputTokens,
    double GenerationSeconds)
{
    public bool HasTokenUsage => InputTokens > 0 || OutputTokens > 0;

    public double? AverageOutputTokensPerSecond =>
        OutputTokens > 0 && GenerationSeconds > 0
            ? OutputTokens / GenerationSeconds
            : null;

    public static PipelineUsageMetrics Aggregate(IEnumerable<PipelineSessionDto>? sessions)
    {
        long inputTokens = 0;
        long outputTokens = 0;
        double generationSeconds = 0;

        if (sessions is null)
            return new PipelineUsageMetrics(0, 0, 0);

        foreach (var session in sessions)
        {
            if (!PipelineActivityV1.TryParse(session.ActivityJson, out var snapshot)
                || snapshot?.Usage is not { } usage)
                continue;

            inputTokens += Math.Max(0, usage.PromptTokens);
            outputTokens += Math.Max(0, usage.CompletionTokens);
            if (double.IsFinite(usage.GenerationSeconds) && usage.GenerationSeconds > 0)
                generationSeconds += usage.GenerationSeconds;
        }

        return new PipelineUsageMetrics(inputTokens, outputTokens, generationSeconds);
    }
}
