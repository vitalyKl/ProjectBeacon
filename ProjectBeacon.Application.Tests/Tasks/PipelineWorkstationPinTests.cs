namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Tasks;
using Application.Common;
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
            using var payload = JsonDocument.Parse(runCommand.PayloadJson);
            Assert.Equal("native", payload.RootElement.GetProperty("runtime").GetString());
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
    public async Task StartPipeline_RequiresExplicitSelectionWhenMultipleOnlineNativeWorkstationsAreAvailable()
    {
        var (projectId, task) = await SeedTaskAsync("Select pipeline workstation");
        var secondDevice = await AddNativeWorkstationAsync(projectId, "Second native workstation");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var handler = new StartPipelineHandler(factory, new FakeSpawner());

        var noSelection = await handler.HandleAsync(
            new StartPipelineCommand(
                new StartPipelineRequest(task.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.False(noSelection.Success);
        Assert.Contains("Select the workstation", noSelection.Error, StringComparison.OrdinalIgnoreCase);

        var preflight = await new GetPipelineHandler(factory).HandleAsync(
            new GetPipelineCommand(
                new GetPipelineRequest(task.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.True(preflight.Success, preflight.Error);
        Assert.True(preflight.Value!.CanStart);
        Assert.Equal("PipelineWorkstationSelectionRequired",
            preflight.Value.Preflight!.PipelineWorkstationBlockedReason);
        Assert.False(preflight.Value.Preflight.IsWorkstationFixed);
        Assert.Equal(2, preflight.Value.Preflight.AvailableWorkstations!.Count);
        Assert.All(preflight.Value.Preflight.AvailableWorkstations, option => Assert.True(option.IsOnline));

        var selected = await handler.HandleAsync(
            new StartPipelineCommand(
                new StartPipelineRequest(task.Id, secondDevice.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.True(selected.Success, selected.Error);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(secondDevice.Id, persistedTask.PipelineDeviceId);
        }

        var fixedPreflight = await new GetPipelineHandler(factory).HandleAsync(
            new GetPipelineCommand(
                new GetPipelineRequest(task.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.True(fixedPreflight.Success, fixedPreflight.Error);
        Assert.True(fixedPreflight.Value!.Preflight!.IsWorkstationFixed);
        Assert.Equal(secondDevice.Id, fixedPreflight.Value.Preflight.PipelineDeviceId);
    }

    [Fact]
    public async Task StartPipeline_RejectsDifferentDeviceAfterTaskWorkspaceIsPinned()
    {
        var (projectId, task) = await SeedTaskAsync("Keep task workstation pin");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var handler = new StartPipelineHandler(factory, new FakeSpawner());

        var started = await handler.HandleAsync(
            new StartPipelineCommand(
                new StartPipelineRequest(task.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        var replacement = await AddNativeWorkstationAsync(projectId, "Replacement workstation");
        var attemptedReroute = await handler.HandleAsync(
            new StartPipelineCommand(
                new StartPipelineRequest(task.Id, replacement.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.False(attemptedReroute.Success);
        Assert.Contains("already bound", attemptedReroute.Error, StringComparison.OrdinalIgnoreCase);

        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.NotEqual(replacement.Id, persistedTask.PipelineDeviceId);
        }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("maf")]
    public async Task LaunchSession_DoesNotReroutePinnedTaskWhenItsWorkstationIsOffline(string pinnedRuntime)
    {
        var (projectId, task) = await SeedTaskAsync(
            "Pinned workstation offline",
            pipelineAgentRuntime: pinnedRuntime);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var planner = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartPipelineCommand(
                    new StartPipelineRequest(task.Id),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        Guid pinnedDeviceId;
        using (TenantScope.EnterUnscoped())
        {
            pinnedDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            var pinnedDevice = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(device => device.Id == pinnedDeviceId, TestContext.Current.CancellationToken);
            pinnedDevice.Revoke();
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var replacement = await AddNativeWorkstationAsync(projectId, "Online replacement workstation");
        var launch = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(
                    new LaunchSessionRequest(planner.Value!.Id),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(launch.Success);
        Assert.Contains("offline", launch.Error, StringComparison.OrdinalIgnoreCase);
        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(pinnedDeviceId, persistedTask.PipelineDeviceId);
            Assert.NotEqual(replacement.Id, persistedTask.PipelineDeviceId);
            Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters().Where(command =>
                    command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.Status == WorkstationCommandStatus.Pending)
                .ToListAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task LaunchSession_RequiresSelectionWhenNoClaimedHistoryAndMultipleWorkstationsExist()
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

        var secondDevice = await AddNativeWorkstationAsync(projectId, "Second available native workstation");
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

        Assert.False(launched.Success);
        Assert.Contains("Select the workstation", launched.Error, StringComparison.OrdinalIgnoreCase);

        var pipeline = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(pipeline.Success, pipeline.Error);
        Assert.Equal("PipelineWorkstationSelectionRequired",
            pipeline.Value!.Preflight!.PipelineWorkstationBlockedReason);
        Assert.Contains(pipeline.Value.Preflight.AvailableWorkstations!,
            option => option.DeviceId == originalDeviceId);
        Assert.Contains(pipeline.Value.Preflight.AvailableWorkstations!,
            option => option.DeviceId == secondDevice.Id);

        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Null(persistedTask.PipelineDeviceId);
            Assert.Equal(1, await _db.WorkstationCommands.IgnoreQueryFilters()
                .CountAsync(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession,
                    TestContext.Current.CancellationToken));
        }

        // A human may explicitly choose the workstation for this not-yet-claimed legacy
        // session. The successful launch pins the task before it queues any local work.
        var explicitlyLaunched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(
                    new LaunchSessionRequest(session.Id, secondDevice.Id),
                    PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(explicitlyLaunched.Success, explicitlyLaunched.Error);

        using (TenantScope.EnterUnscoped())
        {
            var persistedTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.Equal(secondDevice.Id, persistedTask.PipelineDeviceId);

            var queued = await _db.WorkstationCommands.IgnoreQueryFilters()
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.Status == WorkstationCommandStatus.Pending)
                .SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(secondDevice.Id, queued.DeviceId);
        }
    }

    [Fact]
    public async Task LaunchSession_RejectsLegacyTaskWithRunsOnMultipleWorkstations()
    {
        var (projectId, task) = await SeedTaskAsync(
            "Ambiguous legacy task workspace",
            pipelineAgentRuntime: "maf");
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

        var secondDevice = await AddMafWorkstationAsync(projectId, "Second historical MAF workstation");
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
        // Preserve the legacy API contract: ambiguous history historically set this
        // flag even when the previous agent runtime was not Native.
        Assert.True(pipeline.Value.Preflight.HasNativeWorkstation);
        Assert.False(pipeline.Value.Preflight.HasOnlineNativeWorkstation);
        Assert.True(pipeline.Value.Preflight.HasSupportedWorkstation);
        Assert.True(pipeline.Value.Preflight.HasOnlineSupportedWorkstation);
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

    private async Task<DaemonDevice> AddMafWorkstationAsync(Guid projectId, string name)
    {
        var user = User.Create(
            "pipeline-maf-workstation-" + Guid.NewGuid().ToString("N"),
            $"pipeline-maf-workstation-{Guid.NewGuid():N}@beacon.local",
            "hash");
        var device = DaemonDevice.Create(
            name,
            user.Id,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        device.Heartbeat(
            """{"agentRuntime":{"runtime":"maf","available":true,"healthy":true}}""",
            """{"agentRuntime":"maf"}""");

        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(user);
            _db.DaemonDevices.Add(device);
            _db.ProjectRuntimes.Add(ProjectRuntime.Create(projectId, device.Id, Path.GetTempPath()));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return device;
    }

    [Fact]
    public async Task StartAndLaunchPipeline_AcceptsExperimentalMafWorkstation()
    {
        var (projectId, task) = await SeedTaskAsync(
            "MAF workstation pipeline",
            pipelineAgentRuntime: "maf");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(started.Success, started.Error);
        var preflight = await new GetPipelineHandler(factory).HandleAsync(
            new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.True(preflight.Success, preflight.Error);
        Assert.False(preflight.Value!.Preflight!.HasNativeWorkstation);
        Assert.False(preflight.Value.Preflight.HasOnlineNativeWorkstation);
        Assert.True(preflight.Value.Preflight.HasSupportedWorkstation);
        Assert.True(preflight.Value.Preflight.HasOnlineSupportedWorkstation);
        using (var serializedPreflight = JsonDocument.Parse(JsonSerializer.Serialize(
            preflight.Value.Preflight,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))))
        {
            Assert.False(serializedPreflight.RootElement.GetProperty("hasNativeWorkstation").GetBoolean());
            Assert.False(serializedPreflight.RootElement.GetProperty("hasOnlineNativeWorkstation").GetBoolean());
            Assert.True(serializedPreflight.RootElement.GetProperty("hasSupportedWorkstation").GetBoolean());
            Assert.True(serializedPreflight.RootElement.GetProperty("hasOnlineSupportedWorkstation").GetBoolean());
        }

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(started.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(launched.Success, launched.Error);
        Assert.Equal(SessionStatus.Active, launched.Value!.Status);
        using (TenantScope.EnterUnscoped())
        {
            var deviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            var command = await _db.WorkstationCommands.IgnoreQueryFilters()
                .SingleAsync(item => item.ProjectId == projectId
                    && item.DeviceId == deviceId
                    && item.Kind == WorkstationCommandKind.RunPipelineSession
                    && item.Status == WorkstationCommandStatus.Pending,
                    TestContext.Current.CancellationToken);
            using var payload = JsonDocument.Parse(command.PayloadJson);
            Assert.Equal(task.Id, payload.RootElement.GetProperty("taskId").GetGuid());
            Assert.Equal("Planner", payload.RootElement.GetProperty("role").GetString());
            Assert.Equal("maf", payload.RootElement.GetProperty("runtime").GetString());
        }
    }

    [Fact]
    public async Task LaunchSession_RejectsConfiguredMafWhenProbeReportsActiveNative()
    {
        var (projectId, task) = await SeedTaskAsync(
            "MAF runtime restart required",
            pipelineAgentRuntime: "maf");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(started.Success, started.Error);

        using (TenantScope.EnterUnscoped())
        {
            var deviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == deviceId, TestContext.Current.CancellationToken);
            device.Heartbeat(probeJson: """{"capabilities":["pipeline-stop-ack-v1"],"agentRuntime":{"runtime":"native","available":true,"healthy":true}}""");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(new LaunchSessionRequest(started.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.False(launched.Success);
        Assert.Equal(ErrorKind.Conflict, launched.Kind);
        Assert.Contains("Configured: 'maf'; active: 'native'", launched.Error, StringComparison.Ordinal);

        using (TenantScope.EnterUnscoped())
        {
            Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters()
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession)
                .ToListAsync(TestContext.Current.CancellationToken));
            var persistedSession = await _db.PipelineSessions.IgnoreQueryFilters()
                .SingleAsync(session => session.Id == started.Value!.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SessionStatus.Ready, persistedSession.Status);
        }
    }

    [Fact]
    public async Task SelectedMafWorkstationDoesNotSetLegacyOnlineNativeFlagWhenNativeIsAlsoAttached()
    {
        var (projectId, task) = await SeedTaskAsync("Mixed Native and MAF workstations");
        var mafDevice = await AddMafWorkstationAsync(projectId, "Selected MAF workstation");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(
                new StartPipelineCommand(
                    new StartPipelineRequest(task.Id, mafDevice.Id),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(started.Success, started.Error);
        var preflight = await new GetPipelineHandler(factory).HandleAsync(
            new GetPipelineCommand(
                new GetPipelineRequest(task.Id, mafDevice.Id),
                PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);

        Assert.True(preflight.Success, preflight.Error);
        Assert.Equal(mafDevice.Id, preflight.Value!.Preflight!.PipelineDeviceId);
        Assert.True(preflight.Value.Preflight.HasNativeWorkstation);
        Assert.False(preflight.Value.Preflight.HasOnlineNativeWorkstation);
        Assert.True(preflight.Value.Preflight.HasSupportedWorkstation);
        Assert.True(preflight.Value.Preflight.HasOnlineSupportedWorkstation);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(
                new LaunchSessionCommand(
                    new LaunchSessionRequest(started.Value!.Id, mafDevice.Id),
                    PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);

        Assert.True(launched.Success, launched.Error);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"agentRuntime\":\"native\"}", true)]
    [InlineData("{\"agentRuntime\":\"maf\"}", true)]
    [InlineData("{\"agentRuntime\":\"MAF\"}", true)]
    [InlineData("{\"agentRuntime\":\"native\",\"AgentRuntime\":\"maf\"}", false)]
    [InlineData("{\"agentRuntime\":\"opencode\"}", false)]
    [InlineData("{\"agentRuntime\":null}", false)]
    [InlineData("[]", false)]
    public void SupportedAgentRuntime_ValidatesWorkstationConfiguration(string workstationJson, bool expected)
    {
        Assert.Equal(expected, ProjectGitSyncPreflight.IsSupportedAgentRuntime(workstationJson));
    }

}
