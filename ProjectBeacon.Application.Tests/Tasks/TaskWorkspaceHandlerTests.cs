namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;

public sealed class TaskWorkspaceHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public TaskWorkspaceHandlerTests()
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
    public async Task Workspace_CreatesAppendsIndexesAndReadsSections()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var actor = ApiActor(Guid.NewGuid(), projectId);
        var writer = new WorkspaceWriteHandler(factory);

        var created = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "plan/overview", "Plan", "Current implementation plan",
                "1. Inspect the code.", "create"), actor), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal(1, created.Value!.Revision);
        Assert.Null(created.Value.AuthorRole);

        var appended = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "plan/overview", null, null,
                "2. Implement the changes.", "append"), actor), TestContext.Current.CancellationToken);
        Assert.True(appended.Success, appended.Error);
        Assert.Equal(2, appended.Value!.Revision);
        Assert.Equal("1. Inspect the code.\n\n2. Implement the changes.", appended.Value.Content);

        var index = await new WorkspaceIndexHandler(factory).HandleAsync(new WorkspaceIndexQuery(
            new WorkspaceIndexRequest(task.Id, Query: "implementation", Limit: 10), actor), TestContext.Current.CancellationToken);
        Assert.True(index.Success, index.Error);
        var section = Assert.Single(index.Value!);
        Assert.Equal("plan/overview", section.Key);
        Assert.Equal(2, section.Revision);

        var read = await new WorkspaceReadHandler(factory).HandleAsync(new WorkspaceReadQuery(
            new WorkspaceReadRequest(task.Id, "plan/overview", Offset: 3, Limit: 12), actor), TestContext.Current.CancellationToken);
        Assert.True(read.Success, read.Error);
        Assert.Equal("Inspect the ", read.Value!.Content);
    }

    [Fact]
    public async Task Workspace_ReplaceRequiresAuthorAndExpectedRevision()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var author = ApiActor(Guid.NewGuid(), projectId);
        var other = ApiActor(Guid.NewGuid(), projectId);
        var writer = new WorkspaceWriteHandler(factory);

        var created = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/decisions", "Decisions", "Shared technical decisions",
                "Keep the API backwards compatible.", "create"), author), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var denied = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/decisions", "Decisions", "Updated",
                "Overwrite attempt.", "replace", ExpectedRevision: 1), other), TestContext.Current.CancellationToken);
        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);

        var stale = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/decisions", "Decisions", "Updated",
                "Stale attempt.", "replace", ExpectedRevision: 2), author), TestContext.Current.CancellationToken);
        Assert.False(stale.Success);
        Assert.Equal(ErrorKind.Conflict, stale.Kind);

        var replaced = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/decisions", "Decisions", "Updated",
                "Revised decision.", "replace", ExpectedRevision: 1), author), TestContext.Current.CancellationToken);
        Assert.True(replaced.Success, replaced.Error);
        Assert.Equal(2, replaced.Value!.Revision);
        Assert.Equal("Revised decision.", replaced.Value.Content);
    }

    [Fact]
    public async Task Workspace_AppendIsIdempotentForRepeatedKnowledgeWrites()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var writer = new WorkspaceWriteHandler(factory);
        var actor = ApiActor(Guid.NewGuid(), projectId);
        const string repeatedBlock = "Wake-3 correction";

        var created = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/knowledge", "Knowledge", "Project knowledge",
                "Initial notes.", "create"), actor), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var firstAppend = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/knowledge", null, null,
                repeatedBlock, "append"), actor), TestContext.Current.CancellationToken);
        Assert.True(firstAppend.Success, firstAppend.Error);
        Assert.Equal(2, firstAppend.Value!.Revision);
        Assert.Equal(1, firstAppend.Value.Content.Split(
            repeatedBlock, StringSplitOptions.None).Length - 1);

        var retry = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/knowledge", null, null,
                repeatedBlock, "append"), actor), TestContext.Current.CancellationToken);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(firstAppend.Value.Revision, retry.Value!.Revision);
        Assert.Equal(firstAppend.Value.Content, retry.Value.Content);
        Assert.Equal(1, retry.Value.Content.Split(
            repeatedBlock, StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task Workspace_ActorFromSameUserCannotReplaceAnotherSubtasksSection()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var ownerId = Guid.NewGuid();
        var firstActor = new ActorContext(ActorType.ApiToken, ownerId, false, Guid.NewGuid(),
            null, projectId, null, ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite);
        var secondActor = new ActorContext(ActorType.ApiToken, ownerId, false, Guid.NewGuid(),
            null, projectId, null, ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite);
        var firstSubtaskId = Guid.NewGuid();
        var secondSubtaskId = Guid.NewGuid();
        var writer = new WorkspaceWriteHandler(factory);

        var created = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/actor-one", "Actor notes", "Findings from actor one",
                "Actor one notes.", "create"), firstActor), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var replace = await writer.HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/actor-one", "Actor notes", "Changed by actor two",
                "Overwrite attempt.", "replace", ExpectedRevision: 1),
            secondActor), TestContext.Current.CancellationToken);

        Assert.False(replace.Success);
        Assert.Equal(ErrorKind.Forbidden, replace.Kind);
    }

    [Fact]
    public async Task Workspace_RejectsClientWritesToReservedReportNamespace()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var result = await new WorkspaceWriteHandler(factory).HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "report/manual", "Spoofed report", "Client-created report",
                "This must not shadow server output.", "create"),
            ApiActor(Guid.NewGuid(), projectId)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task Workspace_RejectsClientWritesToReservedSystemNamespace()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var section = TaskWorkspaceSection.Create(
            task.Id, projectId, "system/planner-status", "Planner status",
            "Automatic planner progress and reasons a human decision is needed.",
            "Notes", "Planner requires a human decision.", "Server", null, "Planner");
        using (TenantScope.EnterUnscoped())
        {
            _db.TaskWorkspaceSections.Add(section);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await new WorkspaceWriteHandler(factory).HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, section.Key, null, null,
                "Pretend the Planner completed successfully.", "append"),
            ApiActor(Guid.NewGuid(), projectId)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task Workspace_ServerGeneratedReportsAreImmutable()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var section = TaskWorkspaceSection.Create(
            task.Id, projectId, "report/subtask-a", "Subtask report", "Verified work",
            "Report", "The actor completed the assigned change.", "Server", null,
            "Actor", null, Guid.NewGuid(), Guid.NewGuid());
        using (TenantScope.EnterUnscoped())
        {
            _db.TaskWorkspaceSections.Add(section);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await new WorkspaceWriteHandler(factory).HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, section.Key, null, null, "Injected content", "append"),
            ApiActor(Guid.NewGuid(), projectId)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }



    [Fact]
    public async Task WorkspaceManualTokenCannotSupplyPipelineRoleOrSessionMetadata()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var actor = ApiActor(Guid.NewGuid(), projectId);

        var result = await new WorkspaceWriteHandler(factory).HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/role-spoof", "Spoofed role", "create",
                "A project token must not impersonate a Planner session."),
            actor, "Planner", Guid.NewGuid(), Guid.NewGuid()), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task WorkspaceReadAndWriteRejectActorsBoundToAnotherProject()
    {
        var (projectId, task) = await SeedTaskAsync();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var wrongProjectActor = ApiActor(Guid.NewGuid(), Guid.NewGuid());

        var index = await new WorkspaceIndexHandler(factory).HandleAsync(new WorkspaceIndexQuery(
            new WorkspaceIndexRequest(task.Id), wrongProjectActor), TestContext.Current.CancellationToken);
        var read = await new WorkspaceReadHandler(factory).HandleAsync(new WorkspaceReadQuery(
            new WorkspaceReadRequest(task.Id, "plan/overview"), wrongProjectActor), TestContext.Current.CancellationToken);
        var write = await new WorkspaceWriteHandler(factory).HandleAsync(new WorkspaceWriteCommand(
            new WorkspaceWriteRequest(task.Id, "notes/cross-project", "Cross project", "Must be denied",
                "Unauthorized content.", "create"), wrongProjectActor), TestContext.Current.CancellationToken);

        Assert.False(index.Success);
        Assert.False(read.Success);
        Assert.False(write.Success);
        Assert.Equal(ErrorKind.Forbidden, index.Kind);
        Assert.Equal(ErrorKind.Forbidden, read.Kind);
        Assert.Equal(ErrorKind.Forbidden, write.Kind);
    }

    private async Task<(Guid ProjectId, TaskItem Task)> SeedTaskAsync()
    {
        using (TenantScope.EnterUnscoped())
        {
            var org = Org.Create("WorkspaceOrg", null);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var project = Project.Create("WorkspaceProject", null, org.Id);
            _db.Projects.Add(project);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var task = TaskItem.Create("Workspace task", project.Id);
            _db.Tasks.Add(task);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            return (project.Id, task);
        }
    }

    private static TenantContext Scope(Guid projectId)
    {
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, unscoped: false);
        return tenant;
    }

    private static ActorContext ApiActor(Guid tokenId, Guid projectId) =>
        new(ActorType.ApiToken, null, false, tokenId, null, projectId, null,
            ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite);
}
