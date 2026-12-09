using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class TaskSubtaskCardPreflightTests : BUnitRenderBase
{
    [Fact]
    public void PendingActor_IsDisabledWhenProjectHasNoOnlineSupportedWorkstation()
    {
        var taskId = Guid.NewGuid();
        var subtask = new SubtaskDto(
            Guid.NewGuid(),
            "Collect evidence",
            SubtaskStatus.Pending,
            null,
            null,
            0,
            [],
            [],
            DateTime.UtcNow,
            null);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskSubtaskCard>(parameters => parameters
            .Add(component => component.TaskId, taskId)
            .Add(component => component.Subtask, subtask)
            .Add(component => component.PipelineStage, TaskPipelineStage.Executing)
            .Add(component => component.Preflight,
                new PipelinePreflightDto(
                    HasNativeWorkstation: false,
                    HasOnlineNativeWorkstation: false,
                    HasSupportedWorkstation: true,
                    HasOnlineSupportedWorkstation: false,
                    PlannerModelConfigured: true,
                    ActorModelConfigured: true,
                    ReviewModelConfigured: true)));

        Assert.Contains("disabled", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("offline", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PendingActor_CanStartOnMafOnlyWorkstation()
    {
        var subtask = new SubtaskDto(
            Guid.NewGuid(), "Collect evidence", SubtaskStatus.Pending,
            null, null, 0, [], [], DateTime.UtcNow, null);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskSubtaskCard>(parameters => parameters
            .Add(component => component.TaskId, Guid.NewGuid())
            .Add(component => component.Subtask, subtask)
            .Add(component => component.PipelineStage, TaskPipelineStage.Executing)
            .Add(component => component.Preflight, new PipelinePreflightDto(
                HasNativeWorkstation: false,
                HasOnlineNativeWorkstation: false,
                HasSupportedWorkstation: true,
                HasOnlineSupportedWorkstation: true,
                PlannerModelConfigured: true,
                ActorModelConfigured: true,
                ReviewModelConfigured: true)));

        var button = cut.Find("button");
        Assert.Contains(
            Bunit.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()
                ["StartActorSession"].Value,
            button.TextContent);
        Assert.False(button.HasAttribute("disabled"));
    }

    [Fact]
    public void PendingActor_IsDisabledWhilePlannerTurnIsOpen()
    {
        var subtask = new SubtaskDto(
            Guid.NewGuid(), "Collect evidence", SubtaskStatus.Pending,
            null, null, 0, [], [], DateTime.UtcNow, null);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskSubtaskCard>(parameters => parameters
            .Add(component => component.TaskId, Guid.NewGuid())
            .Add(component => component.Subtask, subtask)
            .Add(component => component.PipelineStage, TaskPipelineStage.Executing)
            .Add(component => component.PlannerTurnOpen, true)
            .Add(component => component.HasEarlierUnfinished, false)
            .Add(component => component.Preflight, new PipelinePreflightDto(
                HasNativeWorkstation: false,
                HasOnlineNativeWorkstation: false,
                HasSupportedWorkstation: true,
                HasOnlineSupportedWorkstation: true,
                PlannerModelConfigured: true,
                ActorModelConfigured: true,
                ReviewModelConfigured: true)));

        Assert.Contains("disabled", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Bunit.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()
            ["PlannerTurnStillOpen"].Value, cut.Markup);
    }

    [Fact]
    public void PendingActor_IsDisabledWhenAnEarlierSubtaskIsPending()
    {
        var subtask = new SubtaskDto(
            Guid.NewGuid(), "Second item", SubtaskStatus.Pending,
            null, null, 0, [], [], DateTime.UtcNow, null);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskSubtaskCard>(parameters => parameters
            .Add(component => component.TaskId, Guid.NewGuid())
            .Add(component => component.Subtask, subtask)
            .Add(component => component.PipelineStage, TaskPipelineStage.Executing)
            .Add(component => component.PlannerTurnOpen, false)
            .Add(component => component.HasEarlierUnfinished, true)
            .Add(component => component.Preflight, new PipelinePreflightDto(
                HasNativeWorkstation: false,
                    HasOnlineNativeWorkstation: false,
                    HasSupportedWorkstation: true,
                HasOnlineSupportedWorkstation: true,
                PlannerModelConfigured: true,
                ActorModelConfigured: true,
                ReviewModelConfigured: true)));

        Assert.Contains("disabled", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Bunit.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()
            ["EarlierSubtaskPending"].Value, cut.Markup);
    }

    [Fact]
    public void PendingActor_IsDisabledWhenPinnedWorkstationIsBlocked()
    {
        var subtask = new SubtaskDto(
            Guid.NewGuid(), "Collect evidence", SubtaskStatus.Pending,
            null, null, 0, [], [], DateTime.UtcNow, null);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskSubtaskCard>(parameters => parameters
            .Add(component => component.TaskId, Guid.NewGuid())
            .Add(component => component.Subtask, subtask)
            .Add(component => component.PipelineStage, TaskPipelineStage.Executing)
            .Add(component => component.Preflight, new PipelinePreflightDto(
                HasNativeWorkstation: false,
                HasOnlineNativeWorkstation: false,
                PlannerModelConfigured: true,
                ActorModelConfigured: true,
                ReviewModelConfigured: true,
                PipelineWorkstationBlockedReason: "PipelineWorkstationOffline",
                HasSupportedWorkstation: true,
                HasOnlineSupportedWorkstation: true)));

        Assert.Contains("disabled", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("offline", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PendingActor_IsDisabledWhenActorModelIsNotConfigured()
    {
        var subtask = new SubtaskDto(
            Guid.NewGuid(),
            "Collect evidence",
            SubtaskStatus.Pending,
            null,
            null,
            0,
            [],
            [],
            DateTime.UtcNow,
            null);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskSubtaskCard>(parameters => parameters
            .Add(component => component.TaskId, Guid.NewGuid())
            .Add(component => component.Subtask, subtask)
            .Add(component => component.PipelineStage, TaskPipelineStage.Executing)
            .Add(component => component.Preflight,
                new PipelinePreflightDto(
                    HasNativeWorkstation: false,
                    HasOnlineNativeWorkstation: false,
                    HasSupportedWorkstation: true,
                    HasOnlineSupportedWorkstation: true,
                    PlannerModelConfigured: true,
                    ActorModelConfigured: false,
                    ReviewModelConfigured: true)));

        Assert.Contains("disabled", cut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("model", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }
}
