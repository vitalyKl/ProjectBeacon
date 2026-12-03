using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class TaskWorkPanelRenderingTests : BUnitRenderBase
{
    [Fact]
    public void EmptyPipeline_WithConfiguredPhases_ShowsNoSubtasksMessage()
    {
        var taskId = Guid.NewGuid();
        var phase = new TaskPhaseDto(
            Guid.NewGuid(),
            taskId,
            0,
            "understand",
            "Understand",
            "Review the task",
            false,
            null,
            TaskPhaseStatus.Pending);
        var pipeline = new PipelineStateDto(
            taskId,
            "Task without subtasks",
            TaskItemStatus.InProgress,
            TaskPipelineStage.Planning,
            null,
            [],
            [],
            []);

        var cut = Bunit.RenderComponent<Features.Tasks.TaskWorkPanel>(parameters => parameters
            .Add(component => component.Phases, new[] { phase })
            .Add(component => component.Pipeline, pipeline));

        var expected = Bunit.Services
            .GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>()
            ["NoSubtasksYet"].Value;

        Assert.Contains(expected, cut.Markup);
    }
}
