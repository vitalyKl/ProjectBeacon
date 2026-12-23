namespace ProjectBeacon.Application.Tests.Context;

using Application.Common;
using Application.Authorization;
using Application.Context;
using Domain.Common;
using Domain.Entities.Context;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Tests;

public sealed class CompileBriefTests : IDisposable
{
    private readonly BeaconDbContext _db;
    private readonly SqliteConnection _connection;
    private readonly IDisposable _unscoped;
    private Guid _orgId;
    private Guid _projectId;
    private Guid _userId;

    public CompileBriefTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Test Org", null);
        var user = User.Create("compile-brief-user", "compile-brief@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(user);
        _db.SaveChanges();
        _orgId = org.Id;
        _userId = user.Id;

        var project = Project.Create("Test Project", null, _orgId);
        _db.Projects.Add(project);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
        _db.SaveChanges();
        _projectId = project.Id;
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Close();
        _connection.Dispose();
    }

    [Fact]
    public async Task UpsertContextNode_HumanNativeCreateIsReviewedAndImmediatelyCompiled()
    {
        var actor = TestActorFactory.MemberFor(_projectId, _userId);
        var created = await new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new UpsertContextNodeCommand(
                new UpsertContextNodeRequest(
                    _projectId, "Human guidance", "Approved human-authored guidance.", "human_guidance",
                    ContextScopeType.Project, null, null, null, null, ContextSource.Native, null),
                actor), TestContext.Current.CancellationToken);

        Assert.True(created.Success, created.Error);
        Assert.Equal(ContextReviewState.Reviewed, created.Value!.ReviewState);
        Assert.Equal(1, created.Value.Revision);

        var compiled = await new CompileBriefHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CompileBriefCommand(
                new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false),
                actor), TestContext.Current.CancellationToken);

        Assert.True(compiled.Success, compiled.Error);
        Assert.Contains("Approved human-authored guidance.", compiled.Value!.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_IncludesProjectLevelSection()
    {
        AddSection("goals", "Goals", "Build a great product");

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("## Goals", result.Value!.BriefMarkdown);
        Assert.Contains("Build a great product", result.Value!.BriefMarkdown);
        Assert.True(result.Value!.TokenEstimate > 0);
        Assert.False(result.Value!.BudgetOverflow);
    }

    [Fact]
    public async Task CompileBrief_NeverDropsSecuritySection()
    {
        AddSection("security", "Security", "No hardcoded passwords");
        AddSection("goals", "Goals " + new string('x', 8000), "Build something " + new string('y', 8000));

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 40, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("## Security", result.Value!.BriefMarkdown);
        Assert.Contains("## Tools for this task", result.Value!.BriefMarkdown);
        Assert.Contains("`claim_task`", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("## Goals", result.Value!.BriefMarkdown);
        Assert.Contains("goals", result.Value!.DroppedSections);
        Assert.True(result.Value!.BudgetOverflow);
    }

    [Fact]
    public async Task CompileBrief_DropsLowPrioritySections_WhenBudgetExceeded()
    {
        AddSection("non_goals", "Non-Goals", "Not building a spaceship");
        AddSection("security", "Security", "No passwords in code");
        AddSection("definition_of_done", "Definition Of Done", "Tests pass and code reviewed");
        AddSection("goals", "Goals", "Ship features");
        AddSection("architecture", "Architecture", "Clean architecture");

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 15, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("## Non-Goals", result.Value!.BriefMarkdown);
        Assert.Contains("## Security", result.Value!.BriefMarkdown);
        Assert.Contains("## Definition Of Done", result.Value!.BriefMarkdown);
        Assert.True(result.Value!.BudgetOverflow);
        Assert.Contains("goals", result.Value!.DroppedSections.Select(s => s.ToLower()));
    }

    [Fact]
    public async Task CompileBrief_MoreSpecificRepoScopeOverridesProjectScope()
    {
        var repoId = CreateRepoProject("Repository");
        AddSectionWithScope(ContextScopeType.Project, "goals", "Goals", "Project goals");
        AddSectionWithScope(ContextScopeType.Repo, "goals", "Goals", "Repository goals", repoId: repoId);

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(
            new CompileBriefRequest(_projectId, repoId, null, null, 8000, false, false, false),
            TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Repository goals", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("Project goals", result.Value.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_IncludesOnlySelectedRepoAndApplicablePathAndTaskScopes()
    {
        var selectedRepoId = CreateRepoProject("Selected repository");
        var otherRepoId = CreateRepoProject("Other repository");
        var selectedTask = TaskItem.Create("Selected task", _projectId);
        var otherTask = TaskItem.Create("Other task", _projectId);
        _db.Tasks.AddRange(selectedTask, otherTask);
        _db.ContextSections.AddRange(
            ContextSection.Create("project", "Project", "Project-level context", _projectId, ContextScopeType.Project),
            ContextSection.Create("selected-repo", "Selected repo", "Selected repository context", _projectId,
                ContextScopeType.Repo, repoId: selectedRepoId),
            ContextSection.Create("other-repo", "Other repo", "Other repository context", _projectId,
                ContextScopeType.Repo, repoId: otherRepoId),
            ContextSection.Create("path-parent", "Parent path", "Parent path context", _projectId,
                ContextScopeType.Path, repoId: selectedRepoId, path: "src"),
            ContextSection.Create("path-api", "API path", "API path context", _projectId,
                ContextScopeType.Path, repoId: selectedRepoId, path: "src/api"),
            ContextSection.Create("path-sibling", "Sibling path", "Sibling path context", _projectId,
                ContextScopeType.Path, repoId: selectedRepoId, path: "src/api2"),
            ContextSection.Create("task-selected", "Selected task context", "Selected task-only context", _projectId,
                ContextScopeType.Task, taskId: selectedTask.Id),
            ContextSection.Create("task-other", "Other task context", "Other task-only context", _projectId,
                ContextScopeType.Task, taskId: otherTask.Id));
        MarkContextSectionsReviewed();
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var actor = TestActorFactory.MemberFor(_projectId, _userId);

        var projectOnly = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), actor),
            TestContext.Current.CancellationToken);
        Assert.True(projectOnly.Success, projectOnly.Error);
        Assert.Contains("Project-level context", projectOnly.Value!.BriefMarkdown);
        Assert.DoesNotContain("Selected repository context", projectOnly.Value.BriefMarkdown);
        Assert.DoesNotContain("Selected task-only context", projectOnly.Value.BriefMarkdown);

        var repoOnly = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, selectedRepoId, null, null, 8000, false, false, false), actor),
            TestContext.Current.CancellationToken);
        Assert.True(repoOnly.Success, repoOnly.Error);
        Assert.Contains("Project-level context", repoOnly.Value!.BriefMarkdown);
        Assert.Contains("Selected repository context", repoOnly.Value.BriefMarkdown);
        Assert.DoesNotContain("Other repository context", repoOnly.Value.BriefMarkdown);
        Assert.DoesNotContain("Parent path context", repoOnly.Value.BriefMarkdown);

        var pathTarget = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, selectedRepoId, "src/api/Controller.cs", null, 8000, false, false, false), actor),
            TestContext.Current.CancellationToken);
        Assert.True(pathTarget.Success, pathTarget.Error);
        Assert.Contains("Parent path context", pathTarget.Value!.BriefMarkdown);
        Assert.Contains("API path context", pathTarget.Value.BriefMarkdown);
        Assert.DoesNotContain("Sibling path context", pathTarget.Value.BriefMarkdown);
        Assert.DoesNotContain("Selected task-only context", pathTarget.Value.BriefMarkdown);

        var taskTarget = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, selectedRepoId, "src/api/Controller.cs", selectedTask.Id, 8000, false, false, false), actor),
            TestContext.Current.CancellationToken);
        Assert.True(taskTarget.Success, taskTarget.Error);
        Assert.Contains("Selected task-only context", taskTarget.Value!.BriefMarkdown);
        Assert.DoesNotContain("Other task-only context", taskTarget.Value.BriefMarkdown);

        var selectedTaskNode = await _db.ContextSections.SingleAsync(
            section => section.SectionId == "task-selected", TestContext.Current.CancellationToken);
        var otherTaskNode = await _db.ContextSections.SingleAsync(
            section => section.SectionId == "task-other", TestContext.Current.CancellationToken);
        var taskRevision = await _db.ContextRevisions.SingleAsync(
            revision => revision.Id == Guid.Parse(taskTarget.Value.RevisionId),
            TestContext.Current.CancellationToken);
        Assert.Contains(selectedTaskNode.Id, taskRevision.SourceNodeIds);
        Assert.DoesNotContain(otherTaskNode.Id, taskRevision.SourceNodeIds);
    }

    [Fact]
    public async Task CompileBrief_MostSpecificApplicableScopeWinsForSameSection()
    {
        var repoId = CreateRepoProject("Specificity repository");
        var task = TaskItem.Create("Specificity task", _projectId);
        _db.Tasks.Add(task);
        _db.ContextSections.AddRange(
            ContextSection.Create("ownership", "Ownership", "Project ownership", _projectId, ContextScopeType.Project),
            ContextSection.Create("ownership", "Ownership", "Repo ownership", _projectId, ContextScopeType.Repo, repoId: repoId),
            ContextSection.Create("ownership", "Ownership", "Source ownership", _projectId, ContextScopeType.Path, repoId: repoId, path: "src"),
            ContextSection.Create("ownership", "Ownership", "API ownership", _projectId, ContextScopeType.Path, repoId: repoId, path: "src/api"),
            ContextSection.Create("ownership", "Ownership", "Task ownership", _projectId, ContextScopeType.Task, taskId: task.Id));
        MarkContextSectionsReviewed();
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var actor = TestActorFactory.MemberFor(_projectId, _userId);

        var pathResult = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, repoId, "src/api/Controller.cs", null, 8000, false, false, false), actor),
            TestContext.Current.CancellationToken);
        Assert.True(pathResult.Success, pathResult.Error);
        Assert.Contains("API ownership", pathResult.Value!.BriefMarkdown);
        Assert.DoesNotContain("Repo ownership", pathResult.Value.BriefMarkdown);
        Assert.DoesNotContain("Source ownership", pathResult.Value.BriefMarkdown);
        Assert.DoesNotContain("Project ownership", pathResult.Value.BriefMarkdown);

        var taskResult = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, repoId, "src/api/Controller.cs", task.Id, 8000, false, false, false), actor),
            TestContext.Current.CancellationToken);
        Assert.True(taskResult.Success, taskResult.Error);
        Assert.Contains("Task ownership", taskResult.Value!.BriefMarkdown);
        Assert.DoesNotContain("API ownership", taskResult.Value.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_RejectsPathTargetWithoutRepository()
    {
        var result = await new CompileBriefHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CompileBriefCommand(
                new CompileBriefRequest(_projectId, null, "src/api", null, 8000, false, false, false),
                TestActorFactory.MemberFor(_projectId, _userId)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Validation, result.Kind);
    }

    [Fact]
    public async Task UpsertContextNode_RejectsInconsistentScopeLocators()
    {
        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var actor = TestActorFactory.MemberFor(_projectId, _userId);
        var invalidRequests = new[]
        {
            new UpsertContextNodeRequest(_projectId, "Bad project scope", "Body", null,
                ContextScopeType.Project, null, Guid.NewGuid(), null, null, ContextSource.Native, null),
            new UpsertContextNodeRequest(_projectId, "Bad repo scope", "Body", null,
                ContextScopeType.Repo, null, null, null, null, ContextSource.Native, null),
            new UpsertContextNodeRequest(_projectId, "Bad path scope", "Body", null,
                ContextScopeType.Path, null, null, null, "src", ContextSource.Native, null),
            new UpsertContextNodeRequest(_projectId, "Bad task scope", "Body", null,
                ContextScopeType.Task, null, null, null, null, ContextSource.Native, null)
        };

        foreach (var request in invalidRequests)
        {
            var result = await handler.HandleAsync(
                new UpsertContextNodeCommand(request, actor),
                TestContext.Current.CancellationToken);
            Assert.False(result.Success);
            Assert.Equal(ErrorKind.Validation, result.Kind);
        }

        Assert.Empty(await _db.ContextSections.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertContextNode_AcceptsValidRepoPathAndTaskScopes()
    {
        var repoId = CreateRepoProject("Valid repository");
        var task = TaskItem.Create("Valid task", _projectId);
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var actor = TestActorFactory.MemberFor(_projectId, _userId);

        var repoResult = await handler.HandleAsync(new UpsertContextNodeCommand(
            new UpsertContextNodeRequest(_projectId, "Repo guidance", "Repository body", null,
                ContextScopeType.Repo, null, repoId, null, null, ContextSource.Native, null),
            actor), TestContext.Current.CancellationToken);
        Assert.True(repoResult.Success, repoResult.Error);
        Assert.Equal(repoId, repoResult.Value!.RepoId);

        var pathResult = await handler.HandleAsync(new UpsertContextNodeCommand(
            new UpsertContextNodeRequest(_projectId, "Path guidance", "Path body", null,
                ContextScopeType.Path, null, repoId, null, @"src\api\", ContextSource.Native, null),
            actor), TestContext.Current.CancellationToken);
        Assert.True(pathResult.Success, pathResult.Error);
        Assert.Equal("src/api", pathResult.Value!.Path);
        Assert.Equal(repoId, pathResult.Value.RepoId);

        var taskResult = await handler.HandleAsync(new UpsertContextNodeCommand(
            new UpsertContextNodeRequest(_projectId, "Task guidance", "Task body", null,
                ContextScopeType.Task, null, null, task.Id, null, ContextSource.Native, null),
            actor), TestContext.Current.CancellationToken);
        Assert.True(taskResult.Success, taskResult.Error);
        Assert.Equal(task.Id, taskResult.Value!.TaskId);
    }

    [Fact]
    public async Task UpsertContextNode_RejectsRepoOutsideOrganizationAndTaskOutsideProject()
    {
        var foreignOrg = Org.Create("Foreign Org", null);
        _db.Orgs.Add(foreignOrg);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var foreignProject = Project.Create("Foreign Project", null, foreignOrg.Id);
        var sameOrgOtherProject = Project.Create("Other Project", null, _orgId);
        _db.Projects.AddRange(foreignProject, sameOrgOtherProject);
        var foreignTask = TaskItem.Create("Foreign task", sameOrgOtherProject.Id);
        _db.Tasks.Add(foreignTask);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var actor = TestActorFactory.MemberFor(_projectId, _userId);
        var foreignRepo = await handler.HandleAsync(new UpsertContextNodeCommand(
            new UpsertContextNodeRequest(_projectId, "Foreign repo", "Body", null,
                ContextScopeType.Repo, null, foreignProject.Id, null, null, ContextSource.Native, null),
            actor), TestContext.Current.CancellationToken);
        Assert.False(foreignRepo.Success);
        Assert.Equal(ErrorKind.NotFound, foreignRepo.Kind);

        var foreignTaskResult = await handler.HandleAsync(new UpsertContextNodeCommand(
            new UpsertContextNodeRequest(_projectId, "Foreign task", "Body", null,
                ContextScopeType.Task, null, null, foreignTask.Id, null, ContextSource.Native, null),
            actor), TestContext.Current.CancellationToken);
        Assert.False(foreignTaskResult.Success);
        Assert.Equal(ErrorKind.NotFound, foreignTaskResult.Kind);
        Assert.Empty(await _db.ContextSections.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompileBrief_PreservesSameNamedImportedFilesFromDifferentPaths()
    {
        _db.ContextSections.AddRange(
            ContextSection.Create(
                "agents", "AGENTS", "API-specific guidance.", _projectId, ContextScopeType.Project,
                source: ContextSource.ImportedAgentsMd, sourcePath: "services/api/AGENTS.md"),
            ContextSection.Create(
                "agents", "AGENTS", "Worker-specific guidance.", _projectId, ContextScopeType.Project,
                source: ContextSource.ImportedAgentsMd, sourcePath: "services/worker/AGENTS.md"));
        MarkContextSectionsReviewed();
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new CompileBriefHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CompileBriefCommand(
                new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("API-specific guidance.", result.Value!.BriefMarkdown);
        Assert.Contains("Worker-specific guidance.", result.Value.BriefMarkdown);
        Assert.Equal(2, result.Value.BriefMarkdown.Split("## AGENTS", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task CompileBrief_PrefersNativeContentOverImportedSameNamedSections()
    {
        _db.ContextSections.AddRange(
            ContextSection.Create(
                "agents", "AGENTS", "Beacon-authored guidance.", _projectId, ContextScopeType.Project,
                source: ContextSource.Native, updatedByType: "user", updatedById: "user-1"),
            ContextSection.Create(
                "agents", "AGENTS", "Imported repository guidance.", _projectId, ContextScopeType.Project,
                source: ContextSource.ImportedAgentsMd, sourcePath: "repo/AGENTS.md"));
        MarkContextSectionsReviewed();
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new CompileBriefHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CompileBriefCommand(
                new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Beacon-authored guidance.", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("Imported repository guidance.", result.Value.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_StoresRevisionInDatabase()
    {
        AddSection("goals", "Goals", "Test goals");

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.NotEmpty(result.Value!.RevisionId);
        Assert.NotEmpty(result.Value!.CompiledHash);

        var revision = await _db.ContextRevisions.FirstOrDefaultAsync(r => r.ProjectId == _projectId, TestContext.Current.CancellationToken);
        Assert.NotNull(revision);
        Assert.Equal(result.Value!.CompiledHash, revision.CompiledHash);
        Assert.Contains("Goals", revision.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_GeneratesConsistentHash()
    {
        AddSection("goals", "Goals", "Consistent test");

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command1 = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));
        var result1 = await handler.HandleAsync(command1, TestContext.Current.CancellationToken);

        var command2 = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));
        var result2 = await handler.HandleAsync(command2, TestContext.Current.CancellationToken);

        Assert.Equal(result1.Value!.CompiledHash, result2.Value!.CompiledHash);
    }

    [Fact]
    public async Task UpsertContextNode_CreatesNewSection()
    {
        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var command = new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId,
            "Goals",
            "Build something great",
            "goals",
            ContextScopeType.Project,
            null,
            null,
            null,
            null,
            ContextSource.Native,
            null), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("Goals", result.Value!.Title);
        Assert.Equal("Build something great", result.Value!.BodyMarkdown);

        var section = await _db.ContextSections.FirstOrDefaultAsync(s => s.Id == result.Value!.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(section);
        Assert.Equal("goals", section.SectionId);
    }

    [Fact]
    public async Task UpsertContextDraft_IsIdempotentForItsAuthorAndProtectsOtherAuthors()
    {
        var task = TaskItem.Create("Create the project knowledge draft.", _projectId);
        var subtask = Subtask.Create(
            "Create and maintain a reviewable project knowledge draft.",
            task.Id,
            _projectId,
            allowedMcpTools: [McpToolNames.ContextCreateDraft],
            profileKey: "knowledge-curator");
        subtask.Start();
        var session = PipelineSession.Create(
            task.Id,
            _projectId,
            PipelineRole.Actor,
            "Create the project knowledge draft.",
            subtask.Id);
        session.Launch();
        _db.Tasks.Add(task);
        _db.Subtasks.Add(subtask);
        _db.PipelineSessions.Add(session);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var agent = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, _orgId,
            ApiTokenCapability.ContextRead | ApiTokenCapability.SessionDrive,
            PipelineRole: PipelineRole.Actor,
            PipelineTaskId: task.Id,
            PipelineSubtaskId: subtask.Id,
            PipelineSessionId: session.Id);
        UpsertContextNodeCommand Command(string body, int? expectedRevision = null) => new(
            new UpsertContextNodeRequest(
                _projectId, "Goals", body, "goals", ContextScopeType.Project,
                null, null, null, null, ContextSource.Native, "task/123", expectedRevision),
            agent);

        var created = await handler.HandleDraftAsync(Command("Initial draft"), "subtask-one",
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal(ContextReviewState.NeedsReview, created.Value!.ReviewState);
        Assert.Equal("agent", created.Value.UpdatedByType);
        Assert.Equal("subtask-one", created.Value.UpdatedById);

        var retry = await handler.HandleDraftAsync(Command("Updated draft", created.Value!.Revision), "subtask-one",
            TestContext.Current.CancellationToken);
        Assert.True(retry.Success, retry.Error);
        Assert.Equal(created.Value.Id, retry.Value!.Id);
        Assert.Equal("Updated draft", retry.Value.BodyMarkdown);
        Assert.Equal(ContextReviewState.NeedsReview, retry.Value.ReviewState);

        var otherAuthor = await handler.HandleDraftAsync(Command("Overwrite attempt"), "subtask-two",
            TestContext.Current.CancellationToken);
        Assert.False(otherAuthor.Success);
        Assert.Equal(ErrorKind.Forbidden, otherAuthor.Kind);
        Assert.Equal("Updated draft", (await _db.ContextSections.SingleAsync(
            section => section.Id == created.Value.Id, TestContext.Current.CancellationToken)).BodyMarkdown);
    }

    [Fact]
    public async Task UpsertContextDraft_RequiresProjectBoundContextReadActor()
    {
        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        UpsertContextNodeCommand Command(ActorContext actor) => new(
            new UpsertContextNodeRequest(
                _projectId, "Draft", "Draft body", "draft", ContextScopeType.Project,
                null, null, null, null, ContextSource.Native, null),
            actor);

        var unbound = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            Guid.NewGuid(), null, ApiTokenCapability.ContextRead);
        var missingCapability = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.TaskRead);
        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null,
            _projectId, null, ApiTokenCapability.None);

        foreach (var actor in new[] { unbound, missingCapability, outsider })
        {
            var denied = await handler.HandleDraftAsync(
                Command(actor), "actor-subtask", TestContext.Current.CancellationToken);
            Assert.False(denied.Success);
            Assert.Equal(ErrorKind.Forbidden, denied.Kind);
        }

        Assert.Empty(await _db.ContextSections.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertReviewedContext_RequiresHumanProjectMembership()
    {
        var outsider = new ActorContext(
            ActorType.Human, Guid.NewGuid(), false, null, null,
            _projectId, null, ApiTokenCapability.None);
        var command = new UpsertContextNodeCommand(
            new UpsertContextNodeRequest(
                _projectId, "Reviewed", "New text", "reviewed", ContextScopeType.Project,
                null, null, null, null, ContextSource.Native, null),
            outsider);

        var result = await new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Empty(await _db.ContextSections.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertContextNode_UpdatesExistingSection()
    {
        var upsertHandler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));

        var created = await upsertHandler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId,
            "Goals",
            "Original text",
            "goals",
            ContextScopeType.Project,
            null,
            null,
            null,
            null,
            ContextSource.Native,
            null), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        var updateCommand = new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId,
            "Goals",
            "Updated text",
            "goals",
            ContextScopeType.Project,
            null,
            null,
            null,
            null,
            ContextSource.Native,
            null,
            created.Value!.Revision), TestActorFactory.MemberFor(_projectId, _userId));

        var updateResult = await upsertHandler.HandleAsync(updateCommand, TestContext.Current.CancellationToken);

        Assert.True(updateResult.Success);
        Assert.Equal("Updated text", updateResult.Value!.BodyMarkdown);
        Assert.Equal(2, updateResult.Value.Revision);
    }

    [Fact]
    public async Task UpsertContextNode_RejectsStaleExpectedRevision()
    {
        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var created = await handler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId, "Goals", "Initial", "goals", ContextScopeType.Project,
            null, null, null, null, ContextSource.Native, null), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var updated = await handler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId, "Goals", "First update", "goals", ContextScopeType.Project,
            null, null, null, null, ContextSource.Native, null, created.Value!.Revision), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);
        Assert.True(updated.Success, updated.Error);

        var stale = await handler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId, "Goals", "Stale update", "goals", ContextScopeType.Project,
            null, null, null, null, ContextSource.Native, null, created.Value.Revision), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.False(stale.Success);
        Assert.Equal(ErrorKind.Conflict, stale.Kind);
        Assert.Equal("First update", (await _db.ContextSections.SingleAsync(
            s => s.Id == created.Value.Id, TestContext.Current.CancellationToken)).BodyMarkdown);
        Assert.Equal(2, await _db.ContentVersions.CountAsync(
            v => v.TargetKind == ContentTargetKind.ContextSection && v.TargetId == created.Value.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListContextNodes_ReturnsAllSections()
    {
        var upsertHandler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));

        await upsertHandler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId, "Goals", "Text 1", "goals", ContextScopeType.Project, null, null, null, null, ContextSource.Native, null), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        await upsertHandler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId, "Architecture", "Text 2", "architecture", ContextScopeType.Project, null, null, null, null, ContextSource.Native, null), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        var listHandler = new ListContextNodesHandler(HandlerSqlite.Factory(_connection));
        var command = new ListContextNodesCommand(new ListContextNodesRequest(_projectId), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await listHandler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(2, result.Value!.Count);
    }

    [Fact]
    public async Task DeleteContextNode_RemovesSection()
    {
        var owner = User.Create("context-delete-owner", "context-delete-owner@beacon.local", "hash");
        _db.Users.Add(owner);
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var actor = new ActorContext(
            ActorType.Human, owner.Id, false, null, null,
            _projectId, _orgId, ApiTokenCapability.None);

        var upsertHandler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));

        var createResult = await upsertHandler.HandleAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
            _projectId, "Goals", "Text", "goals", ContextScopeType.Project, null, null, null, null, ContextSource.Native, null), actor), TestContext.Current.CancellationToken);

        var deleteHandler = new DeleteContextNodeHandler(HandlerSqlite.Factory(_connection));
        var command = new DeleteContextNodeCommand(
            new DeleteContextNodeRequest(_projectId, createResult.Value!.Id), actor);

        var result = await deleteHandler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);

        var deleted = await _db.ContextSections.FirstOrDefaultAsync(s => s.Id == createResult.Value.Id, TestContext.Current.CancellationToken);
        Assert.Null(deleted);
        var history = await _db.ContentVersions
            .Where(v => v.TargetKind == ContentTargetKind.ContextSection && v.TargetId == createResult.Value.Id)
            .OrderBy(v => v.Revision)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 1, 2 }, history.Select(v => v.Revision).ToArray());
        Assert.Contains("\"deleted\":true", history[^1].ContentJson);
    }

    [Fact]
    public void Tokenizer_EstimatesAsciiCorrectly()
    {
        var text = "Hello world this is a test";
        var tokens = Tokenizer.EstimateTokens(text);

        Assert.True(tokens > 0);
    }

    [Fact]
    public void Tokenizer_Heuristic_CountsUnicodeAsOneToken()
    {
        var russian = "Привет мир";
        var heuristic = Tokenizer.EstimateHeuristic(russian);
        var real = Tokenizer.CountTokens(russian);
        Assert.Equal(9, heuristic);
        Assert.True(real > 0);
    }

    [Fact]
    public void Tokenizer_SharpTokenDiffersFromHeuristic_OnRuAndEn()
    {
        Assert.Equal("cl100k_base", Tokenizer.TokenizerId);
        var ru = "Определение готовности: тесты должны проходить";
        var en = "Definition of done: tests must pass before merge";
        Assert.NotEqual(Tokenizer.EstimateHeuristic(ru), Tokenizer.CountTokens(ru));
        Assert.True(Tokenizer.CountTokens(ru) > 0);
        Assert.True(Tokenizer.CountTokens(en) > 0);
        Assert.True(Tokenizer.EstimateHeuristic(en) > 0);
    }

    [Fact]
    public async Task CompileBrief_IncludesDecisionConsequences()
    {
        var decision = Decision.Create("Use Postgres", "need a db", "Postgres 16", _projectId, "SQLite tests are not proof");
        decision.Accept();
        _db.Decisions.Add(decision);
        _db.SaveChanges();

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("SQLite tests are not proof", result.Value!.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_DetectsMustMustNotContradiction()
    {
        var must = Constraint.Create("всегда писать тесты", ConstraintKind.Must, _projectId, "src");
        must.Activate();
        var mustNot = Constraint.Create("никогда не писать тесты", ConstraintKind.MustNot, _projectId, "src");
        mustNot.Activate();
        _db.Constraints.AddRange(must, mustNot);
        _db.SaveChanges();

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("conflicting constraints", result.Value!.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_ContextReadTokenRequiresTaskReadForTaskScopedBrief()
    {
        var task = TaskItem.Create("Private task", _projectId);
        task.Update(description: "Task description requires TaskRead.");
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var contextOnly = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.ContextRead);

        var denied = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, task.Id, 8000, false, false, false),
            contextOnly), TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);
        Assert.Empty(await _db.ContextRevisions.ToListAsync(TestContext.Current.CancellationToken));

        var contextOnlyBrief = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false),
            contextOnly), TestContext.Current.CancellationToken);
        Assert.True(contextOnlyBrief.Success, contextOnlyBrief.Error);

        var taskReader = contextOnly with
        {
            Capabilities = ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead
        };
        var allowed = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, task.Id, 8000, false, false, false),
            taskReader), TestContext.Current.CancellationToken);

        Assert.True(allowed.Success, allowed.Error);
        Assert.Contains("Task description requires TaskRead.", allowed.Value!.BriefMarkdown);
    }

    [Fact]
    public async Task CompileBrief_NeverDropsDoDConstraintAndTaskDescription()
    {
        var dod = Constraint.Create("Definition of Done: tests pass", ConstraintKind.Must, _projectId);
        dod.Activate();
        _db.Constraints.Add(dod);
        var task = TaskItem.Create("Ship compiler", _projectId);
        task.Update(description: "Keep never-drop sections");
        _db.Tasks.Add(task);
        AddSection("goals", "Goals", new string('G', 20000));
        _db.SaveChanges();

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, task.Id, 50, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("Keep never-drop sections", result.Value!.BriefMarkdown);
        Assert.Contains("Definition of Done: tests pass", result.Value!.BriefMarkdown);
        Assert.Contains("## Tools for this task", result.Value!.BriefMarkdown);
        Assert.True(result.Value!.BudgetOverflow);
    }

    [Fact]
    public async Task CompileBrief_DoesNotIncludeCapsulesWhenDisabledForValidRepo()
    {
        var repoId = CreateRepoProject("Repository without client capsules");
        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, repoId, null, null, 8000, false, false, false),
            TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain("## Tree", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("## Changed scope", result.Value.BriefMarkdown);
        Assert.DoesNotContain("code index is not in this process", result.Value.BriefMarkdown);
    }

    [Fact]
    public async Task ContextListAndGet_HideNeedsReviewDraftsFromApiTokensButKeepThemVisibleToHumans()
    {
        var pending = ContextSection.Create(
            "pending", "Pending", "Unapproved draft.", _projectId,
            ContextScopeType.Project, updatedByType: "agent", updatedById: "actor-1");
        var reviewed = ContextSection.Create(
            "reviewed", "Reviewed", "Approved knowledge.", _projectId,
            ContextScopeType.Project, reviewState: ContextReviewState.Reviewed,
            updatedByType: "user", updatedById: _userId.ToString("D"));
        _db.ContextSections.AddRange(pending, reviewed);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tokenActor = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, _orgId, ApiTokenCapability.ContextRead,
            PipelineRole: PipelineRole.Actor,
            PipelineTaskId: Guid.NewGuid());

        var tokenList = await new ListContextNodesHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new ListContextNodesCommand(new ListContextNodesRequest(_projectId), tokenActor),
                TestContext.Current.CancellationToken);
        Assert.True(tokenList.Success, tokenList.Error);
        Assert.Single(tokenList.Value!);
        Assert.Equal(reviewed.Id, tokenList.Value![0].Id);

        var tokenPendingGet = await new GetContextNodeHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new GetContextNodeCommand(new GetContextNodeRequest(_projectId, pending.Id), tokenActor),
                TestContext.Current.CancellationToken);
        Assert.False(tokenPendingGet.Success);

        var tokenReviewedGet = await new GetContextNodeHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new GetContextNodeCommand(new GetContextNodeRequest(_projectId, reviewed.Id), tokenActor),
                TestContext.Current.CancellationToken);
        Assert.True(tokenReviewedGet.Success, tokenReviewedGet.Error);

        var human = TestActorFactory.MemberFor(_projectId, _userId);
        var humanList = await new ListContextNodesHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new ListContextNodesCommand(new ListContextNodesRequest(_projectId), human),
                TestContext.Current.CancellationToken);
        Assert.True(humanList.Success, humanList.Error);
        Assert.Equal(2, humanList.Value!.Count);

        var humanPendingGet = await new GetContextNodeHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new GetContextNodeCommand(new GetContextNodeRequest(_projectId, pending.Id), human),
                TestContext.Current.CancellationToken);
        Assert.True(humanPendingGet.Success, humanPendingGet.Error);
    }

    [Fact]
    public async Task CompileBrief_ExcludesNeedsReviewDraftsUntilHumanApproval()
    {
        var pendingDraft = ContextSection.Create(
            "agent_draft", "Agent draft", "Unapproved agent guidance.", _projectId,
            ContextScopeType.Project, updatedByType: "agent", updatedById: "actor-1");
        var approvedSection = ContextSection.Create(
            "approved", "Approved", "Human-approved guidance.", _projectId,
            ContextScopeType.Project);
        approvedSection.MarkReviewed(_userId.ToString("D"));
        _db.ContextSections.AddRange(pendingDraft, approvedSection);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await new CompileBriefHandler(HandlerSqlite.Factory(_connection))
            .HandleAsync(new CompileBriefCommand(
                new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false),
                TestActorFactory.MemberFor(_projectId, _userId)),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Human-approved guidance.", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("Unapproved agent guidance.", result.Value.BriefMarkdown);

        var revision = await _db.ContextRevisions.SingleAsync(
            item => item.Id == Guid.Parse(result.Value.RevisionId), TestContext.Current.CancellationToken);
        Assert.Contains(approvedSection.Id, revision.SourceNodeIds);
        Assert.DoesNotContain(pendingDraft.Id, revision.SourceNodeIds);
    }

    [Fact]
    public async Task CompileBrief_CapsuleFlagsControlOutput_AndUnsupportedHandoffFailsClosed()
    {
        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var actor = TestActorFactory.MemberFor(_projectId, _userId);

        var disabled = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(
                _projectId, null, null, null, 8000, false, false, false,
                TreeCapsule: "src/\n  App.cs",
                ChangedScope: "src/App.cs"), actor), TestContext.Current.CancellationToken);

        Assert.True(disabled.Success, disabled.Error);
        Assert.DoesNotContain("## Tree", disabled.Value!.BriefMarkdown);
        Assert.DoesNotContain("## Changed scope", disabled.Value.BriefMarkdown);

        var enabled = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(
                _projectId, null, null, null, 8000, false, true, true,
                TreeCapsule: "src/\n  App.cs",
                ChangedScope: "src/App.cs"), actor), TestContext.Current.CancellationToken);

        Assert.True(enabled.Success, enabled.Error);
        Assert.Contains("## Tree", enabled.Value!.BriefMarkdown);
        Assert.Contains("## Changed scope", enabled.Value.BriefMarkdown);

        var revisionsBeforeUnsupported = await _db.ContextRevisions.CountAsync(
            revision => revision.ProjectId == _projectId, TestContext.Current.CancellationToken);
        var handoff = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(
                _projectId, null, null, null, 8000, true, false, false), actor),
            TestContext.Current.CancellationToken);

        Assert.False(handoff.Success);
        Assert.Equal(ErrorKind.Validation, handoff.Kind);
        Assert.Equal(revisionsBeforeUnsupported, await _db.ContextRevisions.CountAsync(
            revision => revision.ProjectId == _projectId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompileBrief_UsesClientCapsulesInOneRevision()
    {
        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(
                _projectId, null, null, null, 8000, false, true, true,
                TreeCapsule: "src/\n  App.cs",
                ChangedScope: "src/App.cs"), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("src/\n  App.cs", result.Value!.BriefMarkdown);
        Assert.Contains("src/App.cs", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("code index is not in this process", result.Value!.BriefMarkdown);
        var stored = await _db.ContextRevisions.SingleAsync(r => r.ProjectId == _projectId, TestContext.Current.CancellationToken);
        Assert.Equal(result.Value!.BriefMarkdown, stored.BriefMarkdown);
        Assert.Equal(result.Value!.TokenEstimate, stored.TokenEstimate);
    }

    [Fact]
    public async Task CompileBrief_RevisionIdMatchesStoredEntity()
    {
        AddSection("goals", "Goals", "x");
        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var stored = await _db.ContextRevisions.FirstAsync(r => r.ProjectId == _projectId, TestContext.Current.CancellationToken);
        Assert.Equal(stored.Id.ToString(), result.Value!.RevisionId);
    }

    [Fact]
    public async Task ImportFiles_UsesRouteProjectId()
    {
        var handler = new ImportFilesHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new ImportFilesCommand(_projectId, [
            new ImportFileRequest("AGENTS.md", "# Hello", "/tmp/AGENTS.md")
        ], TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var section = Assert.Single(_db.ContextSections);
        Assert.Equal(_projectId, section.ProjectId);
        Assert.NotEqual(Guid.Empty, section.ProjectId);
        Assert.Equal(1, await _db.ContentVersions.CountAsync(
            v => v.TargetKind == ContentTargetKind.ContextSection && v.TargetId == section.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Tokenizer_ReturnsEmptyForNull()
    {
        var tokens = Tokenizer.EstimateTokens(null);

        Assert.Equal(0, tokens);
    }

    [Fact]
    public void Tokenizer_ReturnsEmptyForEmpty()
    {
        var tokens = Tokenizer.EstimateTokens(string.Empty);

        Assert.Equal(0, tokens);
    }

    private void AddSection(string sectionId, string title, string body)
    {
        AddSectionWithScope(ContextScopeType.Project, sectionId, title, body);
    }

    private Guid CreateRepoProject(string name)
    {
        var repo = Project.Create(name, null, _orgId);
        _db.Projects.Add(repo);
        _db.SaveChanges();
        return repo.Id;
    }

    private void MarkContextSectionsReviewed()
    {
        foreach (var section in _db.ContextSections.Local.Where(
            section => section.ReviewState != ContextReviewState.Reviewed))
            section.MarkReviewed(_userId.ToString("D"));
    }

    private void AddSectionWithScope(
        ContextScopeType scopeType,
        string sectionId,
        string title,
        string body,
        Guid? repoId = null,
        Guid? taskId = null,
        string? path = null)
    {
        var section = ContextSection.Create(
            sectionId: sectionId,
            title: title,
            bodyMarkdown: body,
            projectId: _projectId,
            scopeType: scopeType,
            key: null,
            ordinal: 0,
            repoId: repoId,
            taskId: taskId,
            path: path);
        section.MarkReviewed(_userId.ToString("D"));

        _db.ContextSections.Add(section);
        _db.SaveChanges();
    }

    [Fact]
    public async Task CompileBrief_ToolsSection_NamesIndexTools()
    {
        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var toolsSection = result.Value!.BriefMarkdown
            .Split("## Tools for this task", 2)[1]
            .Split("\n## ", 2)[0];
        Assert.Contains("`get_tree`", toolsSection);
        Assert.Contains("`search_code`", toolsSection);
        Assert.Contains("`get_changed_scope`", toolsSection);
        Assert.Contains("`read_file`", toolsSection);
        Assert.Contains("`write_file`", toolsSection);
        Assert.Contains("`apply_patch`", toolsSection);
    }
}
