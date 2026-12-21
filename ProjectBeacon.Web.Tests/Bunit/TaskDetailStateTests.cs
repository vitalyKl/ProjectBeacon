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

    [Fact]
    public async Task TaskDetailState_RenderVersionAdvancesOnSuccessfulMutation()
    {
        var task = DbContext.Tasks.Single(t => t.Title == "Task One");
        var state = Bunit.Services.GetRequiredService<Features.Tasks.TaskDetailState>();
        state.Workspace = Bunit.Services.GetRequiredService<Features.Tasks.TaskWorkspaceState>();
        state.Reviewers = Bunit.Services.GetRequiredService<Features.Tasks.TaskReviewersState>();
        state.Proposals = Bunit.Services.GetRequiredService<Features.Tasks.TaskProposalsState>();
        state.ContentHistory = Bunit.Services.GetRequiredService<Features.Tasks.TaskContentHistoryState>();
        state.TaskId = task.Id;
        await state.InitializeAsync();
        Assert.NotNull(state.Task);

        // The parameterless children (prelude, agent results, workspace, reviewers) only
        // re-render when the page hands them a changed parameter; a successful mutation
        // must therefore bump the render token, not just notify the page.
        var before = state.RenderVersion;
        await state.OnStatusChanged(TaskItemStatus.InProgress);
        Assert.True(state.RenderVersion > before,
            "A successful mutation must bump RenderVersion so parameterless children re-render.");
    }

    [Fact]
    public async Task TaskDetailState_RenderVersionDoesNotAdvanceOnGuardedEarlyReturn()
    {
        var task = DbContext.Tasks.Single(t => t.Title == "Task One");
        var state = Bunit.Services.GetRequiredService<Features.Tasks.TaskDetailState>();
        state.Workspace = Bunit.Services.GetRequiredService<Features.Tasks.TaskWorkspaceState>();
        state.Reviewers = Bunit.Services.GetRequiredService<Features.Tasks.TaskReviewersState>();
        state.Proposals = Bunit.Services.GetRequiredService<Features.Tasks.TaskProposalsState>();
        state.ContentHistory = Bunit.Services.GetRequiredService<Features.Tasks.TaskContentHistoryState>();
        state.TaskId = task.Id;
        await state.InitializeAsync();
        Assert.NotNull(state.Task);

        // The render token only moves on the success path: a call that hits a guarded
        // early return (here the busy precondition) must leave it untouched. The
        // generation/stale guard enforces the same rule but cannot be tripped in this
        // harness — the in-memory handlers complete without yielding, so there is no
        // suspension point to advance the generation mid-flight.
        var before = state.RenderVersion;
        state.Busy = true;
        await state.OnStatusChanged(TaskItemStatus.InProgress);
        Assert.Equal(before, state.RenderVersion);
    }

    [Fact]
    public async Task TaskDetailState_BusyFlagClearedAfterSuccessfulMutation()
    {
        var task = DbContext.Tasks.Single(t => t.Title == "Task One");
        var state = Bunit.Services.GetRequiredService<Features.Tasks.TaskDetailState>();
        state.Workspace = Bunit.Services.GetRequiredService<Features.Tasks.TaskWorkspaceState>();
        state.Reviewers = Bunit.Services.GetRequiredService<Features.Tasks.TaskReviewersState>();
        state.Proposals = Bunit.Services.GetRequiredService<Features.Tasks.TaskProposalsState>();
        state.ContentHistory = Bunit.Services.GetRequiredService<Features.Tasks.TaskContentHistoryState>();
        state.TaskId = task.Id;
        await state.InitializeAsync();
        Assert.NotNull(state.Task);
        Assert.False(state.Busy);

        // The busy cleanup in the finally is guarded by the entry-captured generation so a
        // stale completion cannot clear the CURRENT generation's re-entrancy flag. On the
        // happy path the generation is unchanged, so the guard must still clear Busy; if the
        // guard ever inverted or compared the wrong field, Busy would stay true and the busy
        // precondition would reject every later mutation. (The stale-completion branch itself
        // cannot be tripped here: the in-memory handlers complete without yielding, so there is
        // no suspension point to advance the generation mid-flight.)
        await state.OnStatusChanged(TaskItemStatus.InProgress);
        Assert.False(state.Busy, "Busy must return to false after a successful mutation.");
    }

    [Fact]
    public async Task TaskDetailState_PageDisposeCleanupRunsOnlyForCurrentOwner()
    {
        var task = DbContext.Tasks.Single(t => t.Title == "Task One");
        var state = Bunit.Services.GetRequiredService<Features.Tasks.TaskDetailState>();
        state.Workspace = Bunit.Services.GetRequiredService<Features.Tasks.TaskWorkspaceState>();
        state.Reviewers = Bunit.Services.GetRequiredService<Features.Tasks.TaskReviewersState>();
        state.Proposals = Bunit.Services.GetRequiredService<Features.Tasks.TaskProposalsState>();
        state.ContentHistory = Bunit.Services.GetRequiredService<Features.Tasks.TaskContentHistoryState>();
        state.TaskId = task.Id;
        await state.InitializeAsync();
        Assert.NotNull(state.Task);

        // bUnit disposes the outgoing component BEFORE initializing the replacement - the
        // opposite of the real renderer, which initializes the successor during the diff and
        // only then drains the disposal queue - so the navigation ordering cannot be
        // reproduced here. Pin the ownership gating that TaskDetail.razor's Dispose relies on
        // instead: a predecessor whose page is no longer the owner must leave the shared
        // state untouched, and only the current owner may run the cleanup.
        var pageA = new object();
        var pageB = new object();
        state.AttachPage(pageA);
        state.AttachPage(pageB);
        var hook = new Func<Task>(() => Task.CompletedTask);
        state.RenderHook = hook;
        var generation = state.CurrentGeneration;

        // The predecessor's exact gated Dispose body: pageA is not the owner, so the poll
        // loop must keep running and the successor's hook must survive for pageB to use.
        if (state.DetachPage(pageA))
        {
            state.StopPolling();
            state.RenderHook = null;
        }
        Assert.Equal(generation, state.CurrentGeneration);
        Assert.Same(hook, state.RenderHook);

        // The successor's exact gated Dispose body: pageB owns the state, so the cleanup
        // runs - the poll is stopped (generation advances) and the hook is cleared.
        if (state.DetachPage(pageB))
        {
            state.StopPolling();
            state.RenderHook = null;
        }
        Assert.True(state.CurrentGeneration > generation);
        Assert.Null(state.RenderHook);
    }
}