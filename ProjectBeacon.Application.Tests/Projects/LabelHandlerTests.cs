namespace ProjectBeacon.Application.Tests;

using Application.Common;
using Application.Authorization;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Projects;

public sealed class LabelHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _projectId;
    private readonly ActorContext _ownerActor;
    private readonly ActorContext _memberActor;
    private readonly AuthorizationService _authorization = new();

    public LabelHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
        var org = Org.Create("Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        var project = Project.Create("P", null, org.Id);
        var owner = User.Create("label-owner", "label-owner@example.test", "hash");
        var member = User.Create("label-member", "label-member@example.test", "hash");
        _db.Projects.Add(project);
        _db.Users.AddRange(owner, member);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
            ProjectMember.Create(project.Id, member.Id, MemberRole.Member));
        _db.SaveChanges();
        _projectId = project.Id;
        _ownerActor = new ActorContext(ActorType.Human, owner.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None);
        _memberActor = new ActorContext(ActorType.Human, member.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None);
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Create_Update_Delete_Label()
    {
        var create = new CreateLabelHandler(HandlerSqlite.Factory(_connection), _authorization);
        var created = await create.HandleAsync(new CreateLabelRequest(_projectId, "API", null, "ProjectBeacon.API", _ownerActor), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal("API", created.Value!.Name);
        Assert.Equal("ProjectBeacon.API", created.Value.PathPrefix);

        var update = new UpdateLabelHandler(HandlerSqlite.Factory(_connection), _authorization);
        var updated = await update.HandleAsync(new UpdateLabelRequest(
            _projectId, created.Value.Id, "Web", "#111111", "ProjectBeacon.Web", _ownerActor), TestContext.Current.CancellationToken);
        Assert.True(updated.Success, updated.Error);
        Assert.Equal("Web", updated.Value!.Name);
        Assert.Equal("#111111", updated.Value.Color);
        Assert.Equal("ProjectBeacon.Web", updated.Value.PathPrefix);

        var task = TaskItem.Create("t", _projectId);
        task.AssignLabel(created.Value.Id);
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var delete = new DeleteLabelHandler(HandlerSqlite.Factory(_connection), _authorization);
        var deleted = await delete.HandleAsync(new DeleteLabelRequest(_projectId, created.Value.Id, _ownerActor), TestContext.Current.CancellationToken);
        Assert.True(deleted.Success, deleted.Error);

        await _db.Entry(task).ReloadAsync(TestContext.Current.CancellationToken);
        Assert.Null(task.LabelId);
        Assert.False(await _db.Labels.AsNoTracking().AnyAsync(l => l.Id == created.Value.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LabelMutationHandlers_DenyProjectMember_AndAllowProjectOwner()
    {
        var ownerLabel = new CreateLabelHandler(HandlerSqlite.Factory(_connection), _authorization);
        var created = await ownerLabel.HandleAsync(
            new CreateLabelRequest(_projectId, "Owner label", null, null, _ownerActor),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var memberCreate = await ownerLabel.HandleAsync(
            new CreateLabelRequest(_projectId, "Member label", null, null, _memberActor),
            TestContext.Current.CancellationToken);
        Assert.False(memberCreate.Success);
        Assert.Equal(ErrorKind.Forbidden, memberCreate.Kind);

        var update = new UpdateLabelHandler(HandlerSqlite.Factory(_connection), _authorization);
        var memberUpdate = await update.HandleAsync(
            new UpdateLabelRequest(_projectId, created.Value!.Id, "Hijacked label", null, null, _memberActor),
            TestContext.Current.CancellationToken);
        Assert.False(memberUpdate.Success);
        Assert.Equal(ErrorKind.Forbidden, memberUpdate.Kind);

        var addPath = new AddLabelPathHandler(HandlerSqlite.Factory(_connection), _authorization);
        var memberPath = await addPath.HandleAsync(
            new AddLabelPathRequest(_projectId, created.Value.Id, "src/member", _memberActor),
            TestContext.Current.CancellationToken);
        Assert.False(memberPath.Success);
        Assert.Equal(ErrorKind.Forbidden, memberPath.Kind);

        var ownerPath = await addPath.HandleAsync(
            new AddLabelPathRequest(_projectId, created.Value.Id, "src/owner", _ownerActor),
            TestContext.Current.CancellationToken);
        Assert.True(ownerPath.Success, ownerPath.Error);

        var delete = new DeleteLabelHandler(HandlerSqlite.Factory(_connection), _authorization);
        var memberDelete = await delete.HandleAsync(
            new DeleteLabelRequest(_projectId, created.Value.Id, _memberActor),
            TestContext.Current.CancellationToken);
        Assert.False(memberDelete.Success);
        Assert.Equal(ErrorKind.Forbidden, memberDelete.Kind);

        var ownerUpdate = await update.HandleAsync(
            new UpdateLabelRequest(_projectId, created.Value.Id, "Renamed label", null, null, _ownerActor),
            TestContext.Current.CancellationToken);
        Assert.True(ownerUpdate.Success, ownerUpdate.Error);

        var ownerDelete = await delete.HandleAsync(
            new DeleteLabelRequest(_projectId, created.Value.Id, _ownerActor),
            TestContext.Current.CancellationToken);
        Assert.True(ownerDelete.Success, ownerDelete.Error);
    }

    [Fact]
    public async Task Create_EmptyName_Fails()
    {
        var handler = new CreateLabelHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CreateLabelRequest(_projectId, "  ", null, null, _ownerActor), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
    }
}
