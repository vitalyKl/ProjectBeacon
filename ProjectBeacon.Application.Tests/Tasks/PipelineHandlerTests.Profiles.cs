namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Tasks;
using Application.Runtime;
using Application.Security;
using Domain.Common;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task ReviewReopen_QueueDispatcherStartsTheReopenedActorAutomatically()
    {
        var (projectId, task) = await SeedTaskAsync("Reopen and continue pipeline");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner();

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var created = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "Change behaviour"), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        await ClosePlannerTurnForTestAsync(task.Id);
        var reported = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(
                task.Id, created.Value!.Id, string.Empty, "Initial implementation completed"), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(reported.Success, reported.Error);

        var review = await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);

        var verdict = await new RecordReviewVerdictHandler(factory)
            .HandleAsync(new RecordReviewVerdictCommand(new RecordReviewVerdictRequest(
                task.Id, ReviewVerdictKind.ReopenSubtask, "Please fix the reported edge case.", created.Value.Id), PipelineTestActor.HumanAdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(verdict.Success, verdict.Error);
        Assert.Equal(TaskPipelineStage.ReopenedForRevision, verdict.Value!.Stage);

        var dispatcher = new PipelineActorQueueDispatcher(factory, spawner);
        await dispatcher.DispatchNextAsync(task.Id, review.Value!.Id, TestContext.Current.CancellationToken);

        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var pipelineTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == task.Id, TestContext.Current.CancellationToken);
            var reopened = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == created.Value.Id, TestContext.Current.CancellationToken);
            var actor = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(session => session.TaskId == task.Id
                    && session.Role == PipelineRole.Actor, TestContext.Current.CancellationToken);

            Assert.Equal(TaskPipelineStage.Executing, pipelineTask.PipelineStage);
            Assert.Equal(SubtaskStatus.InProgress, reopened.Status);
            Assert.Equal(SessionStatus.Active, actor.Status);
        }
    }

    [Fact]
    public async Task CreateSubtask_ProfileCannotExpandBaseToolsAndOptionalAttachmentIsExplicit()
    {
        var (projectId, task) = await SeedTaskAsync("Create profile-scoped subtasks");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        var handler = new CreateSubtaskHandler(factory);
        var created = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Implement a feature", AllowedPaths: ["src/"],
            Profile: "implementer", OptionalMcpTools: [McpToolNames.TaskAttachFile]), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal("implementer", created.Value!.ProfileKey);
        Assert.Contains(McpToolNames.WorkspaceCreateNote, created.Value.AllowedMcpTools);
        Assert.Contains(McpToolNames.WorkspaceAppendNote, created.Value.AllowedMcpTools);
        Assert.Contains(McpToolNames.WorkspaceReplaceNote, created.Value.AllowedMcpTools);
        Assert.Contains(McpToolNames.TaskAttachFile, created.Value.AllowedMcpTools);
        Assert.Contains(McpToolNames.WriteFile, created.Value.AllowedMcpTools);

        var expansion = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Try to expand grants", AllowedMcpTools: [McpToolNames.TaskAttachFile],
            AllowedPaths: ["src/"], Profile: "implementer"), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.False(expansion.Success);
        Assert.Contains("cannot expand", expansion.Error!, StringComparison.OrdinalIgnoreCase);

        var optionalExpansion = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Try an unknown optional grant", AllowedPaths: ["src/"],
            Profile: "implementer", OptionalMcpTools: [McpToolNames.PipelineStartReview]), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.False(optionalExpansion.Success);
        Assert.Contains("optional grant", optionalExpansion.Error!, StringComparison.OrdinalIgnoreCase);

        var unknown = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Unknown profile", Profile: "unknown"), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.False(unknown.Success);
        Assert.Contains("Unknown subtask profile", unknown.Error);
    }

    [Fact]
    public async Task CreateSubtask_ExternalMcpRequiresApprovalOnPinnedWorkstation_AndRechecksDescriptor()
    {
        var (projectId, task) = await SeedTaskAsync("Require local MCP approval before Actor creation");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);
        var plannerLaunch = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(started.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(plannerLaunch.Success, plannerLaunch.Error);

        var secrets = TestProtectors.Dev();
        var server = new McpServerConfiguration("github", "stdio", "node", ["server.js"]);
        var descriptor = ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(projectId, server);
        var workstationJson = JsonSerializer.Serialize(new
        {
            agentRuntime = "native",
            allowProjectMcpServers = true,
            projectMcpApprovals = Array.Empty<ProjectMcpApprovalReport>()
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        using (TenantScope.EnterUnscoped())
        {
            var storedProject = await _db.Projects.IgnoreQueryFilters()
                .SingleAsync(project => project.Id == projectId, TestContext.Current.CancellationToken);
            storedProject.SetMcpServersCipher(secrets.Seal(JsonSerializer.Serialize(
                new[] { server }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));

            var currentTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == task.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(currentTask.PipelineDeviceId);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == currentTask.PipelineDeviceId, TestContext.Current.CancellationToken);
            device.Heartbeat(workstationJson: workstationJson);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var handler = new CreateSubtaskHandler(factory, secrets: secrets);
        var request = new CreateSubtaskRequest(
            task.Id,
            "Use the approved GitHub MCP server",
            AllowedPaths: ["src/"],
            Profile: "implementer",
            OptionalMcpTools: ["mcp_github_*"]);
        var denied = await handler.HandleAsync(
            new CreateSubtaskCommand(request, PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.False(denied.Success);
        Assert.Contains("not locally approved", denied.Error!, StringComparison.OrdinalIgnoreCase);

        workstationJson = JsonSerializer.Serialize(new
        {
            agentRuntime = "native",
            allowProjectMcpServers = true,
            projectMcpApprovals = new[]
            {
                new ProjectMcpApprovalReport(projectId, "github", descriptor, new string('b', 64))
            }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using (TenantScope.EnterUnscoped())
        {
            var currentTask = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.Id == task.Id, TestContext.Current.CancellationToken);
            var device = await _db.DaemonDevices.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == currentTask.PipelineDeviceId, TestContext.Current.CancellationToken);
            device.Heartbeat(workstationJson: workstationJson);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var accepted = await handler.HandleAsync(
            new CreateSubtaskCommand(request, PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.True(accepted.Success, accepted.Error);
        Assert.Contains("mcp_github_*", accepted.Value!.AllowedMcpTools);

        var changedServer = server with { Arguments = ["different-server.js"] };
        using (TenantScope.EnterUnscoped())
        {
            var storedProject = await _db.Projects.IgnoreQueryFilters()
                .SingleAsync(project => project.Id == projectId, TestContext.Current.CancellationToken);
            storedProject.SetMcpServersCipher(secrets.Seal(JsonSerializer.Serialize(
                new[] { changedServer }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var staleApproval = await handler.HandleAsync(
            new CreateSubtaskCommand(request, PipelineTestActor.AdminFor(projectId)),
            TestContext.Current.CancellationToken);
        Assert.False(staleApproval.Success);
        Assert.Contains("not locally approved", staleApproval.Error!, StringComparison.OrdinalIgnoreCase);

        await ClosePlannerTurnForTestAsync(task.Id);
        var actorSession = await new StartActorSessionHandler(factory, new FakeSpawner())
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, accepted.Value.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(actorSession.Success, actorSession.Error);
        var actorLaunch = await new LaunchSessionHandler(factory, secrets: secrets)
            .HandleAsync(new LaunchSessionCommand(
                new LaunchSessionRequest(actorSession.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.False(actorLaunch.Success);
        Assert.Contains("no longer reported as locally approved", actorLaunch.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSubtask_WithoutProfileRejectsUnknownExternalToolsAndUnsafePaths()
    {
        var (projectId, task) = await SeedTaskAsync("Validate profile-less subtask grants");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        var handler = new CreateSubtaskHandler(factory);
        var externalGrant = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Attempt an external MCP grant",
            AllowedMcpTools: ["mcp_github_pull_request"]), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.False(externalGrant.Success);
        Assert.Contains("profile-less", externalGrant.Error!, StringComparison.OrdinalIgnoreCase);

        var unsafePath = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Attempt a path traversal", AllowedPaths: ["../outside"]),
            PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.False(unsafePath.Success);
        Assert.Contains("safe repository-relative paths", unsafePath.Error!, StringComparison.OrdinalIgnoreCase);

        var safeGrant = await handler.HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(
            task.Id, "Use a known built-in read tool", AllowedMcpTools: [McpToolNames.WorkspaceRead],
            AllowedPaths: ["src/"]), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.True(safeGrant.Success, safeGrant.Error);
        Assert.Contains(McpToolNames.WorkspaceRead, safeGrant.Value!.AllowedMcpTools);
    }
}
