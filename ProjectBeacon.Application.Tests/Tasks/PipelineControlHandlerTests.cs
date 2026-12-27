namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Common;
using Application.Authorization;
using Application.Devices;
using Domain.Entities.Devices;
using Domain.Entities.Chat;
using Application.Tasks;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task CancelPipeline_ClosesSessions_CancelsCommands_AndReturnsActiveSubtasksToPending()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel full pipeline");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);
        var plannerLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(planner.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(plannerLaunch.Success, plannerLaunch.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "implement"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);
        var actorLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(actor.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actorLaunch.Success, actorLaunch.Error);

        var actorUser = User.Create("cancel-actor", $"cancel-{Guid.NewGuid():N}@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(actorUser);
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, actorUser.Id, MemberRole.Admin));
            var taskForNotes = await _db.Tasks.FirstAsync(t => t.Id == task.Id, TestContext.Current.CancellationToken);
            taskForNotes.SetReviewNotes("notes to clear on cancellation");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actorUserId = actorUser.Id;
        Guid[] activeCommandIds = [];
        Guid commandToRunId = Guid.Empty;
        Guid commandToRunDeviceId = Guid.Empty;
        using (TenantScope.EnterUnscoped())
        {
            var runningCommands = await _db.WorkstationCommands
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && (command.Status == WorkstationCommandStatus.Pending
                        || command.Status == WorkstationCommandStatus.Running))
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.NotEmpty(runningCommands);
            activeCommandIds = runningCommands.Select(command => command.Id).ToArray();
            var commandToRun = runningCommands
                .OrderBy(command => command.CreatedAt)
                .ThenBy(command => command.Id)
                .First();
            commandToRunId = commandToRun.Id;
            commandToRunDeviceId = commandToRun.DeviceId;
            commandToRun.Claim(TimeSpan.FromMinutes(5), "pipeline-cancel-test");
            foreach (var command in runningCommands)
            {
                _db.ApiTokens.Add(ApiToken.Create(
                    "pipeline-harness",
                    "hash-" + Guid.NewGuid().ToString("N"),
                    "bcn_test",
                    projectId,
                    ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite,
                    DateTime.UtcNow.AddMinutes(10),
                    actorUserId,
                    ApiTokenClientKind.Harness,
                    command.DeviceId,
                    command.Id));
            }
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actorContext = new ActorContext(
            ActorType.Human, actorUserId, false, null, null, projectId, null, ApiTokenCapability.None);
        var cancelled = await new CancelPipelineHandler(factory)
            .HandleAsync(new CancelPipelineCommand(new CancelPipelineRequest(task.Id), actorContext), TestContext.Current.CancellationToken);

        Assert.True(cancelled.Success, cancelled.Error);
        Assert.Equal(TaskPipelineStage.Cancelled, cancelled.Value!.Stage);
        Assert.Equal(TaskItemStatus.Todo, cancelled.Value.Status);
        Assert.Equal(SubtaskStatus.Pending, cancelled.Value.Subtasks.Single().Status);
        Assert.All(cancelled.Value.Sessions, session => Assert.Equal(SessionStatus.Closed, session.Status));

        using (TenantScope.EnterUnscoped())
        {
            // Cancellation updates these rows with ExecuteUpdate in a separate DbContext.
            // Avoid reusing the stale instances loaded/claimed above when asserting database state.
            var commands = await _db.WorkstationCommands.AsNoTracking()
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, commands.Count);
            var stillRunning = Assert.Single(commands, command => command.Status == WorkstationCommandStatus.Running);
            Assert.Contains("waiting for the workstation to acknowledge", stillRunning.Error);
            Assert.Single(commands, command => command.Status == WorkstationCommandStatus.Cancelled);

            var stopCommand = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(command => command.Kind == WorkstationCommandKind.CancelRunningCommand,
                    TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Pending, stopCommand.Status);
            Assert.Equal(projectId, stopCommand.ProjectId);
            Assert.Equal(commandToRunDeviceId, stopCommand.DeviceId);
            using (var payload = JsonDocument.Parse(stopCommand.PayloadJson))
            {
                Assert.Equal(commandToRunId, payload.RootElement.GetProperty("targetCommandId").GetGuid());
                Assert.Equal(1, payload.RootElement.GetProperty("generation").GetInt32());
            }

            var harnessTokens = await _db.ApiTokens.AsNoTracking()
                .Where(token => token.ClientKind == ApiTokenClientKind.Harness
                    && token.CommandId != null
                    && activeCommandIds.Contains(token.CommandId.Value))
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(activeCommandIds.Length, harnessTokens.Count);
            Assert.All(harnessTokens, token => Assert.NotNull(token.RevokedAt));

            var history = await _db.ContentVersions.SingleAsync(
                version => version.TargetId == task.Id
                    && version.TargetKind == ContentTargetKind.TaskDescription
                    && version.Revision == 3,
                TestContext.Current.CancellationToken);
            Assert.Equal("Human", history.ChangedByType);
            Assert.Equal(actorUserId.ToString("D"), history.ChangedById);
        }
    }

    [Fact]
    public async Task CancelPlannerSession_DispatchesFirstQueuedActor()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel Planner and continue queue");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);
        var plannerLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(planner.Value!.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(plannerLaunch.Success, plannerLaunch.Error);

        Guid plannerCommandId;
        Guid plannerDeviceId;
        using (TenantScope.EnterUnscoped())
        {
            var plannerCommand = await _db.WorkstationCommands
                .SingleAsync(command => command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.PayloadJson.Contains(planner.Value!.Id.ToString()),
                    TestContext.Current.CancellationToken);
            plannerCommand.Claim(TimeSpan.FromMinutes(5), "cancel-planner-test");
            plannerCommandId = plannerCommand.Id;
            plannerDeviceId = plannerCommand.DeviceId;
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var first = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "first queued item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        var second = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "second queued item"), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);

        // Make the FIFO order deterministic even when both subtasks are created within
        // the same clock tick on a fast CI runner.
        using (TenantScope.EnterUnscoped())
        {
            var firstOrdered = await _db.Subtasks.IgnoreQueryFilters()
                .Where(subtask => subtask.Id == first.Value!.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    subtask => subtask.CreatedAt, DateTime.UtcNow.AddMinutes(-2)),
                    TestContext.Current.CancellationToken);
            var secondOrdered = await _db.Subtasks.IgnoreQueryFilters()
                .Where(subtask => subtask.Id == second.Value!.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    subtask => subtask.CreatedAt, DateTime.UtcNow.AddMinutes(-1)),
                    TestContext.Current.CancellationToken);
            Assert.Equal(1, firstOrdered);
            Assert.Equal(1, secondOrdered);
        }

        var queue = new PipelineActorQueueDispatcher(factory, spawner);
        var cancelled = await new CancelPipelineSessionHandler(factory, pipelineQueue: queue)
            .HandleAsync(new CancelPipelineSessionCommand(
                new CancelPipelineSessionRequest(task.Id, planner.Value!.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(cancelled.Success, cancelled.Error);
        var state = cancelled.Value!;
        var firstId = first.Value!.Id;
        var secondId = second.Value!.Id;
        var plannerId = planner.Value!.Id;
        Assert.Equal(TaskPipelineStage.Executing, state.Stage);
        Assert.Equal(SubtaskStatus.Pending,
            state.Subtasks.Single(subtask => subtask.Id == firstId).Status);
        Assert.Equal(SubtaskStatus.Pending,
            state.Subtasks.Single(subtask => subtask.Id == secondId).Status);
        Assert.Equal(SessionStatus.Closed,
            state.Sessions.Single(session => session.Id == plannerId).Status);
        Assert.DoesNotContain(state.Sessions, session => session.Role == PipelineRole.Actor);

        using (TenantScope.EnterUnscoped())
        {
            var running = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(command => command.Id == plannerCommandId,
                    TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, running.Status);
            var stop = await _db.WorkstationCommands.SingleAsync(
                command => command.Kind == WorkstationCommandKind.CancelRunningCommand,
                TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Pending, stop.Status);
            stop.Claim(TimeSpan.FromMinutes(5), "cancel-planner-control-test");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // The first Actor may start only after the daemon reports that the exact Planner
        // generation has stopped and posts its terminal completion.
        var acknowledged = await new CompleteCommandHandler(factory,
                new PipelineActorQueueDispatcher(factory, spawner))
            .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                plannerCommandId,
                plannerDeviceId,
                Success: false,
                ResultJson: null,
                Error: "The workstation stopped the command after a server cancellation request.",
                Generation: 1,
                Cancelled: true)),
                TestContext.Current.CancellationToken);
        Assert.True(acknowledged.Success, acknowledged.Error);

        using (TenantScope.EnterUnscoped())
        {
            var actor = await _db.PipelineSessions.AsNoTracking()
                .SingleAsync(session => session.TaskId == task.Id
                    && session.Role == PipelineRole.Actor,
                    TestContext.Current.CancellationToken);
            Assert.Equal(firstId, actor.SubtaskId);
            Assert.Equal(SessionStatus.Active, actor.Status);
            var firstSubtask = await _db.Subtasks.AsNoTracking()
                .SingleAsync(subtask => subtask.Id == firstId, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.InProgress, firstSubtask.Status);
        }
    }

    [Fact]
    public async Task CancelRunningPlanner_OnLegacyDaemon_DoesNotQueueUnknownControlEnum()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel on a legacy workstation");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(planner.Value!.Id),
                PipelineTestActor.AdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);

        Guid commandId;
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.SingleAsync(row =>
                row.Kind == WorkstationCommandKind.RunPipelineSession
                && row.PayloadJson.Contains(planner.Value.Id.ToString()),
                TestContext.Current.CancellationToken);
            command.Claim(TimeSpan.FromMinutes(5), "legacy-daemon-test");
            commandId = command.Id;
            deviceId = command.DeviceId;

            var device = await _db.DaemonDevices.SingleAsync(row => row.Id == deviceId,
                TestContext.Current.CancellationToken);
            device.Heartbeat("{}", """{"agentRuntime":"native"}""");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var queue = new PipelineActorQueueDispatcher(factory, spawner);
        var cancelled = await new CancelPipelineSessionHandler(factory, pipelineQueue: queue)
            .HandleAsync(new CancelPipelineSessionCommand(
                new CancelPipelineSessionRequest(task.Id, planner.Value.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(cancelled.Success, cancelled.Error);

        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, command.Status);
            Assert.Contains("does not advertise pipeline stop acknowledgement", command.Error);

            Assert.Equal(0, await _db.WorkstationCommands.AsNoTracking().CountAsync(
                row => row.Kind == WorkstationCommandKind.CancelRunningCommand,
                TestContext.Current.CancellationToken));
            Assert.Equal(0, await _db.PipelineSessions.AsNoTracking().CountAsync(
                row => row.TaskId == task.Id && row.Role == PipelineRole.Actor,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task CancelReviewCheckCommands_CancelsPendingButKeepsRunningUntilCompletion()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel review check lifecycle");
        Guid deviceId;
        Guid userId;
        var pendingRun = ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid());
        var runningRun = ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid());
        Guid pendingCommandId;
        Guid runningCommandId;

        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            deviceId = runtime.DeviceId;
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == deviceId, TestContext.Current.CancellationToken);
            userId = device.UserId;

            var pendingCommand = WorkstationCommand.Create(
                deviceId,
                WorkstationCommandKind.RunReviewCheck,
                JsonSerializer.Serialize(new { reviewRunId = pendingRun.Id, taskId = task.Id }),
                projectId,
                userId);
            var runningCommand = WorkstationCommand.Create(
                deviceId,
                WorkstationCommandKind.RunReviewCheck,
                JsonSerializer.Serialize(new { reviewRunId = runningRun.Id, taskId = task.Id }),
                projectId,
                userId);
            runningCommand.Claim(TimeSpan.FromMinutes(5), "review-check-cancel-test");
            pendingCommandId = pendingCommand.Id;
            runningCommandId = runningCommand.Id;

            _db.ReviewRuns.AddRange(pendingRun, runningRun);
            _db.WorkstationCommands.AddRange(pendingCommand, runningCommand);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var changed = await PipelineSupport.CancelReviewCheckCommandsAsync(
            _db, projectId, task.Id, TestContext.Current.CancellationToken);

        Assert.Equal(2, changed);
        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var pendingCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == pendingCommandId, TestContext.Current.CancellationToken);
            var runningCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == runningCommandId, TestContext.Current.CancellationToken);
            var storedPendingRun = await _db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == pendingRun.Id, TestContext.Current.CancellationToken);
            var storedRunningRun = await _db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == runningRun.Id, TestContext.Current.CancellationToken);

            Assert.Equal(WorkstationCommandStatus.Cancelled, pendingCommand.Status);
            Assert.Equal(ReviewRunStatus.Failed, storedPendingRun.Status);
            Assert.NotNull(storedPendingRun.CompletedAt);

            Assert.Equal(WorkstationCommandStatus.Running, runningCommand.Status);
            Assert.NotNull(runningCommand.LeaseExpiresAt);
            Assert.Contains("does not support stop acknowledgement", runningCommand.Error);
            Assert.Equal(ReviewRunStatus.Started, storedRunningRun.Status);
            Assert.Null(storedRunningRun.CompletedAt);
        }
    }

    [Fact]
    public async Task CancelReviewCheckCommands_PreservesOrphanedRunningCommandUntilRecovery()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel orphaned review check");
        Guid commandId;

        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var command = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunReviewCheck,
                JsonSerializer.Serialize(new
                {
                    reviewRunId = Guid.NewGuid(),
                    taskId = task.Id
                }),
                projectId,
                device.UserId);
            command.Claim(TimeSpan.FromMinutes(5), "orphaned-review-check-cancel-test");
            commandId = command.Id;
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var changed = await PipelineSupport.CancelReviewCheckCommandsAsync(
            _db, projectId, task.Id, TestContext.Current.CancellationToken);

        Assert.Equal(1, changed);
        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, command.Status);
            Assert.NotNull(command.LeaseExpiresAt);
            Assert.Contains("does not support stop acknowledgement", command.Error);
            Assert.False(await _db.ReviewRuns.IgnoreQueryFilters().AnyAsync(
                row => row.TaskId == task.Id,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task RestartPipeline_IsBlockedWhileReviewCheckStillRuns()
    {
        var (projectId, task) = await SeedTaskAsync("Block restart while a review check runs");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        Guid reviewRunId;
        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var reviewRun = ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid());
            var command = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunReviewCheck,
                JsonSerializer.Serialize(new { reviewRunId = reviewRun.Id, taskId = task.Id }),
                projectId,
                device.UserId);
            command.Claim(TimeSpan.FromMinutes(5), "restart-review-check-test");
            reviewRunId = reviewRun.Id;
            commandId = command.Id;
            _db.ReviewRuns.Add(reviewRun);
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var restarted = await new RestartPipelineHandler(factory)
            .HandleAsync(new RestartPipelineCommand(
                new RestartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(restarted.Success);
        Assert.Equal(ErrorKind.Conflict, restarted.Kind);
        Assert.Contains("A review check is still running", restarted.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var storedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == task.Id, TestContext.Current.CancellationToken);
            var storedRun = await _db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == reviewRunId, TestContext.Current.CancellationToken);
            var storedCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);

            Assert.Equal(TaskPipelineStage.Planning, storedTask.PipelineStage);
            Assert.Equal(ReviewRunStatus.Started, storedRun.Status);
            Assert.Equal(WorkstationCommandStatus.Running, storedCommand.Status);
        }
    }

    [Fact]
    public async Task DeleteTask_IsBlockedWhileReviewCheckStillRuns()
    {
        var (projectId, task) = await SeedTaskAsync("Block delete while a review check runs");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        Guid reviewRunId;
        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var reviewRun = ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid());
            var command = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunReviewCheck,
                JsonSerializer.Serialize(new { reviewRunId = reviewRun.Id, taskId = task.Id }),
                projectId,
                device.UserId);
            command.Claim(TimeSpan.FromMinutes(5), "delete-review-check-test");
            reviewRunId = reviewRun.Id;
            commandId = command.Id;
            _db.ReviewRuns.Add(reviewRun);
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var deleted = await new DeleteTaskHandler(factory)
            .HandleAsync(new DeleteTaskCommand(
                new DeleteTaskRequest(task.Id), PipelineTestActor.HumanAdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("A review check is still running", deleted.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.True(await _db.Tasks.IgnoreQueryFilters().AnyAsync(
                row => row.Id == task.Id, TestContext.Current.CancellationToken));
            var storedRun = await _db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == reviewRunId, TestContext.Current.CancellationToken);
            var storedCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            Assert.Equal(ReviewRunStatus.Started, storedRun.Status);
            Assert.Equal(WorkstationCommandStatus.Running, storedCommand.Status);
        }
    }

    [Fact]
    public async Task DeleteTask_IsBlockedWhileBoundInteractiveChatIsStreaming()
    {
        var (projectId, task) = await SeedTaskAsync("Block delete while task-bound chat is running");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        using (TenantScope.EnterUnscoped())
        {
            var chat = ChatSession.Create(projectId, Guid.NewGuid(), "Active task chat", @"C:\\work", task.Id);
            chat.SetExternalSessionId("oc_active_task_chat");
            chat.SetStreaming();
            _db.ChatSessions.Add(chat);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var deleted = await new DeleteTaskHandler(factory)
            .HandleAsync(new DeleteTaskCommand(
                new DeleteTaskRequest(task.Id), PipelineTestActor.HumanAdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("interactive chat bound to this task is still running", deleted.Error, StringComparison.OrdinalIgnoreCase);
        using (TenantScope.EnterUnscoped())
        {
            Assert.True(await _db.Tasks.IgnoreQueryFilters().AnyAsync(
                row => row.Id == task.Id, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task DeleteTask_IsBlockedWhilePipelineAgentCommandAwaitsStopAcknowledgement()
    {
        var (projectId, task) = await SeedTaskAsync("Block delete while Pipeline agent is running");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(planner.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.SingleAsync(row =>
                row.ProjectId == projectId
                && row.Kind == WorkstationCommandKind.RunPipelineSession
                && row.PayloadJson.Contains(planner.Value.Id.ToString()),
                TestContext.Current.CancellationToken);
            command.Claim(TimeSpan.FromMinutes(5), "delete-running-pipeline-test");
            commandId = command.Id;
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var deleted = await new DeleteTaskHandler(factory)
            .HandleAsync(new DeleteTaskCommand(
                new DeleteTaskRequest(task.Id), PipelineTestActor.HumanAdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(deleted.Success);
        Assert.Equal(ErrorKind.Conflict, deleted.Kind);
        Assert.Contains("A Pipeline agent command is still running", deleted.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.True(await _db.Tasks.IgnoreQueryFilters().AnyAsync(
                row => row.Id == task.Id, TestContext.Current.CancellationToken));
            var storedCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            var storedSession = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == planner.Value.Id, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, storedCommand.Status);
            Assert.Equal(SessionStatus.Active, storedSession.Status);
        }
    }

    [Fact]
    public async Task LaunchSession_IsBlockedWhileAnotherPipelineCommandStillRuns()
    {
        var (projectId, task) = await SeedTaskAsync("Block manual launch while prior Pipeline command runs");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(
                new CreateSubtaskRequest(task.Id, "first Actor after Planner"),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);

        Guid plannerCommandId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var plannerCommand = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunPipelineSession,
                JsonSerializer.Serialize(new { sessionId = planner.Value!.Id }),
                projectId,
                device.UserId);
            plannerCommand.Claim(TimeSpan.FromMinutes(5), "manual-launch-stop-guard-test");
            plannerCommandId = plannerCommand.Id;
            _db.WorkstationCommands.Add(plannerCommand);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var cancelled = await new CancelPipelineSessionHandler(factory)
            .HandleAsync(new CancelPipelineSessionCommand(
                new CancelPipelineSessionRequest(task.Id, planner.Value!.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(cancelled.Success, cancelled.Error);

        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtask.Value!.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(actor.Value!.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.False(launched.Success);
        Assert.Equal(ErrorKind.Conflict, launched.Kind);
        Assert.Contains("A previous Pipeline workstation command is still running", launched.Error);

        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == plannerCommandId, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, command.Status);
            Assert.Equal(1, await _db.WorkstationCommands.IgnoreQueryFilters().CountAsync(row =>
                row.ProjectId == projectId && row.Kind == WorkstationCommandKind.RunPipelineSession,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task RestartPipeline_IsBlockedWhilePipelineSessionCommandStillRuns()
    {
        var (projectId, task) = await SeedTaskAsync("Block restart while an agent command runs");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var command = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunPipelineSession,
                JsonSerializer.Serialize(new { sessionId = planner.Value!.Id }),
                projectId,
                device.UserId);
            command.Claim(TimeSpan.FromMinutes(5), "restart-pipeline-command-test");
            commandId = command.Id;
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var restarted = await new RestartPipelineHandler(factory)
            .HandleAsync(new RestartPipelineCommand(
                new RestartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(restarted.Success);
        Assert.Equal(ErrorKind.Conflict, restarted.Kind);
        Assert.Contains("A Pipeline agent command is still running", restarted.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var storedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == task.Id, TestContext.Current.CancellationToken);
            var storedCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            Assert.Equal(TaskPipelineStage.Planning, storedTask.PipelineStage);
            Assert.Equal(WorkstationCommandStatus.Running, storedCommand.Status);
        }
    }

    [Fact]
    public async Task RetryPipelineSession_IsBlockedWhilePreviousCommandStillRuns()
    {
        var (projectId, task) = await SeedTaskAsync("Block retry while previous command runs");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            var session = await _db.PipelineSessions.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == planner.Value!.Id, TestContext.Current.CancellationToken);
            session.Close();
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var command = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunPipelineSession,
                JsonSerializer.Serialize(new { sessionId = planner.Value!.Id }),
                projectId,
                device.UserId);
            command.Claim(TimeSpan.FromMinutes(5), "retry-pipeline-command-test");
            commandId = command.Id;
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var retried = await new RetryPipelineSessionHandler(factory, new FakeSpawner())
            .HandleAsync(new RetryPipelineSessionCommand(
                new RetryPipelineSessionRequest(planner.Value!.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(retried.Success);
        Assert.Equal(ErrorKind.Conflict, retried.Kind);
        Assert.Contains("A previous Pipeline workstation command is still running", retried.Error);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            Assert.Equal(1, await _db.PipelineSessions.IgnoreQueryFilters().CountAsync(
                row => row.TaskId == task.Id, TestContext.Current.CancellationToken));
            var storedCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, storedCommand.Status);
        }
    }

    [Fact]
    public async Task RestartPipeline_IsBlockedByOrphanedRunningReviewCheck()
    {
        var (projectId, task) = await SeedTaskAsync("Block restart for orphaned review check");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        Guid orphanedReviewRunId = Guid.NewGuid();
        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            var runtime = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == projectId, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == runtime.DeviceId, TestContext.Current.CancellationToken);
            var command = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunReviewCheck,
                JsonSerializer.Serialize(new
                {
                    reviewRunId = orphanedReviewRunId,
                    taskId = task.Id
                }),
                projectId,
                device.UserId);
            command.Claim(TimeSpan.FromMinutes(5), "orphaned-review-check-test");
            commandId = command.Id;
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Simulate a ReviewRun removed by an older implementation while its workstation
        // process was still running. The command payload remains bound to the task.
        var restarted = await new RestartPipelineHandler(factory)
            .HandleAsync(new RestartPipelineCommand(
                new RestartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(restarted.Success);
        Assert.Equal(ErrorKind.Conflict, restarted.Kind);
        Assert.Contains("A review check is still running", restarted.Error);

        using (TenantScope.EnterUnscoped())
        {
            var storedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == task.Id, TestContext.Current.CancellationToken);
            var storedCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == commandId, TestContext.Current.CancellationToken);
            Assert.Equal(TaskPipelineStage.Planning, storedTask.PipelineStage);
            Assert.Equal(WorkstationCommandStatus.Running, storedCommand.Status);
            Assert.False(await _db.ReviewRuns.IgnoreQueryFilters().AnyAsync(
                row => row.Id == orphanedReviewRunId,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task CancelSubtask_ReturnsActorWorkToPending_AndCancelsItsCommand()
    {
        var (projectId, task) = await SeedTaskAsync("Cancel subtask");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "implement"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);
        var launch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(actor.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(launch.Success, launch.Error);

        var cancellationUser = User.Create(
            "cancel-subtask-actor", $"cancel-subtask-{Guid.NewGuid():N}@beacon.local", "hash");
        Guid commandId;
        Guid tokenId;
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(cancellationUser);
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, cancellationUser.Id, MemberRole.Admin));
            var command = await _db.WorkstationCommands.SingleAsync(
                row => row.ProjectId == projectId && row.Kind == WorkstationCommandKind.RunPipelineSession,
                TestContext.Current.CancellationToken);
            command.Claim(TimeSpan.FromMinutes(5), "cancel-subtask-test");
            commandId = command.Id;
            var token = ApiToken.Create(
                "pipeline-harness",
                "hash-" + Guid.NewGuid().ToString("N"),
                "bcn_subtask_test",
                projectId,
                ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite,
                DateTime.UtcNow.AddMinutes(10),
                cancellationUser.Id,
                ApiTokenClientKind.Harness,
                command.DeviceId,
                command.Id);
            tokenId = token.Id;
            _db.ApiTokens.Add(token);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actorContext = new ActorContext(
            ActorType.Human, cancellationUser.Id, false, null, null, projectId, null, ApiTokenCapability.None);
        var cancelled = await new CancelSubtaskHandler(factory)
            .HandleAsync(new CancelSubtaskCommand(new CancelSubtaskRequest(task.Id, subtask.Value.Id), actorContext),
                TestContext.Current.CancellationToken);

        Assert.True(cancelled.Success, cancelled.Error);
        Assert.Equal(SubtaskStatus.Pending, cancelled.Value!.Subtasks.Single().Status);
        Assert.Equal(SessionStatus.Closed, cancelled.Value.Sessions.Single(s => s.Id == actor.Value.Id).Status);
        using (TenantScope.EnterUnscoped())
        {
            var command = await _db.WorkstationCommands.AsNoTracking().SingleAsync(
                row => row.Id == commandId,
                TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, command.Status);

            var stopCommand = await _db.WorkstationCommands.AsNoTracking().SingleAsync(
                row => row.Kind == WorkstationCommandKind.CancelRunningCommand,
                TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Pending, stopCommand.Status);
            using (var payload = JsonDocument.Parse(stopCommand.PayloadJson))
            {
                Assert.Equal(commandId, payload.RootElement.GetProperty("targetCommandId").GetGuid());
                Assert.Equal(1, payload.RootElement.GetProperty("generation").GetInt32());
            }

            var token = await _db.ApiTokens.AsNoTracking().SingleAsync(
                row => row.Id == tokenId,
                TestContext.Current.CancellationToken);
            Assert.NotNull(token.RevokedAt);
        }
    }


    [Fact]
    public async Task RestartPipeline_RejectsClosedTaskAndPreservesImmutableRemoteLandingProof()
    {
        var (projectId, task) = await SeedTaskAsync("Already delivered task");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        Guid proofId;
        using (TenantScope.EnterUnscoped())
        {
            var storedTask = await _db.Tasks.SingleAsync(
                item => item.Id == task.Id, TestContext.Current.CancellationToken);
            storedTask.StartPipeline();
            storedTask.EnterExecuting();
            storedTask.EnterReview();
            storedTask.SetApproved();
            storedTask.ClosePipeline("Verified GitHub merge was recorded.");

            var proof = RemoteLandingProof.Create(
                projectId,
                task.Id,
                Guid.NewGuid(),
                Guid.NewGuid(),
                "owner/repository",
                42,
                "https://github.com/owner/repository/pull/42",
                $"beacon/task/{task.Id:N}",
                "main",
                new string('a', 40),
                new string('b', 40),
                new string('c', 40),
                DateTime.UtcNow.AddMinutes(-2),
                DateTime.UtcNow.AddMinutes(-1));
            proofId = proof.Id;
            _db.RemoteLandingProofs.Add(proof);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var restarted = await new RestartPipelineHandler(factory)
            .HandleAsync(
                new RestartPipelineCommand(
                    new RestartPipelineRequest(task.Id),
                    PipelineTestActor.HumanAdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(restarted.Success);
        Assert.Equal(ErrorKind.Conflict, restarted.Kind);

        using (TenantScope.EnterUnscoped())
        {
            var preservedTask = await _db.Tasks.AsNoTracking().SingleAsync(
                item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(TaskItemStatus.Done, preservedTask.Status);
            Assert.Equal(TaskPipelineStage.Closed, preservedTask.PipelineStage);
            Assert.NotNull(preservedTask.CompletedAt);

            var proof = await _db.RemoteLandingProofs.AsNoTracking().SingleAsync(
                item => item.Id == proofId, TestContext.Current.CancellationToken);
            Assert.Equal(task.Id, proof.TaskId);
            Assert.Equal(42, proof.PullRequestNumber);
            Assert.Equal(new string('b', 40), proof.MergeCommitSha);
        }
    }

    [Fact]
    public async Task RestartPipeline_RejectsExistingDeliveryProofEvenWhenMutableTaskStateIsNotClosed()
    {
        var (projectId, task) = await SeedTaskAsync("Inconsistent delivery state");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        using (TenantScope.EnterUnscoped())
        {
            var storedTask = await _db.Tasks.SingleAsync(
                item => item.Id == task.Id, TestContext.Current.CancellationToken);
            storedTask.StartPipeline();

            _db.RemoteLandingProofs.Add(RemoteLandingProof.Create(
                projectId,
                task.Id,
                Guid.NewGuid(),
                Guid.NewGuid(),
                "owner/repository",
                43,
                "https://github.com/owner/repository/pull/43",
                $"beacon/task/{task.Id:N}",
                "main",
                new string('d', 40),
                new string('e', 40),
                new string('f', 40),
                DateTime.UtcNow.AddMinutes(-2),
                DateTime.UtcNow.AddMinutes(-1)));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var restarted = await new RestartPipelineHandler(factory)
            .HandleAsync(
                new RestartPipelineCommand(
                    new RestartPipelineRequest(task.Id),
                    PipelineTestActor.HumanAdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(restarted.Success);
        Assert.Equal(ErrorKind.Conflict, restarted.Kind);
        using (TenantScope.EnterUnscoped())
        {
            var preservedTask = await _db.Tasks.AsNoTracking().SingleAsync(
                item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(TaskItemStatus.InProgress, preservedTask.Status);
            Assert.Equal(TaskPipelineStage.Planning, preservedTask.PipelineStage);
            Assert.Null(preservedTask.CompletedAt);
            Assert.Single(await _db.RemoteLandingProofs.AsNoTracking()
                .Where(proof => proof.ProjectId == projectId && proof.TaskId == task.Id)
                .ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task RestartPipeline_RemovesSubtasksAndReviewResults_ButKeepsClosedSessionHistory()
    {
        var (projectId, task) = await SeedTaskAsync("Restart pipeline");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "old plan"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        using (TenantScope.EnterUnscoped())
        {
            _db.ReviewVerdicts.Add(ReviewVerdict.Create(task.Id, projectId, ReviewVerdictKind.Approve, "old approval"));
            _db.ReviewRuns.Add(ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid()));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actorUser = User.Create("restart-actor", $"restart-{Guid.NewGuid():N}@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(actorUser);
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, actorUser.Id, MemberRole.Admin));
            var taskForNotes = await _db.Tasks.FirstAsync(t => t.Id == task.Id, TestContext.Current.CancellationToken);
            taskForNotes.SetReviewNotes("notes to clear on restart");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var actorUserId = actorUser.Id;
        var actorContext = new ActorContext(
            ActorType.Human, actorUserId, false, null, null, projectId, null, ApiTokenCapability.None);
        var restarted = await new RestartPipelineHandler(factory)
            .HandleAsync(new RestartPipelineCommand(new RestartPipelineRequest(task.Id), actorContext), TestContext.Current.CancellationToken);

        Assert.True(restarted.Success, restarted.Error);
        Assert.Null(restarted.Value!.Stage);
        Assert.Equal(TaskItemStatus.Todo, restarted.Value.Status);
        Assert.Empty(restarted.Value.Subtasks);
        Assert.Empty(restarted.Value.Verdicts);
        Assert.Single(restarted.Value.Sessions);
        Assert.Equal(SessionStatus.Closed, restarted.Value.Sessions.Single().Status);
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(0, await _db.ReviewRuns.CountAsync(r => r.TaskId == task.Id, TestContext.Current.CancellationToken));
            Assert.Equal(0, await _db.Subtasks.CountAsync(s => s.TaskId == task.Id, TestContext.Current.CancellationToken));
            Assert.Equal(0, await _db.ReviewVerdicts.CountAsync(v => v.TaskId == task.Id, TestContext.Current.CancellationToken));
            var history = await _db.ContentVersions.SingleAsync(
                version => version.TargetId == task.Id
                    && version.TargetKind == ContentTargetKind.TaskDescription
                    && version.Revision == 3,
                TestContext.Current.CancellationToken);
            Assert.Equal("Human", history.ChangedByType);
            Assert.Equal(actorUserId.ToString("D"), history.ChangedById);
        }
    }

    [Fact]
    public async Task DeleteTask_RemovesTaskEvenWhenPipelineWasNotClosed_AndCancelsAgentWork()
    {
        var (projectId, task) = await SeedTaskAsync("Delete active task");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);
        using (TenantScope.EnterUnscoped())
        {
            _db.TaskSteps.Add(TaskStep.Create(task.Id, projectId, "Remove with task", 0));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);
        var launch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(planner.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(launch.Success, launch.Error);

        var deleted = await new DeleteTaskHandler(factory)
            .HandleAsync(new DeleteTaskCommand(new DeleteTaskRequest(task.Id), PipelineTestActor.HumanAdminFor(projectId)), TestContext.Current.CancellationToken);

        Assert.True(deleted.Success, deleted.Error);
        using (TenantScope.EnterUnscoped())
        {
            Assert.False(await _db.Tasks.AnyAsync(t => t.Id == task.Id, TestContext.Current.CancellationToken));
            Assert.False(await _db.TaskSteps.AnyAsync(step => step.TaskId == task.Id, TestContext.Current.CancellationToken));
            var command = await _db.WorkstationCommands.AsNoTracking().SingleAsync(
                row => row.Kind == WorkstationCommandKind.RunPipelineSession,
                TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Cancelled, command.Status);
            Assert.Equal(0, await _db.WorkstationCommands.AsNoTracking().CountAsync(
                row => row.Kind == WorkstationCommandKind.CancelRunningCommand,
                TestContext.Current.CancellationToken));
        }
    }
}
