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
}
