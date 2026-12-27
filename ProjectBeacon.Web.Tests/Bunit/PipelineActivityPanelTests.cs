using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class PipelineActivityPanelTests : BUnitRenderBase
{
    [Fact]
    public void ActiveSessionWithRecentSignal_ShowsWorkingIndicator()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow,
            """{"state":"running","activity":"Reading repository files"}""");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("mud-progress-circular", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Reading repository files", cut.Markup);
    }

    [Fact]
    public void ActiveSessionWithoutRecentSignal_ShowsStaleWarningInsteadOfSpinner()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow.AddMinutes(-3),
            """{"state":"running","activity":"Still processing"}""");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("No recent signal", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mud-progress-circular", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActiveQueuedSession_ShowsQueueStateInsteadOfWorkingIndicator()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow,
            """{"state":"running","activity":"Queued for workstation"}""");
        session = session with { IsQueued = true };

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("Queued", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mud-progress-circular", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WaitingForUserSession_ShowsWaitingState()
    {
        var session = CreateSession(SessionStatus.WaitingForUser, DateTime.UtcNow,
            """{"state":"waiting-for-user","activity":"Input required"}""");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("Waiting for your answer", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailedSession_ShowsContextualDiagnosticMessageWithoutRawFailureDetails()
    {
        var session = CreateSession(SessionStatus.Failed, DateTime.UtcNow, "{}") with
        {
            FailureReason = "native agent crashed"
        };

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("Tasks", cut.Markup);
        Assert.Contains("Execute", cut.Markup);
        Assert.Contains("Diagnostic ID:", cut.Markup);
        Assert.DoesNotContain("native agent crashed", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MalformedActivitySnapshot_ShowsDiagnosticWarningInsteadOfSilentlyLookingIdle()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow, "{malformed-json");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("pipeline activity snapshot could not be read", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Diagnostic ID:", cut.Markup);
        Assert.DoesNotContain("malformed-json", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadyPlannerSession_DisablesLaunchAndExplainsMissingNativeExecutor()
    {
        var taskId = Guid.NewGuid();
        var session = CreateSession(SessionStatus.Ready, null, "{}") with
        {
            CanLaunch = false,
            LaunchBlockedReason = "PipelineNoSupportedWorkstation"
        };
        var pipeline = new PipelineStateDto(
            taskId, "Pipeline test", TaskItemStatus.InProgress, TaskPipelineStage.Planning, null,
            [], [session], [], CanStart: false,
            StartBlockedReason: "PipelineNoSupportedWorkstation",
            Preflight: new PipelinePreflightDto(false, false, false, false, false));

        var cut = Bunit.Render<Features.Tasks.TaskPipelinePanel>(parameters => parameters
            .Add(component => component.Pipeline, pipeline));

        Assert.Contains("No supported agent workstation is attached", cut.Markup);
        Assert.Contains("disabled", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    private static PipelineSessionDto CreateSession(
        SessionStatus status,
        DateTime? lastActivityAt,
        string activityJson)
    {
        var taskId = Guid.NewGuid();
        return new PipelineSessionDto(
            Guid.NewGuid(), taskId, null, PipelineRole.Planner, status,
            Guid.NewGuid(), null, "Planner prompt",
            lastActivityAt, status is SessionStatus.Failed or SessionStatus.Closed ? DateTime.UtcNow : null,
            activityJson, lastActivityAt);
    }

    [Fact]
    public void ActivityPanel_RendersHarnessTelemetryEventsFromTheSnapshot()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow,
            """{"state":"running","activity":"Working","harnessEvents":[{"kind":"compaction","message":"about 3000 of 8192 tokens used; summarized 6 messages and kept 2","recordedAt":"2026-12-25T10:00:00+00:00"},{"kind":"context-overflow-retry","message":"provider rejected turn 1 for context length; compacting and retrying once","recordedAt":"2026-12-25T10:01:00+00:00"}]}""");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("beacon-pipeline-harness-events", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("compaction: about 3000 of 8192 tokens used", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("context-overflow-retry: provider rejected turn 1 for context length", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivityPanel_ShowsProviderReportedTokenTotalsAndAverageSpeed()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow,
            """{"state":"running","activity":"Working","usage":{"promptTokens":1200,"completionTokens":350,"assistantMessages":4,"generationSeconds":12.5}}""");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("Input spent: 1,200", cut.Markup);
        Assert.Contains("Output spent: 350", cut.Markup);
        Assert.Contains("Average generation speed: 28.0 tok/s", cut.Markup);
    }

    [Fact]
    public void ActivityPanel_WithoutHarnessEvents_RendersNoTelemetrySection()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow,
            """{"state":"running","activity":"Working"}""");

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.DoesNotContain("beacon-pipeline-harness-events", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivityPanel_ShowsTheModelNameAlongsideTheSessionRole()
    {
        var session = CreateSession(SessionStatus.Active, DateTime.UtcNow,
            """{"state":"running","activity":"Working"}""") with
        {
            ModelName = "qwen-local-coder"
        };

        var cut = Bunit.Render<Features.Tasks.PipelineActivityPanel>(parameters => parameters
            .Add(component => component.TaskId, session.TaskId)
            .Add(component => component.Session, session));

        Assert.Contains("Planner · qwen-local-coder", cut.Markup);
    }

}
