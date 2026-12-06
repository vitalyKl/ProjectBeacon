namespace ProjectBeacon.Application.Tests.Context;

using Application.Authorization;
using Application.Common;
using Application.Context;
using Domain.Entities.Context;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Tests;

public sealed class ExportAgentsMdHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _orgId;
    private readonly Guid _projectId;
    private readonly Guid _userId;
    private readonly ActorContext _actor;

    public ExportAgentsMdHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Export Org", null);
        var user = User.Create("export-owner", "export-owner@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(user);
        _db.SaveChanges();

        _orgId = org.Id;
        _userId = user.Id;
        var project = Project.Create("Export Project", null, _orgId);
        _db.Projects.Add(project);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
        _db.SaveChanges();

        _projectId = project.Id;
        _actor = new ActorContext(
            ActorType.Human, _userId, false, null, null,
            _projectId, _orgId, ApiTokenCapability.None);
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private Guid CreateRepoProject(string name)
    {
        var repo = Project.Create(name, null, _orgId);
        _db.Projects.Add(repo);
        _db.SaveChanges();
        return repo.Id;
    }

    private void AddReviewed(params ContextSection[] sections)
    {
        foreach (var section in sections)
            section.MarkReviewed(_userId.ToString("D"));
        _db.ContextSections.AddRange(sections);
    }

    private ExportAgentsMdHandler Handler() =>
        new(HandlerSqlite.Factory(_connection), new AuthorizationService());

    [Fact]
    public async Task Export_ProjectScope_ExcludesRepoPathAndTaskSections()
    {
        var repoId = CreateRepoProject("Repository");
        var task = TaskItem.Create("Task", _projectId);
        _db.Tasks.Add(task);
        AddReviewed(
            ContextSection.Create("goals", "Goals", "Project guidance", _projectId, ContextScopeType.Project),
            ContextSection.Create("repo", "Repo", "Repository-only guidance", _projectId,
                ContextScopeType.Repo, repoId: repoId),
            ContextSection.Create("path", "Path", "Path-only guidance", _projectId,
                ContextScopeType.Path, repoId: repoId, path: "src/api"),
            ContextSection.Create("task", "Task", "Task-only guidance", _projectId,
                ContextScopeType.Task, taskId: task.Id));
        var pendingDraft = ContextSection.Create(
            "pending", "Pending", "Unapproved draft must not be exported.", _projectId,
            ContextScopeType.Project, updatedByType: "agent", updatedById: "actor-1");
        _db.ContextSections.Add(pendingDraft);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await Handler().HandleAsync(
            new ExportAgentsMdCommand(new ExportAgentsMdRequest(_projectId, null, null), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Project guidance", result.Value);
        Assert.DoesNotContain("Repository-only guidance", result.Value);
        Assert.DoesNotContain("Path-only guidance", result.Value);
        Assert.DoesNotContain("Task-only guidance", result.Value);
        Assert.DoesNotContain("Unapproved draft must not be exported.", result.Value);
        Assert.Contains("scope: project", result.Value);
    }

    [Fact]
    public async Task Export_RepoScope_IncludesProjectFallbackAndSelectedRepoOnly()
    {
        var selectedRepo = CreateRepoProject("Selected repository");
        var otherRepo = CreateRepoProject("Other repository");
        AddReviewed(
            ContextSection.Create("goals", "Goals", "Shared project guidance", _projectId, ContextScopeType.Project),
            ContextSection.Create("architecture", "Architecture", "Selected repository guidance", _projectId,
                ContextScopeType.Repo, repoId: selectedRepo),
            ContextSection.Create("commands", "Commands", "Other repository guidance", _projectId,
                ContextScopeType.Repo, repoId: otherRepo),
            ContextSection.Create("path", "Path", "Nested path guidance", _projectId,
                ContextScopeType.Path, repoId: selectedRepo, path: "src/api"));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await Handler().HandleAsync(
            new ExportAgentsMdCommand(new ExportAgentsMdRequest(_projectId, selectedRepo, null), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Shared project guidance", result.Value);
        Assert.Contains("Selected repository guidance", result.Value);
        Assert.DoesNotContain("Other repository guidance", result.Value);
        Assert.DoesNotContain("Nested path guidance", result.Value);
        Assert.Contains("scope: repo", result.Value);
        Assert.Contains($"repo-id: \"{selectedRepo:D}\"", result.Value);
    }

    [Fact]
    public async Task Export_PathScope_IncludesAncestorsAndDeepestOverrideOnly()
    {
        var repoId = CreateRepoProject("Path repository");
        AddReviewed(
            ContextSection.Create("ownership", "Ownership", "Project ownership", _projectId, ContextScopeType.Project),
            ContextSection.Create("ownership", "Ownership", "Repo ownership", _projectId,
                ContextScopeType.Repo, repoId: repoId),
            ContextSection.Create("ownership", "Ownership", "Source ownership", _projectId,
                ContextScopeType.Path, repoId: repoId, path: "src"),
            ContextSection.Create("ownership", "Ownership", "API ownership", _projectId,
                ContextScopeType.Path, repoId: repoId, path: "src/api"),
            ContextSection.Create("ownership", "Ownership", "Sibling ownership", _projectId,
                ContextScopeType.Path, repoId: repoId, path: "src/api2"),
            ContextSection.Create("task", "Task", "Task-only guidance", _projectId,
                ContextScopeType.Task, taskId: Guid.NewGuid()));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await Handler().HandleAsync(
            new ExportAgentsMdCommand(new ExportAgentsMdRequest(
                _projectId, repoId, "src/api/Controller.cs"), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("API ownership", result.Value);
        Assert.DoesNotContain("Project ownership", result.Value);
        Assert.DoesNotContain("Repo ownership", result.Value);
        Assert.DoesNotContain("Source ownership", result.Value);
        Assert.DoesNotContain("Sibling ownership", result.Value);
        Assert.DoesNotContain("Task-only guidance", result.Value);
        Assert.Contains("scope: path", result.Value);
        Assert.Contains("path: \"src/api/Controller.cs\"", result.Value);
    }

    [Fact]
    public async Task Export_UsesSameNativeOverImportedPrecedenceAsCompiler()
    {
        var repoId = CreateRepoProject("Merge repository");
        AddReviewed(
            ContextSection.Create("goals", "Goals", "Imported project guidance", _projectId,
                ContextScopeType.Project, source: ContextSource.ImportedAgentsMd, sourcePath: "AGENTS.md"),
            ContextSection.Create("goals", "Goals", "Native project guidance", _projectId,
                ContextScopeType.Project, source: ContextSource.Native),
            ContextSection.Create("agents", "AGENTS", "API imported guidance", _projectId,
                ContextScopeType.Repo, repoId: repoId, source: ContextSource.ImportedAgentsMd,
                sourcePath: "services/api/AGENTS.md"),
            ContextSection.Create("agents", "AGENTS", "Worker imported guidance", _projectId,
                ContextScopeType.Repo, repoId: repoId, source: ContextSource.ImportedAgentsMd,
                sourcePath: "services/worker/AGENTS.md"));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await Handler().HandleAsync(
            new ExportAgentsMdCommand(new ExportAgentsMdRequest(_projectId, repoId, null), _actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Native project guidance", result.Value);
        Assert.DoesNotContain("Imported project guidance", result.Value);
        Assert.Contains("API imported guidance", result.Value);
        Assert.Contains("Worker imported guidance", result.Value);
    }

    [Fact]
    public async Task Export_RejectsPathWithoutRepo_AndRepoOutsideOrganization()
    {
        var foreignOrg = Org.Create("Foreign Org", null);
        _db.Orgs.Add(foreignOrg);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var foreignRepo = Project.Create("Foreign repository", null, foreignOrg.Id);
        _db.Projects.Add(foreignRepo);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var pathWithoutRepo = await Handler().HandleAsync(
            new ExportAgentsMdCommand(new ExportAgentsMdRequest(_projectId, null, "src/api"), _actor),
            TestContext.Current.CancellationToken);
        Assert.False(pathWithoutRepo.Success);
        Assert.Equal(ErrorKind.Validation, pathWithoutRepo.Kind);

        var foreign = await Handler().HandleAsync(
            new ExportAgentsMdCommand(new ExportAgentsMdRequest(_projectId, foreignRepo.Id, null), _actor),
            TestContext.Current.CancellationToken);
        Assert.False(foreign.Success);
        Assert.Equal(ErrorKind.NotFound, foreign.Kind);
    }
}
