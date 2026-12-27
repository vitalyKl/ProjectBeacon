namespace ProjectBeacon.Application.Tests;

using Application.Persistence;
using Application.Agents;
using Application.Authorization;
using Application.Tasks;
using Domain.Entities.Identity;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed class TaskKindHandlerTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public TaskKindHandlerTests()
    {
        (_connection, _db, var unscoped) = HandlerSqlite.Open();
        unscoped.Dispose();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Upsert_StoresNote_WithoutChangingLaunchCommand()
    {
        var userId = Guid.NewGuid();
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection), TestProtectors.Dev());
        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "qwen", ModelBackendType.LlamaCpp, "llama-server -m q.gguf", 4096, 30, userId, null, false, "UI screens")), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal("llama-server -m q.gguf", created.Value!.LaunchCommand);
        Assert.Equal("UI screens", created.Value.Note);
    }

    [Fact]
    public async Task CreateTask_CopiesBuiltInPhases_AndSubtaskLandsOnDo()
    {
        Guid projectId;
        Guid orgId;
        Guid userId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("kind-user", "kind@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            userId = user.Id;
            orgId = org.Id;
            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            projectId = project.Id;
        }

        var factory = HandlerSqlite.Factory(_connection, Scope(projectId, orgId));
        var actor = new ActorContext(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
        var created = await new CreateTaskHandler(factory, new AuthorizationService()).HandleAsync(new CreateTaskCommand(
            new CreateTaskRequest("Look at screens", null, projectId, TaskPriority.Medium, TaskType.Task, null, null, null, null), actor), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var phases = await new ListTaskPhasesHandler(factory).HandleAsync(new ListTaskPhasesCommand(created.Value!.Id), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "understand", "do", "check" }, phases.Value!.Select(p => p.Key).ToList());

        var device = DaemonDevice.Create(
            "kind-native-workstation",
            userId,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        device.Heartbeat("{}", """{"agentRuntime":"native"}""");
        var plannerBackend = LocalModelBackend.Create(
            "kind-planner-model",
            ModelBackendType.LlamaCpp,
            "llama-server -m model.gguf",
            8192,
            60,
            userId);
        using (TenantScope.EnterUnscoped())
        {
            _db.DaemonDevices.Add(device);
            _db.LocalModelBackends.Add(plannerBackend);
            _db.ProjectRuntimes.Add(ProjectRuntime.Create(projectId, device.Id, Path.GetTempPath()));
            var understand = await _db.TaskPhases.IgnoreQueryFilters()
                .SingleAsync(phase => phase.TaskId == created.Value.Id && phase.Key == "understand",
                    TestContext.Current.CancellationToken);
            understand.SetModel(plannerBackend.Id);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var pipeline = await new StartPipelineHandler(factory, new ManualSessionSpawner(new Infrastructure.LlamaSwap.LlamaSwapCatalog()))
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(created.Value.Id), PipelineTestActor.AdminFor(created.Value.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(pipeline.Success, pipeline.Error);
        var sub = await new CreateSubtaskHandler(factory).HandleAsync(
            new CreateSubtaskCommand(new CreateSubtaskRequest(created.Value.Id, "Review the settings screen"), PipelineTestActor.AdminFor(created.Value.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        Assert.Equal(phases.Value!.Single(p => p.Key == "do").Id, sub.Value!.TaskPhaseId);
    }

    private static TenantContext Scope(Guid projectId, Guid orgId)
    {
        var tenant = new TenantContext();
        tenant.Assign(projectId, orgId, false);
        return tenant;
    }
}
