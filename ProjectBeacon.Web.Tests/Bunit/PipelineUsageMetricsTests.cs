using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Web.Features.Tasks;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class PipelineUsageMetricsTests
{
    [Fact]
    public void Aggregate_SumsProviderTokenSpendAcrossAttemptsAndWeightsAverageSpeedByGenerationTime()
    {
        var taskId = Guid.NewGuid();
        var sessions = new[]
        {
            Session(taskId, """{"usage":{"promptTokens":1000,"completionTokens":400,"assistantMessages":2,"generationSeconds":20}}"""),
            Session(taskId, """{"usage":{"promptTokens":300,"completionTokens":100,"assistantMessages":1,"generationSeconds":10}}""")
        };

        var totals = PipelineUsageMetrics.Aggregate(sessions);

        Assert.Equal(1300, totals.InputTokens);
        Assert.Equal(500, totals.OutputTokens);
        Assert.Equal(30, totals.GenerationSeconds);
        Assert.Equal(500d / 30d, totals.AverageOutputTokensPerSecond!.Value, 10);

        var firstSession = PipelineUsageMetrics.ForSession(sessions[0]);
        Assert.NotNull(firstSession);
        Assert.Equal(20d, firstSession.AverageOutputTokensPerSecond!.Value, 10);
    }

    private static PipelineSessionDto Session(Guid taskId, string activityJson) =>
        new(
            Guid.NewGuid(),
            taskId,
            null,
            PipelineRole.Planner,
            SessionStatus.Closed,
            null,
            null,
            "Planner prompt",
            DateTime.UtcNow,
            DateTime.UtcNow,
            activityJson);
}
