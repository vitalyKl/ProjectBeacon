namespace ProjectBeacon.Application.Tests;

using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using ProjectBeacon.Application.Projects;

public sealed class ListMyProjectsHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public ListMyProjectsHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Member_SeesOnlyMemberProjects_WithCountsAndRecentTasks()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mine = Project.Create("Mine", null, org.Id);
        var other = Project.Create("Other", null, org.Id);
        _db.Projects.AddRange(mine, other);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var alice = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(alice);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _db.ProjectMembers.Add(ProjectMember.Create(mine.Id, alice.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var todo = TaskItem.Create("todo task", mine.Id);
        var inProgress = TaskItem.Create("progress task", mine.Id);
        inProgress.MoveToNextStatus();
        var inOther = TaskItem.Create("foreign task", other.Id);
        _db.Tasks.AddRange(todo, inProgress, inOther);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListMyProjectsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(alice.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var dto = result.Value!;
        Assert.Equal(1, dto.TotalProjects);
        Assert.Equal(2, dto.TotalTasks);
        Assert.Equal(1, dto.InProgress);
        Assert.Equal(0, dto.Done);
        Assert.Single(dto.Projects);
        var summary = dto.Projects[0];
        Assert.Equal(mine.Id, summary.Id);
        Assert.Equal("Mine", summary.Name);
        Assert.Equal(2, summary.TotalTasks);
        Assert.Equal(1, summary.Todo);
        Assert.Equal(1, summary.InProgress);
        Assert.Equal(0, summary.Done);
        Assert.Equal(2, dto.RecentTasks.Count);
        Assert.All(dto.RecentTasks, t => Assert.Equal(mine.Id, t.ProjectId));
    }

    [Theory]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    public async Task OrganizationOwnerOrAdmin_SeesAllProjectsInManagedOrg(MemberRole role)
    {
        var managedOrg = Org.Create("Managed", null);
        var otherOrg = Org.Create("Other", null);
        _db.Orgs.AddRange(managedOrg, otherOrg);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var first = Project.Create("Managed A", null, managedOrg.Id);
        var second = Project.Create("Managed B", null, managedOrg.Id);
        var unrelated = Project.Create("Unrelated", null, otherOrg.Id);
        _db.Projects.AddRange(first, second, unrelated);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manager = User.Create("org-manager", "org-manager@example.com", "hash");
        _db.Users.Add(manager);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(managedOrg.Id, manager.Id, role));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListMyProjectsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(
            manager.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(2, result.Value!.TotalProjects);
        Assert.Contains(result.Value.Projects, project => project.Id == first.Id);
        Assert.Contains(result.Value.Projects, project => project.Id == second.Id);
        Assert.DoesNotContain(result.Value.Projects, project => project.Id == unrelated.Id);
    }

    [Fact]
    public async Task OrganizationMemberWithoutProjectMembership_DoesNotSeeOrgProjects()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create("Private project", null, org.Id);
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var member = User.Create("org-member", "org-member@example.com", "hash");
        _db.Users.Add(member);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListMyProjectsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(
            member.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(0, result.Value!.TotalProjects);
        Assert.Empty(result.Value.Projects);
    }

    [Fact]
    public async Task Admin_SeesAllProjects_WithoutMembership()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var a = Project.Create("A", null, org.Id);
        var b = Project.Create("B", null, org.Id);
        _db.Projects.AddRange(a, b);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var root = User.Create("root", "root@example.com", "hash");
        _db.Users.Add(root);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListMyProjectsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(root.Id, isAdmin: true, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(2, result.Value!.TotalProjects);
        var names = result.Value.Projects.Select(p => p.Name).ToList();
        Assert.Contains("A", names);
        Assert.Contains("B", names);
    }

    [Theory]
    [InlineData(MemberRole.Member)]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    public async Task SuspendedOrganization_IsExcludedForProjectAndOrganizationMembers(MemberRole role)
    {
        var org = Org.Create("Suspended org");
        var project = Project.Create("Suspended project", null, org.Id);
        var user = User.Create("suspended-list-" + role, $"suspended-list-{role}@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(user);
        if (role == MemberRole.Member)
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
        else
            _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, role));
        _db.Tasks.Add(TaskItem.Create("Hidden task", project.Id));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new ListMyProjectsHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(user.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Empty(result.Value!.Projects);
        Assert.Empty(result.Value.RecentTasks);
        Assert.Equal(0, result.Value.TotalTasks);
    }

    [Fact]
    public async Task Admin_SeesActiveProjectsButNotSuspendedOrganizationProjects()
    {
        var activeOrg = Org.Create("Active org");
        var suspendedOrg = Org.Create("Suspended org");
        var activeProject = Project.Create("Active project", null, activeOrg.Id);
        var suspendedProject = Project.Create("Suspended project", null, suspendedOrg.Id);
        var admin = User.Create("project-list-admin", "project-list-admin@example.test", "hash", isAdmin: true);
        _db.Orgs.AddRange(activeOrg, suspendedOrg);
        _db.Projects.AddRange(activeProject, suspendedProject);
        _db.Users.Add(admin);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        suspendedOrg.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new ListMyProjectsHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(admin.Id, isAdmin: true, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var project = Assert.Single(result.Value!.Projects);
        Assert.Equal(activeProject.Id, project.Id);
    }

    [Fact]
    public async Task UserWithoutMembership_ReturnsEmpty()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create("A", null, org.Id);
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var bob = User.Create("bob", "bob@example.com", "hash");
        _db.Users.Add(bob);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListMyProjectsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(bob.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(0, result.Value!.TotalProjects);
        Assert.Empty(result.Value.Projects);
        Assert.Empty(result.Value.RecentTasks);
    }

    [Fact]
    public async Task LastActivity_UsesCompletedAtWhenPresent()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create("P", null, org.Id);
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var alice = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(alice);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, alice.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var done = TaskItem.Create("done task", project.Id);
        done.SetReviewNotes("looks good");
        done.TransitionTo(TaskItemStatus.Done);
        _db.Tasks.Add(done);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListMyProjectsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(alice.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var summary = result.Value!.Projects[0];
        Assert.True(summary.LastActivity >= done.CompletedAt!.Value);
        Assert.Single(result.Value.RecentTasks);
        Assert.Equal(done.CompletedAt, result.Value.RecentTasks[0].ActivityAt);
    }
}
