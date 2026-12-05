namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Tasks;
using Application.Devices;
using Application.Security;
using Domain.Entities.Devices;
using Domain.Entities.Tasks;
using Domain.Entities.Identity;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task StartPipeline_RequiresExplicitSelectionWhenMultipleNativeWorkstationsAreOnline()
    {
        var (projectId, task) = await SeedTaskAsync("Task requires explicit workstation");
        var firstDeviceId = await GetAttachedRuntimeDeviceIdAsync(projectId);
        var secondDevice = await AddNativeWorkstationAsync(projectId, "Second explicit workstation");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var preflight = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(preflight.Success, preflight.Error);
        Assert.False(preflight.Value!.CanStart);
        Assert.Equal("PipelineWorkstationSelectionRequired",
            preflight.Value.Preflight!.PipelineWorkstationBlockedReason);
        Assert.Equal(
            new[] { firstDeviceId, secondDevice.Id }.OrderBy(id => id),
            preflight.Value.Preflight.AvailableWorkstations!.Select(device => device.Id).OrderBy(id => id));
        Assert.False(preflight.Value.Preflight.PipelineWorkstationPinned);

        var selectedPreflight = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(
                new GetPipelineRequest(task.Id, secondDevice.Id),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(selectedPreflight.Success, selectedPreflight.Error);
        Assert.True(selectedPreflight.Value!.CanStart);
        Assert.Equal(secondDevice.Id, selectedPreflight.Value.Preflight!.PipelineDeviceId);
        Assert.False(selectedPreflight.Value.Preflight.PipelineWorkstationPinned);
        Assert.Equal(2, selectedPreflight.Value.Preflight.AvailableWorkstations!.Count);
        Assert.Equal(secondDevice.Id, selectedPreflight.Value.Preflight.AvailableWorkstations
            .Single(option => option.Id == secondDevice.Id).Id);
        using (TenantScope.EnterUnscoped())
        {
            var notYetPinned = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Null(notYetPinned.PipelineDeviceId);
        }

        var handler = new StartPipelineHandler(factory, new FakeSpawner());
        var withoutSelection = await handler.HandleAsync(
            new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.False(withoutSelection.Success);
        Assert.Contains("Multiple online native workstations", withoutSelection.Error, StringComparison.OrdinalIgnoreCase);
        using (TenantScope.EnterUnscoped())
        {
            var unchanged = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Null(unchanged.PipelineDeviceId);
            Assert.Null(unchanged.PipelineStage);
            Assert.Empty(await _db.PipelineSessions.IgnoreQueryFilters()
                .Where(session => session.TaskId == task.Id)
                .ToListAsync(TestContext.Current.CancellationToken));
        }

        var selected = await handler.HandleAsync(
            new StartPipelineCommand(
                new StartPipelineRequest(task.Id, secondDevice.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.True(selected.Success, selected.Error);
        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(secondDevice.Id, persisted.PipelineDeviceId);
            Assert.NotEqual(firstDeviceId, persisted.PipelineDeviceId);
        }

        var pinnedPreflight = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(pinnedPreflight.Success, pinnedPreflight.Error);
        Assert.True(pinnedPreflight.Value!.Preflight!.PipelineWorkstationPinned);
        Assert.Equal(secondDevice.Id, pinnedPreflight.Value.Preflight.PipelineDeviceId);
        Assert.Empty(pinnedPreflight.Value.Preflight.AvailableWorkstations!);

        var wrongWorkstationLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(
                    new LaunchSessionRequest(selected.Value!.Id, firstDeviceId),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.False(wrongWorkstationLaunch.Success);
        Assert.Contains("already bound", wrongWorkstationLaunch.Error, StringComparison.OrdinalIgnoreCase);

        var correctWorkstationLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(
                    new LaunchSessionRequest(selected.Value.Id, secondDevice.Id),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(correctWorkstationLaunch.Success, correctWorkstationLaunch.Error);
    }

    [Fact]
    public async Task StartReviewAutoLaunch_RequiresSelectionBeforeChangingStageOrCreatingSession()
    {
        var (projectId, task) = await SeedTaskAsync("Review requires explicit workstation");
        await AddNativeWorkstationAsync(projectId, "Second review workstation");
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            persistedTask.StartPipeline();
            persistedTask.EnterExecuting();

            var completedSubtask = Subtask.Create("Finished actor work", task.Id, projectId);
            completedSubtask.Start();
            completedSubtask.ReportResult("diff/review", "Actor work is ready for review.");
            _db.Subtasks.Add(completedSubtask);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var result = await new StartReviewHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartReviewCommand(
                    new StartReviewRequest(task.Id, AutoLaunch: true),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Multiple online native workstations", result.Error, StringComparison.OrdinalIgnoreCase);
        using (TenantScope.EnterUnscoped())
        {
            var unchanged = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(TaskPipelineStage.Executing, unchanged.PipelineStage);
            Assert.Null(unchanged.PipelineDeviceId);
            Assert.Empty(await _db.PipelineSessions.IgnoreQueryFilters()
                .Where(session => session.TaskId == task.Id && session.Role == PipelineRole.Review)
                .ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task StartReviewAutoLaunch_RequiresSelectionBeforeChangingStageOrCreatingSession()
    {
        var (projectId, task) = await SeedTaskAsync("Review requires explicit workstation");
        await AddNativeWorkstationAsync(projectId, "Second review workstation");
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            persistedTask.StartPipeline();
            persistedTask.EnterExecuting();

            var completedSubtask = Subtask.Create("Finished actor work", task.Id, projectId);
            completedSubtask.Start();
            completedSubtask.ReportResult("diff/review", "Actor work is ready for review.");
            _db.Subtasks.Add(completedSubtask);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var result = await new StartReviewHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartReviewCommand(
                    new StartReviewRequest(task.Id, AutoLaunch: true),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Multiple online native workstations", result.Error, StringComparison.OrdinalIgnoreCase);
        using (TenantScope.EnterUnscoped())
        {
            var unchanged = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(TaskPipelineStage.Executing, unchanged.PipelineStage);
            Assert.Null(unchanged.PipelineDeviceId);
            Assert.Empty(await _db.PipelineSessions.IgnoreQueryFilters()
                .Where(session => session.TaskId == task.Id && session.Role == PipelineRole.Review)
                .ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task LaunchSession_RequiresExplicitSelectionForUnpinnedLegacyTaskWithMultipleWorkstations()
    {
        var (projectId, task) = await SeedTaskAsync("Unpinned legacy pipeline");
        await SetPipelineStageForLaunchAsync(task.Id, TaskPipelineStage.Planning);
        Guid firstDeviceId;
        Guid plannerBackendId;
        using (TenantScope.EnterUnscoped())
        {
            firstDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            plannerBackendId = await _db.RoleBindings.IgnoreQueryFilters()
                .Where(binding => binding.ProjectId == projectId && binding.Role == PipelineRole.Planner)
                .Select(binding => binding.ModelBackendId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }

        var selectedDevice = await AddNativeWorkstationAsync(projectId, "Selected legacy workstation");
        var session = PipelineSession.Create(
            task.Id,
            projectId,
            PipelineRole.Planner,
            "Legacy Planner awaiting an explicit workstation",
            modelBackendId: plannerBackendId);
        using (TenantScope.EnterUnscoped())
        {
            _db.PipelineSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var handler = new LaunchSessionHandler(factory);
        var missingSelection = await handler.HandleAsync(
            new LaunchSessionCommand(
                new LaunchSessionRequest(session.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.False(missingSelection.Success);
        Assert.Contains("Multiple online native workstations", missingSelection.Error, StringComparison.OrdinalIgnoreCase);

        var selected = await handler.HandleAsync(
            new LaunchSessionCommand(
                new LaunchSessionRequest(session.Id, selectedDevice.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.True(selected.Success, selected.Error);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(selectedDevice.Id, persistedTask.PipelineDeviceId);
            Assert.NotEqual(firstDeviceId, persistedTask.PipelineDeviceId);

            var command = await _db.WorkstationCommands.IgnoreQueryFilters()
                .SingleAsync(item => item.ProjectId == projectId
                    && item.Kind == WorkstationCommandKind.RunPipelineSession
                    && item.Status == WorkstationCommandStatus.Pending,
                    TestContext.Current.CancellationToken);
            Assert.Equal(selectedDevice.Id, command.DeviceId);
        }
    }

    private async Task<Guid> GetAttachedRuntimeDeviceIdAsync(Guid projectId)
    {
        using (TenantScope.EnterUnscoped())
        {
            return await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task StartPipeline_PinsTaskAndLaterLaunchIgnoresNewerWorkstation()
    {
        var (projectId, task) = await SeedTaskAsync("Pinned task workspace");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(planner.Success, planner.Error);

        Guid originalDeviceId;
        using (TenantScope.EnterUnscoped())
        {
            originalDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(originalDeviceId, persistedTask.PipelineDeviceId);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
        var newerDevice = await AddNativeWorkstationAsync(projectId, "Newer workstation");

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(planner.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(launched.Success, launched.Error);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(originalDeviceId, persistedTask.PipelineDeviceId);
            Assert.NotEqual(originalDeviceId, newerDevice.Id);

            var runCommand = await _db.WorkstationCommands.IgnoreQueryFilters()
                .SingleAsync(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.Status == WorkstationCommandStatus.Pending,
                    TestContext.Current.CancellationToken);
            Assert.Equal(originalDeviceId, runCommand.DeviceId);
        }
    }

    [Fact]
    public async Task LaunchSession_InfersSingleLegacyWorkstationInsteadOfSelectingLatestHeartbeat()
    {
        var (projectId, task) = await SeedTaskAsync("Legacy task workspace");
        await SetPipelineStageForLaunchAsync(task.Id, TaskPipelineStage.Planning);
        Guid historicalDeviceId;
        Guid plannerBackendId;
        using (TenantScope.EnterUnscoped())
        {
            historicalDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            plannerBackendId = await _db.RoleBindings.IgnoreQueryFilters()
                .Where(binding => binding.ProjectId == projectId && binding.Role == PipelineRole.Planner)
                .Select(binding => binding.ModelBackendId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
        var newerDevice = await AddNativeWorkstationAsync(projectId, "Newer legacy workstation");
        var priorRun = WorkstationCommand.Create(
            historicalDeviceId,
            WorkstationCommandKind.RunPipelineSession,
            JsonSerializer.Serialize(new { projectId, taskId = task.Id }),
            projectId);
        priorRun.Claim(TimeSpan.FromMinutes(5));
        var session = PipelineSession.Create(
            task.Id,
            projectId,
            PipelineRole.Planner,
            "Legacy Planner prompt",
            modelBackendId: plannerBackendId);

        using (TenantScope.EnterUnscoped())
        {
            _db.WorkstationCommands.Add(priorRun);
            _db.PipelineSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(session.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(launched.Success, launched.Error);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(historicalDeviceId, persistedTask.PipelineDeviceId);
            Assert.NotEqual(historicalDeviceId, newerDevice.Id);

            var newlyQueued = await _db.WorkstationCommands.IgnoreQueryFilters()
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.Status == WorkstationCommandStatus.Pending)
                .SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(historicalDeviceId, newlyQueued.DeviceId);
        }
    }

    [Fact]
    public async Task LaunchSession_IgnoresCommandRejectedBeforeWorkstationClaimWhenInferringLegacyPin()
    {
        var (projectId, task) = await SeedTaskAsync("Legacy task with pre-claim failure");
        await SetPipelineStageForLaunchAsync(task.Id, TaskPipelineStage.Planning);
        Guid originalDeviceId;
        Guid plannerBackendId;
        using (TenantScope.EnterUnscoped())
        {
            originalDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            plannerBackendId = await _db.RoleBindings.IgnoreQueryFilters()
                .Where(binding => binding.ProjectId == projectId && binding.Role == PipelineRole.Planner)
                .Select(binding => binding.ModelBackendId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
        var currentNativeDevice = await AddNativeWorkstationAsync(projectId, "Current native workstation");
        var rejectedBeforeClaim = WorkstationCommand.Create(
            originalDeviceId,
            WorkstationCommandKind.RunPipelineSession,
            JsonSerializer.Serialize(new { projectId, taskId = task.Id }),
            projectId);
        rejectedBeforeClaim.Fail(CommandSandbox.RuntimeRequired);
        var session = PipelineSession.Create(
            task.Id,
            projectId,
            PipelineRole.Planner,
            "Legacy Planner after pre-claim rejection",
            modelBackendId: plannerBackendId);

        using (TenantScope.EnterUnscoped())
        {
            _db.WorkstationCommands.Add(rejectedBeforeClaim);
            _db.PipelineSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(session.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(launched.Success, launched.Error);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(currentNativeDevice.Id, persistedTask.PipelineDeviceId);
            Assert.NotEqual(originalDeviceId, persistedTask.PipelineDeviceId);

            var queued = await _db.WorkstationCommands.IgnoreQueryFilters()
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.Status == WorkstationCommandStatus.Pending)
                .SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(currentNativeDevice.Id, queued.DeviceId);
        }
    }

    [Fact]
    public async Task LaunchSession_RejectsLegacyTaskWithRunsOnMultipleWorkstations()
    {
        var (projectId, task) = await SeedTaskAsync("Ambiguous legacy task workspace");
        await SetPipelineStageForLaunchAsync(task.Id, TaskPipelineStage.Planning);
        Guid firstDeviceId;
        Guid plannerBackendId;
        using (TenantScope.EnterUnscoped())
        {
            firstDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            plannerBackendId = await _db.RoleBindings.IgnoreQueryFilters()
                .Where(binding => binding.ProjectId == projectId && binding.Role == PipelineRole.Planner)
                .Select(binding => binding.ModelBackendId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }

        var secondDevice = await AddNativeWorkstationAsync(projectId, "Second historical workstation");
        var firstRun = WorkstationCommand.Create(
            firstDeviceId,
            WorkstationCommandKind.RunPipelineSession,
            JsonSerializer.Serialize(new { projectId, taskId = task.Id }),
            projectId);
        firstRun.Claim(TimeSpan.FromMinutes(5));
        var secondRun = WorkstationCommand.Create(
            secondDevice.Id,
            WorkstationCommandKind.RunPipelineSession,
            JsonSerializer.Serialize(new { projectId, taskId = task.Id }),
            projectId);
        secondRun.Claim(TimeSpan.FromMinutes(5));
        var session = PipelineSession.Create(
            task.Id,
            projectId,
            PipelineRole.Planner,
            "Ambiguous legacy Planner prompt",
            modelBackendId: plannerBackendId);

        using (TenantScope.EnterUnscoped())
        {
            _db.WorkstationCommands.AddRange(firstRun, secondRun);
            _db.PipelineSessions.Add(session);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var launch = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(session.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.False(launch.Success);
        Assert.Contains("multiple workstations", launch.Error, StringComparison.OrdinalIgnoreCase);

        var pipeline = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);

        Assert.True(pipeline.Success, pipeline.Error);
        Assert.False(pipeline.Value!.CanStart);
        Assert.Equal("PipelineWorkstationHistoryAmbiguous",
            pipeline.Value.Preflight!.PipelineWorkstationBlockedReason);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Null(persistedTask.PipelineDeviceId);
            Assert.Equal(2, await _db.WorkstationCommands.IgnoreQueryFilters()
                .CountAsync(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession,
                    TestContext.Current.CancellationToken));
        }
    }

    private async Task<DaemonDevice> AddNativeWorkstationAsync(Guid projectId, string name)
    {
        var user = User.Create(
            "pipeline-workstation-" + Guid.NewGuid().ToString("N"),
            $"pipeline-workstation-{Guid.NewGuid():N}@beacon.local",
            "hash");
        var device = DaemonDevice.Create(
            name,
            user.Id,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        device.Heartbeat("{}", """{"agentRuntime":"native"}""");

        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(user);
            _db.DaemonDevices.Add(device);
            _db.ProjectRuntimes.Add(ProjectRuntime.Create(projectId, device.Id, Path.GetTempPath()));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return device;
    }
}
