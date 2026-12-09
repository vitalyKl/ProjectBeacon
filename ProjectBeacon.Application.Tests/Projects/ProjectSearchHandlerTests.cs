namespace ProjectBeacon.Application.Tests.Projects;

using Application.Authorization;
using Application.Common;
using Application.Projects;
using Domain.Entities.Context;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Reports;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ProjectSearchHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _projectId;
    private readonly Guid _userId;
    private readonly Guid _orgId;

    public ProjectSearchHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var user = User.Create("project-search-user", "project-search@beacon.local", "hash");
        var org = Org.Create("Project search organization");
        _db.Users.Add(user);
        _db.Orgs.Add(org);
        _db.SaveChanges();

        var project = Project.Create("Beacon project", "Project-wide retention and operations context.", org.Id);
        _db.Projects.Add(project);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));

        var task = TaskItem.Create(
            "Search task",
            project.Id,
            TaskPriority.Medium,
            TaskType.Task,
            "Track retention requirements for project data.");
        var decision = Decision.Create(
            "Retention decision",
            "The team reviewed the retention policy.",
            "Retain project data for a fixed recovery window.",
            project.Id,
            "Never delete local worktrees.");
        var context = ContextSection.Create(
            "security",
            "Security and retention",
            "Project content stays isolated by tenant and project scope.",
            project.Id,
            ContextScopeType.Project);
        var release = Release.Create(
            "Retention release",
            "Ship project retention and restore improvements.",
            project.Id,
            "1.0.0",
            "main",
            1);
        var report = Report.Create(
            "Retention report",
            "The report records the retention test outcome.",
            "{}",
            project.Id,
            "user",
            user.Id.ToString("D"));

        _db.AddRange(task, decision, context, release, report);
        _db.SaveChanges();

        _projectId = project.Id;
        _userId = user.Id;
        _orgId = org.Id;
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private ActorContext Actor() =>
        new(ActorType.Human, _userId, false, null, null, _projectId, _orgId, ApiTokenCapability.None);

    private SearchProjectHandler Handler() =>
        new(HandlerSqlite.Factory(_connection), new AuthorizationService());

    [Fact]
    public async Task Search_FindsProjectTasksContextDecisionsReleasesAndReports()
    {
        var result = await Handler().HandleAsync(
            new SearchProjectCommand(new SearchProjectRequest(_projectId, "retention"), Actor()),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var items = result.Value!.Items;
        Assert.Contains(items, item => item.Kind == "Project" && item.Title == "Beacon project");
        Assert.Contains(items, item => item.Kind == "Task" && item.Title == "Search task");
        Assert.Contains(items, item => item.Kind == "Context" && item.Title == "Security and retention");
        Assert.Contains(items, item => item.Kind == "Decision" && item.Title == "Retention decision");
        Assert.Contains(items, item => item.Kind == "Release" && item.Title == "Retention release");
        Assert.Contains(items, item => item.Kind == "Report" && item.Title == "Retention report");
    }

    [Fact]
    public async Task Search_RejectsActorWithoutProjectMembership()
    {
        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null,
            _projectId, _orgId, ApiTokenCapability.None);

        var result = await Handler().HandleAsync(
            new SearchProjectCommand(new SearchProjectRequest(_projectId, "retention"), outsider),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task Search_IsBoundToRequestedProject()
    {
        var another = Project.Create("Another project", "retention is also mentioned here", _orgId);
        _db.Projects.Add(another);
        var otherTask = TaskItem.Create("Other project task", another.Id, description: "retention details");
        _db.Tasks.Add(otherTask);
        _db.SaveChanges();

        var result = await Handler().HandleAsync(
            new SearchProjectCommand(new SearchProjectRequest(_projectId, "retention"), Actor()),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain(result.Value!.Items, item => item.Title == "Other project task");
    }

    [Fact]
    public async Task Search_DeniesProjectInTrash()
    {
        var project = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == _projectId, TestContext.Current.CancellationToken);
        project.SoftDelete(DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await Handler().HandleAsync(
            new SearchProjectCommand(new SearchProjectRequest(_projectId, "retention"), Actor()),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task Search_EnforcesQueryAndResultBounds()
    {
        var shortQuery = await Handler().HandleAsync(
            new SearchProjectCommand(new SearchProjectRequest(_projectId, "x"), Actor()),
            TestContext.Current.CancellationToken);
        Assert.False(shortQuery.Success);
        Assert.Equal(ErrorKind.Validation, shortQuery.Kind);

        var limited = await Handler().HandleAsync(
            new SearchProjectCommand(new SearchProjectRequest(_projectId, "retention", 2), Actor()),
            TestContext.Current.CancellationToken);
        Assert.True(limited.Success, limited.Error);
        Assert.Equal(2, limited.Value!.Items.Count);
        Assert.True(limited.Value.Truncated);
    }
}
