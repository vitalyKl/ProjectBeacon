namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Common;
using Application.Persistence;
using Application.Authorization;
using Application.Devices;
using Application.Tasks;
using Domain.Entities.Tasks;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Common;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task HumanReportedResult_CancelsRemainingActorCommandAndAdvancesQueue()
    {
        var (projectId, task) = await SeedTaskAsync("Human report advances actor queue");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);
        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var second = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "second item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        await ClosePlannerTurnForTestAsync(task.Id);

        var firstActor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, first.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(firstActor.Success, firstActor.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(firstActor.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);

        Guid commandId;
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.SingleAsync(row =>
                row.Kind == WorkstationCommandKind.RunPipelineSession
                && row.PayloadJson.Contains(firstActor.Value.Id.ToString()),
                TestContext.Current.CancellationToken);
            command.Claim(TimeSpan.FromMinutes(5), "human-report-stop-test");
            commandId = command.Id;
            deviceId = command.DeviceId;
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        User human;
        using (TenantScope.EnterUnscoped())
        {
            human = User.Create("human-reporter", $"human-reporter-{Guid.NewGuid():N}@beacon.local", "hash");
            _db.Users.Add(human);
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, human.Id, MemberRole.Owner));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actor = new ActorContext(
            ActorType.Human, human.Id, false, null, null, projectId, null, ApiTokenCapability.None);
        var queue = new PipelineActorQueueDispatcher(factory, spawner);
        var report = await new ReportSubtaskResultHandler(factory, pipelineQueue: queue)
            .HandleAsync(new ReportSubtaskResultCommand(
                new ReportSubtaskResultRequest(task.Id, first.Value.Id, "diff://manual", "Manually verified."),
                actor), TestContext.Current.CancellationToken);

        Assert.True(report.Success, report.Error);

        // A late completion from the closed Planner can retry queue dispatch while the
        // human-reported Actor is still draining locally. It must not start the next Actor.
        await queue.DispatchNextAsync(task.Id, planner.Value!.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var firstSubtask = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(subtask => subtask.Id == first.Value.Id, TestContext.Current.CancellationToken);
            var secondSubtask = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(subtask => subtask.Id == second.Value!.Id, TestContext.Current.CancellationToken);
            var firstSession = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(session => session.Id == firstActor.Value.Id, TestContext.Current.CancellationToken);
            var command = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            var stopCommand = await _db.WorkstationCommands.IgnoreQueryFilters()
                .SingleAsync(row => row.Kind == WorkstationCommandKind.CancelRunningCommand,
                    TestContext.Current.CancellationToken);

            Assert.Equal(SubtaskStatus.Done, firstSubtask.Status);
            Assert.Equal(SubtaskStatus.Pending, secondSubtask.Status);
            Assert.Equal(SessionStatus.Closed, firstSession.Status);
            Assert.Equal(WorkstationCommandStatus.Running, command.Status);
            Assert.Equal(WorkstationCommandStatus.Pending, stopCommand.Status);
            Assert.Equal(0, await _db.PipelineSessions.IgnoreQueryFilters().CountAsync(
                session => session.TaskId == task.Id
                    && session.Role == PipelineRole.Actor
                    && session.SubtaskId == second.Value!.Id,
                TestContext.Current.CancellationToken));
            using var payload = JsonDocument.Parse(stopCommand.PayloadJson);
            Assert.Equal(commandId, payload.RootElement.GetProperty("targetCommandId").GetGuid());
            Assert.Equal(1, payload.RootElement.GetProperty("generation").GetInt32());

            stopCommand.Claim(TimeSpan.FromMinutes(5), "human-report-control-test");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var acknowledged = await new CompleteCommandHandler(factory, queue)
            .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                commandId,
                deviceId,
                Success: false,
                ResultJson: null,
                Error: "The workstation stopped the command after a server cancellation request.",
                Generation: 1,
                Cancelled: true)), TestContext.Current.CancellationToken);
        Assert.True(acknowledged.Success, acknowledged.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var secondSubtask = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(subtask => subtask.Id == second.Value!.Id, TestContext.Current.CancellationToken);
            var secondSession = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(session => session.TaskId == task.Id && session.Role == PipelineRole.Actor
                    && session.SubtaskId == second.Value!.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.InProgress, secondSubtask.Status);
            Assert.True(secondSession.Status is SessionStatus.Ready or SessionStatus.Active);
        }
    }

    [Fact]
    public async Task StartActorSession_BlocksWhilePlannerTurnIsOpen()
    {
        var (projectId, task) = await SeedTaskAsync("Actor waits for Planner");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first work item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);

        var result = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Planner session is still open", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(spawner.Calls, call => call.Role == PipelineRole.Actor);
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(SubtaskStatus.Pending,
                await _db.Subtasks.Where(row => row.Id == subtask.Value.Id)
                    .Select(row => row.Status).SingleAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task StartActorSession_UsesFifoOrderForManualStarts()
    {
        var (projectId, task) = await SeedTaskAsync("Actor queue FIFO");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var second = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "second item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        await ClosePlannerTurnForTestAsync(task.Id);

        var outOfOrder = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, second.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.False(outOfOrder.Success);
        Assert.Contains("earlier subtask is still unfinished", outOfOrder.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(spawner.Calls, call => call.Role == PipelineRole.Actor);

        var firstActor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, first.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(firstActor.Success, firstActor.Error);
        Assert.Equal(first.Value.Id, firstActor.Value!.SubtaskId);
        Assert.Single(spawner.Calls, call => call.Role == PipelineRole.Actor);
    }

    [Fact]
    public async Task StartActorSession_DoesNotSkipEarlierInProgressSubtaskWithoutSession()
    {
        var (projectId, task) = await SeedTaskAsync("Actor queue keeps a crashed predecessor");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var second = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "second item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        await ClosePlannerTurnForTestAsync(task.Id);

        using (TenantScope.EnterUnscoped())
        {
            var updated = await _db.Subtasks
                .Where(row => row.Id == first.Value!.Id && row.Status == SubtaskStatus.Pending)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, SubtaskStatus.InProgress),
                    TestContext.Current.CancellationToken);
            Assert.Equal(1, updated);
        }

        var skipped = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, second.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(skipped.Success);
        Assert.Contains("earlier subtask is still unfinished", skipped.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(spawner.Calls, call => call.Role == PipelineRole.Actor);
    }

    [Fact]
    public async Task RetryPlanner_BlocksWhileAnActorIsQueued()
    {
        var (projectId, task) = await SeedTaskAsync("Planner cannot overtake Actor");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "actor work"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(task.Id);

        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var retry = await new RetryPipelineSessionHandler(factory, spawner)
            .HandleAsync(new RetryPipelineSessionCommand(
                new RetryPipelineSessionRequest(planner.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(retry.Success);
        Assert.Contains("Actor session is queued or running", retry.Error, StringComparison.Ordinal);
        Assert.Single(spawner.Calls, call => call.Role == PipelineRole.Planner);
    }

    [Fact]
    public async Task StartActorSession_SessionInsertFailure_RollsBackSubtaskAndStageClaims()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);

        using (TenantScope.EnterUnscoped())
        {
            await _db.Tasks
                .Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.PipelineStage, TaskPipelineStage.ReopenedForRevision), TestContext.Current.CancellationToken);
        }

        await ClosePlannerTurnForTestAsync(task.Id);
        var resultHandler = new StartActorSessionHandler(factory, new SessionInsertFailingSpawner());
        await Assert.ThrowsAsync<DbUpdateException>(() => resultHandler.HandleAsync(
            new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken));

        using (TenantScope.EnterUnscoped())
        {
            var stage = await _db.Tasks.AsNoTracking()
                .Where(t => t.Id == task.Id)
                .Select(t => t.PipelineStage)
                .FirstAsync(TestContext.Current.CancellationToken);
            var status = await _db.Subtasks.AsNoTracking()
                .Where(s => s.Id == sub.Value!.Id)
                .Select(s => s.Status)
                .FirstAsync(TestContext.Current.CancellationToken);

            Assert.Equal(TaskPipelineStage.ReopenedForRevision, stage);
            Assert.Equal(SubtaskStatus.Pending, status);
            Assert.Equal(0, await _db.PipelineSessions.CountAsync(
                s => s.TaskId == task.Id && s.Role == PipelineRole.Actor,
                TestContext.Current.CancellationToken));
        }
    }

    private sealed class SessionInsertFailingSpawner : ISessionSpawner
    {
        public async Task<SpawnedSession> SpawnAsync(
            IBeaconDb db,
            Guid projectId,
            PipelineRole role,
            Guid taskId,
            CancellationToken ct)
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TRIGGER fail_actor_session_insert
                BEFORE INSERT ON PipelineSessions
                BEGIN
                    SELECT RAISE(FAIL, 'simulated actor session persistence failure');
                END;
                """,
                ct);
            return new SpawnedSession(null, null, null);
        }
    }

    [Fact]
    public async Task StartActorSession_CrashWindow_NoOpenSession_DeterministicFailure_NoSpawn()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);

        // Simulate a crash between the claim commit and the session insert:
        // the subtask is InProgress, but no actor session was persisted.
        using (TenantScope.EnterUnscoped())
        {
            var updated = await _db.Subtasks
                .Where(s => s.Id == sub.Value!.Id && s.Status == SubtaskStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(s => s.Status, SubtaskStatus.InProgress), TestContext.Current.CancellationToken);
            Assert.Equal(1, updated);
        }

        await ClosePlannerTurnForTestAsync(task.Id);
        var result = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("Subtask is in progress without an open Actor session. Fail and reopen it to retry.", result.Error);
        // StartPipeline already spawned a Planner session; this start must not spawn an Actor one.
        Assert.DoesNotContain(spawner.Calls, c => c.Role == PipelineRole.Actor);

        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(0, await _db.PipelineSessions.CountAsync(s => s.TaskId == task.Id && s.Role == PipelineRole.Actor, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task StartActorSession_WithOpenSession_ReturnsSameSession_WithoutRespawn()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);

        await ClosePlannerTurnForTestAsync(task.Id);
        var first = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        // A second start for the same subtask returns the open session instead of spawning.
        await ClosePlannerTurnForTestAsync(task.Id);
        var again = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(again.Success, again.Error);
        Assert.Equal(first.Value!.Id, again.Value!.Id);
        // One Actor spawn total (the Planner spawn came from StartPipeline).
        Assert.Single(spawner.Calls, c => c.Role == PipelineRole.Actor);

        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(1, await _db.PipelineSessions.CountAsync(s => s.TaskId == task.Id && s.Role == PipelineRole.Actor, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task StartActorSession_WaitingForUser_ReturnsExistingSessionWithoutRespawn()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);

        await ClosePlannerTurnForTestAsync(task.Id);
        var first = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        using (TenantScope.EnterUnscoped())
        {
            await _db.Subtasks
                .Where(s => s.Id == sub.Value.Id && s.Status == SubtaskStatus.InProgress)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubtaskStatus.WaitingForUser), TestContext.Current.CancellationToken);
            await _db.PipelineSessions
                .Where(s => s.Id == first.Value!.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.WaitingForUser), TestContext.Current.CancellationToken);
        }

        await ClosePlannerTurnForTestAsync(task.Id);
        var again = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);

        Assert.True(again.Success, again.Error);
        Assert.Equal(first.Value!.Id, again.Value!.Id);
        Assert.Single(spawner.Calls, call => call.Role == PipelineRole.Actor);
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(SubtaskStatus.WaitingForUser,
                await _db.Subtasks.Where(s => s.Id == sub.Value.Id).Select(s => s.Status).SingleAsync(TestContext.Current.CancellationToken));
            Assert.Equal(SessionStatus.WaitingForUser,
                await _db.PipelineSessions.Where(s => s.Id == first.Value.Id).Select(s => s.Status).SingleAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task FailSubtask_PendingWithoutActorSession_AdvancesToNextQueuedSubtask()
    {
        var (projectId, task) = await SeedTaskAsync("Fail a pending subtask");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var failedSubtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "This work is no longer needed."), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        var nextSubtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "Continue with the next item."), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(failedSubtask.Success, failedSubtask.Error);
        Assert.True(nextSubtask.Success, nextSubtask.Error);

        using (TenantScope.EnterUnscoped())
        {
            var plannerRow = await _db.PipelineSessions
                .SingleAsync(row => row.Id == planner.Value!.Id, TestContext.Current.CancellationToken);
            plannerRow.Close();
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var queue = new PipelineActorQueueDispatcher(factory, spawner);
        var failed = await new FailSubtaskHandler(factory, queue)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(
                task.Id, failedSubtask.Value!.Id, "The pending work was superseded."), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(failed.Success, failed.Error);
        using (TenantScope.EnterUnscoped())
        {
            var first = await _db.Subtasks.AsNoTracking()
                .SingleAsync(row => row.Id == failedSubtask.Value.Id, TestContext.Current.CancellationToken);
            var next = await _db.Subtasks.AsNoTracking()
                .SingleAsync(row => row.Id == nextSubtask.Value!.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.Failed, first.Status);
            Assert.Equal(SubtaskStatus.InProgress, next.Status);

            var actor = await _db.PipelineSessions.AsNoTracking()
                .SingleAsync(row => row.TaskId == task.Id && row.Role == PipelineRole.Actor,
                    TestContext.Current.CancellationToken);
            Assert.Equal(nextSubtask.Value!.Id, actor.SubtaskId);
            Assert.Equal(SessionStatus.Active, actor.Status);
        }
    }

    [Fact]
    public async Task FailSubtask_WhileWaitingForUser_ClosesActorAndCancelsWorkstationCommand()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel waiting Actor");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var plannerSpawner = new FakeSpawner(backendId);
        var initialPlanner = await new StartPipelineHandler(factory, plannerSpawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(initialPlanner.Success, initialPlanner.Error);

        using (TenantScope.EnterUnscoped())
        {
            var plannerSession = await _db.PipelineSessions
                .SingleAsync(row => row.Id == initialPlanner.Value!.Id, TestContext.Current.CancellationToken);
            plannerSession.Close();
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            await _db.Tasks
                .Where(row => row.Id == task.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.PipelineStage, TaskPipelineStage.Executing), TestContext.Current.CancellationToken);
        }

        var created = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        var next = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work on the next queued item"), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(next.Success, next.Error);

        var actorSpawner = new FakeSpawner(backendId);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, actorSpawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, created.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(actor.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);

        Guid commandId;
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.SingleAsync(row =>
                row.Kind == WorkstationCommandKind.RunPipelineSession
                && row.PayloadJson.Contains(actor.Value.Id.ToString()),
                TestContext.Current.CancellationToken);
            command.Claim(TimeSpan.FromMinutes(5), "fail-subtask-stop-test");
            commandId = command.Id;
            deviceId = command.DeviceId;
            await _db.Subtasks
                .Where(row => row.Id == created.Value.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, SubtaskStatus.WaitingForUser), TestContext.Current.CancellationToken);
            await _db.PipelineSessions
                .Where(row => row.Id == actor.Value.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, SessionStatus.WaitingForUser), TestContext.Current.CancellationToken);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var pipelineQueue = new PipelineActorQueueDispatcher(factory, actorSpawner);
        var failed = await new FailSubtaskHandler(factory, pipelineQueue)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(task.Id, created.Value.Id, "cancel the waiting Actor"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(failed.Success, failed.Error);
        Assert.Equal(SubtaskStatus.Failed, failed.Value!.Subtasks.Single(row => row.Id == created.Value.Id).Status);

        // Retrying a failed state also retries best-effort cleanup; cancellation is idempotent.
        var retried = await new FailSubtaskHandler(factory, pipelineQueue)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(task.Id, created.Value.Id, "retry cancellation"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(retried.Success, retried.Error);

        using (TenantScope.EnterUnscoped())
        {
            var session = await _db.PipelineSessions.AsNoTracking()
                .SingleAsync(row => row.Id == actor.Value.Id, TestContext.Current.CancellationToken);
            var command = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            var nextSubtask = await _db.Subtasks.AsNoTracking()
                .SingleAsync(row => row.Id == next.Value!.Id, TestContext.Current.CancellationToken);
            var stopCommand = await _db.WorkstationCommands.SingleAsync(row =>
                row.Kind == WorkstationCommandKind.CancelRunningCommand,
                TestContext.Current.CancellationToken);

            Assert.Equal(SessionStatus.Closed, session.Status);
            Assert.Equal(WorkstationCommandStatus.Running, command.Status);
            Assert.NotNull(command.LeaseExpiresAt);
            Assert.Equal(SubtaskStatus.Pending, nextSubtask.Status);
            Assert.Equal(WorkstationCommandStatus.Pending, stopCommand.Status);
            using var payload = JsonDocument.Parse(stopCommand.PayloadJson);
            Assert.Equal(commandId, payload.RootElement.GetProperty("targetCommandId").GetGuid());
            Assert.Equal(1, payload.RootElement.GetProperty("generation").GetInt32());

            stopCommand.Claim(TimeSpan.FromMinutes(5), "fail-subtask-control-test");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var acknowledged = await new CompleteCommandHandler(factory, pipelineQueue)
            .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                commandId,
                deviceId,
                Success: false,
                ResultJson: null,
                Error: "The workstation stopped the command after a server cancellation request.",
                Generation: 1,
                Cancelled: true)), TestContext.Current.CancellationToken);
        Assert.True(acknowledged.Success, acknowledged.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var nextSubtask = await _db.Subtasks.AsNoTracking()
                .SingleAsync(row => row.Id == next.Value!.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.InProgress, nextSubtask.Status);
            Assert.True(await _db.PipelineSessions.AsNoTracking().AnyAsync(row =>
                row.TaskId == task.Id && row.Role == PipelineRole.Actor
                && row.SubtaskId == next.Value!.Id
                && (row.Status == SessionStatus.Ready || row.Status == SessionStatus.Active),
                TestContext.Current.CancellationToken));

            var report = await _db.TaskWorkspaceSections.AsNoTracking()
                .SingleAsync(section => section.TaskId == task.Id
                    && section.AuthorSubtaskId == created.Value.Id
                    && section.Kind == "Report",
                    TestContext.Current.CancellationToken);
            Assert.Equal("report/" + created.Value.Id.ToString("N") + "/attempt-1", report.Key);
            Assert.Equal("Server", report.AuthorType);
            Assert.Equal("cancel the waiting Actor", report.Content);
        }
    }

    [Fact]
    public async Task StuckSubtask_FailAndReopen_RestartsThroughReviewVerdict()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);

        using (TenantScope.EnterUnscoped())
        {
            var updated = await _db.Subtasks
                .Where(s => s.Id == sub.Value!.Id && s.Status == SubtaskStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(s => s.Status, SubtaskStatus.InProgress), TestContext.Current.CancellationToken);
            Assert.Equal(1, updated);
        }

        // The stuck subtask fails deterministically on start; no spawn, no session.
        await ClosePlannerTurnForTestAsync(task.Id);
        var stuck = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(stuck.Success);
        Assert.DoesNotContain(spawner.Calls, c => c.Role == PipelineRole.Actor);

        // Operator recovery, no auto-retry: fail the subtask, run review, record a
        // ReopenSubtask verdict, then start the actor session again.
        var failed = await new FailSubtaskHandler(factory)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(task.Id, sub.Value.Id, "stuck after crash"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(failed.Success, failed.Error);
        Assert.Equal(SubtaskStatus.Failed, failed.Value!.Subtasks.Single(s => s.Id == sub.Value.Id).Status);

        using (new EnvGuard(ReopenCyclesEnv, null))
        {
            var review = await new StartReviewHandler(factory, spawner)
                .HandleAsync(new StartReviewCommand(new StartReviewRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(review.Success, review.Error);

            var launchedReview = await new LaunchSessionHandler(factory)
                .HandleAsync(new LaunchSessionCommand(
                    new LaunchSessionRequest(review.Value!.Id),
                    PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(launchedReview.Success, launchedReview.Error);

            Guid reviewCommandId;
            Guid reviewDeviceId;
            using (TenantScope.EnterUnscoped())
            {
                var reviewCommand = await _db.WorkstationCommands.SingleAsync(command =>
                    command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.PayloadJson.Contains(review.Value.Id.ToString()),
                    TestContext.Current.CancellationToken);
                reviewCommand.Claim(TimeSpan.FromMinutes(5), "review-stop-ack-test");
                reviewCommandId = reviewCommand.Id;
                reviewDeviceId = reviewCommand.DeviceId;
                await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var queue = new PipelineActorQueueDispatcher(factory, spawner);
            var reopened = await new RecordReviewVerdictHandler(factory, pipelineQueue: queue)
                .HandleAsync(new RecordReviewVerdictCommand(
                    new RecordReviewVerdictRequest(task.Id, ReviewVerdictKind.ReopenSubtask, "retry after crash", sub.Value.Id), PipelineTestActor.HumanAdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(reopened.Success, reopened.Error);
            Assert.Equal(TaskPipelineStage.ReopenedForRevision, reopened.Value!.Stage);
            var subtask = reopened.Value.Subtasks.Single(s => s.Id == sub.Value.Id);
            Assert.Equal(SubtaskStatus.Pending, subtask.Status);
            Assert.Equal(1, subtask.ReopenCount);
            Assert.Contains("retry after crash", subtask.Instructions);

            using (TenantScope.EnterUnscoped())
            {
                var actorCount = await _db.PipelineSessions.CountAsync(session =>
                    session.TaskId == task.Id && session.Role == PipelineRole.Actor,
                    TestContext.Current.CancellationToken);
                Assert.Equal(0, actorCount);

                var stopCommand = await _db.WorkstationCommands.SingleAsync(command =>
                    command.Kind == WorkstationCommandKind.CancelRunningCommand,
                    TestContext.Current.CancellationToken);
                Assert.Equal(WorkstationCommandStatus.Pending, stopCommand.Status);
                Assert.Equal(projectId, stopCommand.ProjectId);
                using var payload = JsonDocument.Parse(stopCommand.PayloadJson);
                Assert.Equal(reviewCommandId,
                    payload.RootElement.GetProperty("targetCommandId").GetGuid());
                Assert.Equal(1, payload.RootElement.GetProperty("generation").GetInt32());

                stopCommand.Claim(TimeSpan.FromMinutes(5), "review-control-test");
                await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var stopped = await new CompleteCommandHandler(factory, queue)
                .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                    reviewCommandId,
                    reviewDeviceId,
                    Success: false,
                    ResultJson: null,
                    Error: "The workstation stopped the command after a server cancellation request.",
                    Generation: 1,
                    Cancelled: true)), TestContext.Current.CancellationToken);
            Assert.True(stopped.Success, stopped.Error);

            var after = await new GetPipelineHandler(factory)
                .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
            Assert.Equal(TaskPipelineStage.Executing, after.Value!.Stage);
            Assert.Equal(SubtaskStatus.InProgress,
                after.Value.Subtasks.Single(s => s.Id == sub.Value.Id).Status);
            Assert.Contains(after.Value.Sessions, session =>
                session.Role == PipelineRole.Actor
                && session.SubtaskId == sub.Value.Id
                && session.Status is SessionStatus.Ready or SessionStatus.Active);
        }

        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(1, await _db.PipelineSessions.CountAsync(s => s.TaskId == task.Id && s.Role == PipelineRole.Actor, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task FailSubtask_DoneSubtask_Rejects_WithoutOverwriting()
    {
        var done = await SeedDoneSubtaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));

        var result = await new FailSubtaskHandler(factory)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(done.Task.Id, done.SubtaskId, "try to fail done"), PipelineTestActor.AdminFor(done.Task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("Subtask is already done; reopen it through a review verdict.", result.Error);

        using (TenantScope.EnterUnscoped())
        {
            var row = await _db.Subtasks.AsNoTracking().SingleAsync(s => s.Id == done.SubtaskId, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.Done, row.Status);
            Assert.Equal("ok", row.Summary); // untouched
        }
    }

    [Fact]
    public async Task FailSubtask_FailedSubtask_Idempotent_NoSecondWrite()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var first = await new FailSubtaskHandler(factory)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(task.Id, sub.Value.Id, "attempt 1 failed"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        var firstSub = first.Value!.Subtasks.Single(s => s.Id == sub.Value.Id);
        Assert.Equal(SubtaskStatus.Failed, firstSub.Status);

        // Repeating the failure is a no-op: same status, the first summary is kept.
        var again = await new FailSubtaskHandler(factory)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(task.Id, sub.Value.Id, "duplicate report"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(again.Success, again.Error);
        var againSub = again.Value!.Subtasks.Single(s => s.Id == sub.Value.Id);
        Assert.Equal(SubtaskStatus.Failed, againSub.Status);
        Assert.Equal(firstSub.Summary, againSub.Summary);

        using (TenantScope.EnterUnscoped())
        {
            var report = await _db.TaskWorkspaceSections.AsNoTracking()
                .SingleAsync(section => section.TaskId == task.Id && section.AuthorSubtaskId == sub.Value.Id,
                    TestContext.Current.CancellationToken);
            Assert.Equal("Report", report.Kind);
            Assert.Equal("Server", report.AuthorType);
            Assert.Equal("Actor", report.AuthorRole);
            Assert.Equal(actor.Value!.Id, report.AuthorSessionId);
            Assert.Equal("attempt 1 failed", report.Content);
        }
    }
    [Fact]
    public async Task ReportSubtaskResult_OversizedSummary_ReturnsValidationErrorInsteadOfDatabaseFailure()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var result = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(
                task.Id, sub.Value.Id, "verified-diff", new string('x', Subtask.MaxSummaryLength + 1)), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("5000-character limit", result.Error);
        using (TenantScope.EnterUnscoped())
        {
            var row = await _db.Subtasks.AsNoTracking().SingleAsync(s => s.Id == sub.Value.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.InProgress, row.Status);
            Assert.Null(row.Summary);
        }
    }

    [Fact]
    public async Task FailSubtask_OversizedReason_ReturnsValidationError()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);

        var result = await new FailSubtaskHandler(factory)
            .HandleAsync(new FailSubtaskCommand(new FailSubtaskRequest(
                task.Id, sub.Value.Id, new string('x', Subtask.MaxSummaryLength + 1)), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("5000-character limit", result.Error);
    }


    [Fact]
    public async Task StartActorSession_RequiresSessionDriveAtApplicationBoundary()
    {
        var (projectId, task) = await SeedTaskAsync("Actor authorization");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(
                new CreateSubtaskRequest(task.Id, "run actor"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);

        var taskWriteOnly = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            projectId, null, ApiTokenCapability.TaskWrite);
        await ClosePlannerTurnForTestAsync(task.Id);
        var result = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value!.Id), taskWriteOnly),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.DoesNotContain(spawner.Calls, call => call.Role == PipelineRole.Actor);
    }

    [Fact]
    public async Task LaunchSession_RequiresSessionDriveAtApplicationBoundary()
    {
        var (projectId, task) = await SeedTaskAsync("Launch authorization");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);
        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(
                new CreateSubtaskRequest(task.Id, "run actor"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var session = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(session.Success, session.Error);

        var taskWriteOnly = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            projectId, null, ApiTokenCapability.TaskWrite);
        var result = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(session.Value!.Id), taskWriteOnly),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.PipelineSessions.AsNoTracking()
                .SingleAsync(row => row.Id == session.Value.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SessionStatus.Ready, persisted.Status);
        }
    }

    [Fact]
    public async Task RetryPipelineSession_RejectsRolePinnedHarnessToken()
    {
        var (projectId, task) = await SeedTaskAsync("Retry authorization");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        using (TenantScope.EnterUnscoped())
        {
            var previous = await _db.PipelineSessions.SingleAsync(
                row => row.Id == planner.Value!.Id, TestContext.Current.CancellationToken);
            previous.Fail("planner crashed");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var pinnedPlannerToken = new ActorContext(
            ActorType.ApiToken,
            UserId: null,
            IsAdmin: false,
            TokenId: Guid.NewGuid(),
            DeviceId: null,
            ProjectId: projectId,
            OrgId: null,
            Capabilities: ApiTokenCapability.SessionDrive,
            PipelineRole: PipelineRole.Planner,
            PipelineTaskId: task.Id,
            PipelineSessionId: planner.Value!.Id);
        var result = await new RetryPipelineSessionHandler(factory, spawner)
            .HandleAsync(new RetryPipelineSessionCommand(
                new RetryPipelineSessionRequest(planner.Value.Id), pinnedPlannerToken),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(1, await _db.PipelineSessions.CountAsync(
                row => row.TaskId == task.Id, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task GetPipeline_EnforcesTaskReadAtApplicationBoundary()
    {
        var (projectId, task) = await SeedTaskAsync("Pipeline read authorization");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var writeOnly = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            projectId, null, ApiTokenCapability.TaskWrite);

        var denied = await new GetPipelineHandler(factory).HandleAsync(
            new GetPipelineCommand(new GetPipelineRequest(task.Id), writeOnly),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);

        var readOnly = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            projectId, null, ApiTokenCapability.TaskRead);
        var allowed = await new GetPipelineHandler(factory).HandleAsync(
            new GetPipelineCommand(new GetPipelineRequest(task.Id), readOnly),
            TestContext.Current.CancellationToken);

        Assert.True(allowed.Success, allowed.Error);
    }

    [Fact]
    public async Task PlannerHarness_CannotStartOrLaunchActorButCanLaunchReviewWithinPinnedTask()
    {
        var (projectId, task) = await SeedTaskAsync("Planner role launch boundaries");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        using (TenantScope.EnterUnscoped())
        {
            var plannerRow = await _db.PipelineSessions.SingleAsync(
                row => row.Id == planner.Value!.Id, TestContext.Current.CancellationToken);
            plannerRow.Launch("planner-harness");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var plannerActor = new ActorContext(
            ActorType.ApiToken,
            UserId: null,
            IsAdmin: false,
            TokenId: Guid.NewGuid(),
            DeviceId: null,
            ProjectId: projectId,
            OrgId: null,
            Capabilities: ApiTokenCapability.SessionDrive,
            PipelineRole: PipelineRole.Planner,
            PipelineTaskId: task.Id,
            PipelineSessionId: planner.Value!.Id);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(
                new CreateSubtaskRequest(task.Id, "implement the planned work"), plannerActor),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);

        var directActorStart = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value!.Id), plannerActor),
                TestContext.Current.CancellationToken);
        Assert.False(directActorStart.Success);
        Assert.Equal(ErrorKind.Forbidden, directActorStart.Kind);

        // The active Planner harness may auto-launch only its own Review session.
        // This fixture deliberately provides no Review model backend.
        var reviewSession = PipelineSession.Create(
            task.Id, projectId, PipelineRole.Review, "review", null, null, null);
        using (TenantScope.EnterUnscoped())
        {
            _db.PipelineSessions.Add(reviewSession);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await SetPipelineStageForLaunchAsync(task.Id, TaskPipelineStage.Reviewing);
        var plannerReviewLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(reviewSession.Id), plannerActor),
                TestContext.Current.CancellationToken);
        Assert.False(plannerReviewLaunch.Success);
        Assert.Contains("No model backend is configured", plannerReviewLaunch.Error);

        // The Planner turn must close before the Worker can start the queued Actor.
        await SetPipelineStageForLaunchAsync(task.Id, TaskPipelineStage.Executing);
        await ClosePlannerTurnForTestAsync(task.Id);

        var worker = new ActorContext(
            ActorType.Worker,
            UserId: null,
            IsAdmin: false,
            TokenId: null,
            DeviceId: null,
            ProjectId: projectId,
            OrgId: null,
            Capabilities: ApiTokenCapability.None,
            PipelineTaskId: task.Id);
        var actorSession = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value.Id), worker),
                TestContext.Current.CancellationToken);
        Assert.True(actorSession.Success, actorSession.Error);

        var plannerActorLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(actorSession.Value!.Id), plannerActor),
                TestContext.Current.CancellationToken);
        Assert.False(plannerActorLaunch.Success);
        Assert.Equal(ErrorKind.Forbidden, plannerActorLaunch.Kind);

        var workerActorLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(actorSession.Value.Id), worker),
                TestContext.Current.CancellationToken);
        Assert.True(workerActorLaunch.Success, workerActorLaunch.Error);

        var workerReviewLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(reviewSession.Id), worker),
                TestContext.Current.CancellationToken);
        Assert.False(workerReviewLaunch.Success);
        Assert.Equal(ErrorKind.Forbidden, workerReviewLaunch.Kind);
    }

}
