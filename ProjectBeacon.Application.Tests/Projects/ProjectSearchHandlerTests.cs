namespace ProjectBeacon.Application.Tests;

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

public sealed class ProjectSearchHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _projectId;
    private readonly Guid _orgId;
    private readonly Guid _userId;
    private readonly ActorContext _actor;

    public ProjectSearchHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Search Org");
        var project = Project.Create("Beacon", "Workspace for the Beacon platform", org.Id);
        project.SetVersionPolicyJson(ProjectVersionPolicyCatalog.Serialize(new ProjectVersionPolicy(
            "SemVer", 3, null, "v{version}", false, [], ReleaseManagementEnabled: true)));
        var otherProject = Project.Create("Other project", null, org.Id);
        var user = User.Create("search-owner", "search-owner@beacon.local", "hash");

        _db.Orgs.Add(org);
        _db.Users.Add(user);
        _db.Projects.AddRange(project, otherProject);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
        _db.SaveChanges();

        _projectId = project.Id;
        _orgId = org.Id;
        _userId = user.Id;
        _actor = new ActorContext(
            ActorType.Human, user.Id, false, null, null,
            project.Id, org.Id, ApiTokenCapability.None);

        _db.Tasks.AddRange(
            TaskItem.Create("Needle task", project.Id, description: "Task description with a unique marker."),
            TaskItem.Create("Other project needle", otherProject.Id, description: "Must not leak into current project."));
        _db.ContextSections.Add(ContextSection.Create(
            "architecture", "Architecture notes", "The needle search marker is documented here.",
            project.Id, ContextScopeType.Project));
        _db.Decisions.Add(Decision.Create(
            "Decision about persistence", "The needle marker appears in decision context.",
            "Use bounded project queries.", project.Id));
        _db.Releases.Add(Release.Create(
            "Release 2.0", "Needle release notes", project.Id, "2.0.0", "main", 1));
        _db.Reports.Add(Report.Create(
            "Quality report", "This report contains the needle marker.",
            "{}", project.Id, "user", user.Id.ToString("D")));
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Search_FindsAllSupportedProjectContentKinds_AndNeverReturnsOtherProjects()
    {
        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, "needle", 20), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(5, result.Value!.Count);
        Assert.Contains(result.Value, item => item.Kind == ProjectSearchResultKind.Task && item.Href == $"/task/{item.Id}");
        Assert.Equal(ProjectSearchTimestampKind.Created, result.Value.Single(item => item.Kind == ProjectSearchResultKind.Task).TimestampKind);
        Assert.Equal(ProjectSearchTimestampKind.Updated, result.Value.Single(item => item.Kind == ProjectSearchResultKind.Context).TimestampKind);
        Assert.Equal(ProjectSearchTimestampKind.Created, result.Value.Single(item => item.Kind == ProjectSearchResultKind.Decision).TimestampKind);
        Assert.Equal(ProjectSearchTimestampKind.Created, result.Value.Single(item => item.Kind == ProjectSearchResultKind.Report).TimestampKind);
        Assert.Contains(result.Value, item => item.Kind == ProjectSearchResultKind.Context);
        Assert.Contains(result.Value, item => item.Kind == ProjectSearchResultKind.Decision);
        Assert.Contains(result.Value, item => item.Kind == ProjectSearchResultKind.Release);
        Assert.Contains(result.Value, item => item.Kind == ProjectSearchResultKind.Report);
        Assert.DoesNotContain(result.Value, item => item.Title == "Other project needle");
        Assert.All(result.Value, item => Assert.False(string.IsNullOrWhiteSpace(item.Snippet)));
    }


    [Fact]
    public async Task Search_RanksTitleMatchesBeforeNewerContentMatches()
    {
        var titleMatch = TaskItem.Create(
            "ranktarget title match", _projectId, description: "Older title match.");
        var contentMatch = TaskItem.Create(
            "Recent unrelated task", _projectId, description: "ranktarget appears only in this description.");
        _db.Tasks.AddRange(titleMatch, contentMatch);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _db.Entry(titleMatch).Property(item => item.CreatedAt).CurrentValue = DateTime.UtcNow.AddDays(-2);
        _db.Entry(contentMatch).Property(item => item.CreatedAt).CurrentValue = DateTime.UtcNow;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());
        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, "ranktarget", 1), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var only = Assert.Single(result.Value!);
        Assert.Equal(titleMatch.Id, only.Id);
        Assert.Equal(ProjectSearchResultKind.Task, only.Kind);
    }

    [Fact]
    public async Task Search_DoesNotExposeReleasesWhenReleaseManagementIsDisabled()
    {
        var project = _db.Projects.Single(item => item.Id == _projectId);
        project.SetVersionPolicyJson(ProjectVersionPolicyDefaults.Json);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, "needle", 20), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain(result.Value!, item => item.Kind == ProjectSearchResultKind.Release);
        Assert.Contains(result.Value!, item => item.Kind == ProjectSearchResultKind.Task);
        Assert.Contains(result.Value!, item => item.Kind == ProjectSearchResultKind.Context);
        Assert.Contains(result.Value!, item => item.Kind == ProjectSearchResultKind.Decision);
        Assert.Contains(result.Value!, item => item.Kind == ProjectSearchResultKind.Report);
    }

    [Fact]
    public async Task Search_RejectsQueryLongerThan120Characters()
    {
        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, new string('x', 121)), _actor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Validation, result.Kind);
    }

    [Fact]
    public async Task Search_RejectsUserWithoutProjectAccess()
    {
        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null,
            _projectId, _orgId, ApiTokenCapability.None);
        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, "needle"), outsider),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("   ")]
    public async Task Search_RequiresAtLeastTwoCharacters(string query)
    {
        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, query), _actor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Validation, result.Kind);
    }

    [Fact]
    public async Task Search_NeverReturnsMoreThan50Results()
    {
        _db.Tasks.AddRange(Enumerable.Range(1, 60).Select(index =>
            TaskItem.Create($"Needle extra task {index}", _projectId, description: "needle")));
        _db.SaveChanges();

        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, "needle", 1000), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(50, result.Value!.Count);
    }

    [Fact]
    public async Task Search_ClampsTheResultLimit()
    {
        var handler = new ProjectSearchHandler(
            HandlerSqlite.Factory(_connection), new AuthorizationService());

        var result = await handler.HandleAsync(
            new ProjectSearchCommand(new ProjectSearchRequest(_projectId, "needle", 0), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Single(result.Value!);
    }
}
