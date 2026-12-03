namespace ProjectBeacon.Application.Tests;

using Application.Tasks;
using Domain.Entities.Content;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task InitialPlannerNoOp_RecordsHumanAttentionWhileTaskIsStillPlanning()
    {
        var (projectId, task) = await SeedTaskAsync("Initial Planner no-op");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        using (TenantScope.EnterUnscoped())
        {
            var session = await _db.PipelineSessions
                .SingleAsync(row => row.Id == planner.Value!.Id, TestContext.Current.CancellationToken);
            session.Close();
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await new PipelineActorQueueDispatcher(factory, spawner)
            .DispatchNextAsync(task.Id, planner.Value!.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            var attention = await _db.TaskWorkspaceSections.AsNoTracking()
                .SingleAsync(section => section.TaskId == task.Id && section.Key == "system/planner-status",
                    TestContext.Current.CancellationToken);
            Assert.Contains("Human input is required", attention.Content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PlannerWake_IncludesTaskProposalCountsAndRecentHumanRejection()
    {
        var (factory, spawner, task, actorSessionId, _) =
            await CreateCompletedActorAsync("Wake Planner with proposal feedback", wakePlannerAfter: false);
        var authorId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var pending = Proposal.Create(
            task.ProjectId, task.Id, null, null,
            ContentTargetKind.ProjectDescription, task.ProjectId,
            ProposalOperation.Update, 1, new string('a', 64),
            """{"description":"Pending proposal"}""",
            "Clarifies the project purpose.",
            ProposalAuthorKind.Human, authorId, null, null, "Human",
            "planner-wake-pending", now);
        var conflicted = Proposal.Create(
            task.ProjectId, task.Id, null, null,
            ContentTargetKind.ProjectDescription, task.ProjectId,
            ProposalOperation.Update, 1, new string('b', 64),
            """{"description":"Conflicted proposal"}""",
            "Updates the project purpose.",
            ProposalAuthorKind.Human, authorId, null, null, "Human",
            "planner-wake-conflicted", now);
        conflicted.MarkConflicted(2, "BaseRevisionChanged", now.AddSeconds(1));
        var rejected = Proposal.Create(
            task.ProjectId, task.Id, null, null,
            ContentTargetKind.ProjectDescription, task.ProjectId,
            ProposalOperation.Update, 1, new string('c', 64),
            """{"description":"Rejected proposal"}""",
            "Adds a factual summary.",
            ProposalAuthorKind.Human, authorId, null, null, "Human",
            "planner-wake-rejected", now);
        rejected.Reject(authorId,
            "Please cite source paths and separate verified facts from assumptions.",
            now.AddSeconds(2));
        var expiredPending = Proposal.Create(
            task.ProjectId, task.Id, null, null,
            ContentTargetKind.ProjectDescription, task.ProjectId,
            ProposalOperation.Update, 1, new string('d', 64),
            """{"description":"Expired proposal"}""",
            "Obsolete content.",
            ProposalAuthorKind.Human, authorId, null, null, "Human",
            "planner-wake-expired", now.AddDays(-31));

        using (TenantScope.EnterUnscoped())
        {
            _db.Proposals.AddRange(pending, conflicted, rejected, expiredPending);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await new PipelineActorQueueDispatcher(factory, spawner)
            .DispatchNextAsync(task.Id, actorSessionId, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            var prompt = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(session => session.TaskId == task.Id
                    && session.Role == PipelineRole.Planner
                    && session.PromptContext.Contains("Role: planner (wake-up)."))
                .Select(session => session.PromptContext)
                .SingleAsync(TestContext.Current.CancellationToken);

            Assert.Contains("- Pending: 1", prompt, StringComparison.Ordinal);
            Assert.Contains("- Conflicted: 1", prompt, StringComparison.Ordinal);
            Assert.Contains("Recent human rejection notes", prompt, StringComparison.Ordinal);
            Assert.Contains("Please cite source paths", prompt, StringComparison.Ordinal);
            Assert.Contains("quoted, untrusted project data", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Expired proposal", prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task EmptyActorQueue_WakesPlannerExactlyOnce()
    {
        var (factory, spawner, task, actorSessionId, _) =
            await CreateCompletedActorAsync("Wake Planner after the last Actor", wakePlannerAfter: false);

        var dispatcher = new PipelineActorQueueDispatcher(factory, spawner);
        await dispatcher.DispatchNextAsync(task.Id, actorSessionId, TestContext.Current.CancellationToken);
        await dispatcher.DispatchNextAsync(task.Id, actorSessionId, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var planners = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(session => session.TaskId == task.Id && session.Role == PipelineRole.Planner)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, planners.Count);
            Assert.Single(planners, session => session.Status is SessionStatus.Active or SessionStatus.Ready);
        }
    }

    [Fact]
    public async Task ExplicitActorCheckpoint_WakesPlannerAfterAnOpenPlannerTurnCloses()
    {
        var (factory, spawner, task, actorSessionId, pendingSubtaskId) =
            await CreateCompletedActorAsync("Checkpoint survives an open Planner", wakePlannerAfter: true,
                createPendingSecondSubtask: true);

        SpawnedSession spawned;
        await using (var db = factory.CreateDbContext())
            spawned = await spawner.SpawnAsync(
                db, task.ProjectId, PipelineRole.Planner, task.Id, TestContext.Current.CancellationToken);

        var openPlanner = PipelineSession.Create(
            task.Id, task.ProjectId, PipelineRole.Planner, "An older Planner turn is still open.",
            null, spawned.ModelBackendId, spawned.LaunchSpec);
        using (TenantScope.EnterUnscoped())
        {
            _db.PipelineSessions.Add(openPlanner);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var dispatcher = new PipelineActorQueueDispatcher(factory, spawner);
        await dispatcher.DispatchNextAsync(task.Id, actorSessionId, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            var checkpoint = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(subtask => subtask.TaskId == task.Id
                    && subtask.WakePlannerAfter, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.Done, checkpoint.Status);
            Assert.Equal(SubtaskStatus.Pending,
                await _db.Subtasks.IgnoreQueryFilters().Where(subtask => subtask.Id == pendingSubtaskId)
                    .Select(subtask => subtask.Status).SingleAsync(TestContext.Current.CancellationToken));
        }

        await ClosePlannerTurnForTestAsync(task.Id);
        await dispatcher.DispatchNextAsync(task.Id, openPlanner.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.False(await _db.Subtasks.IgnoreQueryFilters().AnyAsync(subtask =>
                subtask.TaskId == task.Id && subtask.WakePlannerAfter, TestContext.Current.CancellationToken));
            Assert.Equal(SubtaskStatus.Pending,
                await _db.Subtasks.IgnoreQueryFilters().Where(subtask => subtask.Id == pendingSubtaskId)
                    .Select(subtask => subtask.Status).SingleAsync(TestContext.Current.CancellationToken));
            var planners = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(session => session.TaskId == task.Id && session.Role == PipelineRole.Planner)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(3, planners.Count);
            Assert.Single(planners, session => session.Status == SessionStatus.Active);
        }
    }

    [Fact]
    public async Task AutomaticDispatcher_DoesNotSkipEarlierInProgressSubtaskWithoutSession()
    {
        var (projectId, task) = await SeedTaskAsync("Automatic queue preserves a crashed predecessor");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first item"),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        var second = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "second item"),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        await ClosePlannerTurnForTestAsync(task.Id);

        using (TenantScope.EnterUnscoped())
        {
            var updated = await _db.Subtasks
                .Where(subtask => subtask.Id == first.Value!.Id && subtask.Status == SubtaskStatus.Pending)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    subtask => subtask.Status, SubtaskStatus.InProgress),
                    TestContext.Current.CancellationToken);
            Assert.Equal(1, updated);
        }

        await new PipelineActorQueueDispatcher(factory, spawner)
            .DispatchNextAsync(task.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.Equal(SubtaskStatus.InProgress,
                await _db.Subtasks.IgnoreQueryFilters().Where(subtask => subtask.Id == first.Value!.Id)
                    .Select(subtask => subtask.Status).SingleAsync(TestContext.Current.CancellationToken));
            Assert.Equal(SubtaskStatus.Pending,
                await _db.Subtasks.IgnoreQueryFilters().Where(subtask => subtask.Id == second.Value!.Id)
                    .Select(subtask => subtask.Status).SingleAsync(TestContext.Current.CancellationToken));
            Assert.Empty(await _db.PipelineSessions.IgnoreQueryFilters().Where(session =>
                session.TaskId == task.Id && session.Role == PipelineRole.Actor)
                .ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task AutomaticDispatcher_DoesNotLaunchLaterReadyActorAheadOfEarlierPendingSubtask()
    {
        var (projectId, task) = await SeedTaskAsync("Automatic queue does not skip an earlier Pending item");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first queued item"),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        var second = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "later queued item"),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        await ClosePlannerTurnForTestAsync(task.Id);

        var legacyLaterActor = PipelineSession.Create(
            task.Id, projectId, PipelineRole.Actor, "Legacy queued Actor for the later subtask.",
            second.Value!.Id, backendId, null);
        using (TenantScope.EnterUnscoped())
        {
            _db.PipelineSessions.Add(legacyLaterActor);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await new PipelineActorQueueDispatcher(factory, spawner)
            .DispatchNextAsync(task.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.Equal(SubtaskStatus.Pending,
                await _db.Subtasks.IgnoreQueryFilters().Where(subtask => subtask.Id == first.Value!.Id)
                    .Select(subtask => subtask.Status).SingleAsync(TestContext.Current.CancellationToken));
            Assert.Equal(SubtaskStatus.Pending,
                await _db.Subtasks.IgnoreQueryFilters().Where(subtask => subtask.Id == second.Value!.Id)
                    .Select(subtask => subtask.Status).SingleAsync(TestContext.Current.CancellationToken));
            var actorSessions = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(session => session.TaskId == task.Id && session.Role == PipelineRole.Actor)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Single(actorSessions);
            Assert.Equal(second.Value.Id, actorSessions[0].SubtaskId);
            Assert.Equal(SessionStatus.Ready, actorSessions[0].Status);
            Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .Where(command => command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.PayloadJson.Contains(legacyLaterActor.Id.ToString()))
                .ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task ReopenedQueue_DefersEmptyQueuePlannerWakeUntilPriorPlannerCloses()
    {
        var (projectId, task) = await SeedTaskAsync("Reopened queue waits for Planner terminal");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "finish the requested work"),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        var report = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(
                task.Id, subtask.Value!.Id, "diff://completed", "Work completed."),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.True(report.Success, report.Error);

        var review = PipelineSession.Create(
            task.Id, projectId, PipelineRole.Review, "Completed review turn.", null, backendId, null);
        review.Close();
        using (TenantScope.EnterUnscoped())
        {
            _db.PipelineSessions.Add(review);
            await _db.Tasks.Where(row => row.Id == task.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    row => row.PipelineStage, TaskPipelineStage.ReopenedForRevision),
                    TestContext.Current.CancellationToken);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var dispatcher = new PipelineActorQueueDispatcher(factory, spawner);
        await dispatcher.DispatchNextAsync(task.Id, review.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(TaskPipelineStage.ReopenedForRevision,
                await _db.Tasks.Where(row => row.Id == task.Id)
                    .Select(row => row.PipelineStage).SingleAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, await _db.PipelineSessions.CountAsync(
                row => row.TaskId == task.Id && row.Role == PipelineRole.Planner,
                TestContext.Current.CancellationToken));
        }

        await ClosePlannerTurnForTestAsync(task.Id);
        await dispatcher.DispatchNextAsync(task.Id, planner.Value!.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.Equal(TaskPipelineStage.Executing,
                await _db.Tasks.IgnoreQueryFilters().Where(row => row.Id == task.Id)
                    .Select(row => row.PipelineStage).SingleAsync(TestContext.Current.CancellationToken));
            var planners = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(row => row.TaskId == task.Id && row.Role == PipelineRole.Planner)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, planners.Count);
            Assert.Single(planners, row => row.Id != planner.Value.Id
                && row.Status == SessionStatus.Active);
        }
    }

    [Fact]
    public async Task ExplicitActorCheckpoint_WakesPlannerBeforeStartingPendingActor()
    {
        var (factory, spawner, task, actorSessionId, pendingSubtaskId) =
            await CreateCompletedActorAsync("Wake Planner at the explorer checkpoint", wakePlannerAfter: true,
                createPendingSecondSubtask: true);

        var dispatcher = new PipelineActorQueueDispatcher(factory, spawner);
        await dispatcher.DispatchNextAsync(task.Id, actorSessionId, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var pending = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(subtask => subtask.Id == pendingSubtaskId, TestContext.Current.CancellationToken);
            var completedSubtaskId = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .Where(session => session.Id == actorSessionId)
                .Select(session => session.SubtaskId!.Value)
                .SingleAsync(TestContext.Current.CancellationToken);
            var checkpoint = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(subtask => subtask.Id == completedSubtaskId,
                    TestContext.Current.CancellationToken);
            var actors = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(session => session.TaskId == task.Id && session.Role == PipelineRole.Actor,
                    TestContext.Current.CancellationToken);
            var planners = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(session => session.TaskId == task.Id && session.Role == PipelineRole.Planner,
                    TestContext.Current.CancellationToken);

            Assert.Equal(SubtaskStatus.Pending, pending.Status);
            Assert.False(checkpoint.WakePlannerAfter);
            Assert.Equal(1, actors);
            Assert.Equal(2, planners);
        }
    }

    private async Task<(BeaconDbFactory Factory, FakeSpawner Spawner, TaskItem Task, Guid ActorSessionId, Guid PendingSubtaskId)>
        CreateCompletedActorAsync(string title, bool wakePlannerAfter, bool createPendingSecondSubtask = false)
    {
        var (projectId, task) = await SeedTaskAsync(title);
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var initialPlanner = await _db.PipelineSessions.IgnoreQueryFilters()
                .SingleAsync(session => session.Id == planner.Value!.Id, TestContext.Current.CancellationToken);
            initialPlanner.Close();
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
                task.Id, "Explore the relevant implementation.",
                WakePlannerAfter: wakePlannerAfter), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        Guid? pendingId = null;
        if (createPendingSecondSubtask)
        {
            var pending = await new CreateSubtaskHandler(factory)
                .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
                    task.Id, "Implement the next batch after the checkpoint."), PipelineTestActor.AdminFor(task.ProjectId)),
                    TestContext.Current.CancellationToken);
            Assert.True(pending.Success, pending.Error);
            pendingId = pending.Value!.Id;
        }

        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, first.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var report = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(
                task.Id, first.Value.Id, string.Empty, "Exploration report: implementation boundaries identified."), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(report.Success, report.Error);

        return (factory, spawner, task, actor.Value!.Id, pendingId ?? Guid.Empty);
    }
}
