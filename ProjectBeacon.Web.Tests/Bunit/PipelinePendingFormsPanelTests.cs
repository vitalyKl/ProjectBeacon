using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class PipelinePendingFormsPanelTests : BUnitRenderBase
{
    [Fact]
    public void WaitingAgentForm_IsShownInTheDedicatedRequestsPanel()
    {
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var session = new PipelineSessionDto(
            Guid.NewGuid(), taskId, Guid.NewGuid(), PipelineRole.Actor, SessionStatus.WaitingForUser,
            Guid.NewGuid(), null, "Actor prompt", now, null,
            """{"state":"waiting-for-user","forms":[{"id":"implementation-check","title":"Confirm implementation","metadata":"Review the generated implementation before it continues.","fields":[{"key":"decision","type":"string","label":"Decision"}]}]}""",
            now);

        var cut = Bunit.RenderComponent<Features.Tasks.PipelinePendingFormsPanel>(parameters => parameters
            .Add(component => component.TaskId, taskId)
            .Add(component => component.Sessions, new[] { session }));

        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();
        Assert.Contains(localizer["TaskAgentRequests"].Value, cut.Markup);
        Assert.Contains("Confirm implementation", cut.Markup);
        Assert.Contains("Review the generated implementation before it continues.", cut.Markup);
        Assert.Contains(localizer["ChatQuestion"].Value, cut.Markup);
    }

    [Fact]
    public void ClosedSession_DoesNotShowAnUnansweredStaleForm()
    {
        var taskId = Guid.NewGuid();
        var session = new PipelineSessionDto(
            Guid.NewGuid(), taskId, Guid.NewGuid(), PipelineRole.Actor, SessionStatus.Closed,
            Guid.NewGuid(), null, "Actor prompt", DateTime.UtcNow, DateTime.UtcNow,
            """{"state":"closed","forms":[{"id":"stale-form","title":"Stale question","fields":[{"key":"answer","type":"string","label":"Answer"}]}]}""",
            DateTime.UtcNow);

        var cut = Bunit.RenderComponent<Features.Tasks.PipelinePendingFormsPanel>(parameters => parameters
            .Add(component => component.TaskId, taskId)
            .Add(component => component.Sessions, new[] { session }));

        Assert.DoesNotContain("beacon-agent-requests", cut.Markup);
        Assert.DoesNotContain("Stale question", cut.Markup);
    }

    [Fact]
    public void ClosedSession_KeepsAnAlreadyAnsweredFormAsHistory()
    {
        var taskId = Guid.NewGuid();
        var session = new PipelineSessionDto(
            Guid.NewGuid(), taskId, Guid.NewGuid(), PipelineRole.Actor, SessionStatus.Closed,
            Guid.NewGuid(), null, "Actor prompt", DateTime.UtcNow, DateTime.UtcNow,
            """{"state":"closed","forms":[{"id":"answered-form","title":"Implementation choice","fields":[{"key":"decision","type":"string","label":"Decision"}],"answer":{"decision":"approved"}}]}""",
            DateTime.UtcNow);

        var cut = Bunit.RenderComponent<Features.Tasks.PipelinePendingFormsPanel>(parameters => parameters
            .Add(component => component.TaskId, taskId)
            .Add(component => component.Sessions, new[] { session }));

        Assert.Contains("Implementation choice", cut.Markup);
        Assert.Contains("approved", cut.Markup);
        Assert.DoesNotContain("beacon-chat-question-submit", cut.Markup);
    }
}
