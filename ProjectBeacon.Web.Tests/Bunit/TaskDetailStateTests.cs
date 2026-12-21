using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class TaskDetailStateTests : BUnitRenderBase
{
    [Fact]
    public async Task TaskDetailState_GenerationAdvancesOnInitializeAndStopPolling()
    {
        var state = Bunit.Services.GetRequiredService<Features.Tasks.TaskDetailState>();
        var initial = state.CurrentGeneration;

        // A bogus id never loads, but InitializeAsync still runs Reset, which must advance
        // the generation so in-flight work started for a previous task page detects that
        // its generation is stale and abandons its state writes.
        state.TaskId = Guid.NewGuid();
        await state.InitializeAsync();

        Assert.Null(state.Task);
        Assert.True(state.CurrentGeneration > initial, "InitializeAsync must advance the generation via Reset.");

        var afterInit = state.CurrentGeneration;
        state.StopPolling();
        Assert.True(state.CurrentGeneration > afterInit, "StopPolling must advance the generation.");
    }

    [Fact]
    public async Task TaskDetailState_StatusChangeNotifiesTheRenderHook()
    {
        var task = DbContext.Tasks.First();
        var state = Bunit.Services.GetRequiredService<Features.Tasks.TaskDetailState>();
        // The page wires the tab services in OnInitialized. InitializeAsync reloads them
        // through `await service?.Reload()`; the null-conditional does not guard the await
        // itself (awaiting a null Task dereferences it), so wire them here as the page does.
        state.Workspace = Bunit.Services.GetRequiredService<Features.Tasks.TaskWorkspaceState>();
        state.Reviewers = Bunit.Services.GetRequiredService<Features.Tasks.TaskReviewersState>();
        state.Proposals = Bunit.Services.GetRequiredService<Features.Tasks.TaskProposalsState>();
        state.ContentHistory = Bunit.Services.GetRequiredService<Features.Tasks.TaskContentHistoryState>();
        state.TaskId = task.Id;
        await state.InitializeAsync();
        Assert.NotNull(state.Task);

        // The prelude status select invokes OnStatusChanged from child markup; the page only
        // re-renders if the handler notifies the render hook it captured at initialization.
        var renders = 0;
        state.RenderHook = () => { renders++; return Task.CompletedTask; };
        await state.OnStatusChanged(TaskItemStatus.InProgress);

        Assert.True(renders > 0, "OnStatusChanged must notify the page render hook.");
    }
}