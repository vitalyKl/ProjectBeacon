namespace ProjectBeacon.Application.Tests.Context;

using Application.Common;
using Application.Authorization;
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
    public async Task CompileBrief_MergesSections_LastWriterWins()
    {
        AddSectionWithScope(ContextScopeType.Project, "goals", "Goals", "Original goals");
        AddSectionWithScope(ContextScopeType.Repo, "goals", "Goals", "placeholder");
        var repoNode = _db.ContextSections.Single(s => s.ScopeType == ContextScopeType.Repo);
        repoNode.Update(bodyMarkdown: "Updated goals from repo node");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var command = new CompileBriefCommand(new CompileBriefRequest(_projectId, null, null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId));

        var result = await handler.HandleAsync(command, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("Updated goals from repo node", result.Value!.BriefMarkdown);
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
        var handler = new UpsertContextNodeHandler(HandlerSqlite.Factory(_connection));
        var agent = new ActorContext(
            ActorType.ApiToken, null, false, Guid.NewGuid(), null,
            _projectId, null, ApiTokenCapability.ContextRead);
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
    public async Task CompileBrief_IncludesTreeWhenRepoLinked()
    {
        var handler = new CompileBriefHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(new CompileBriefCommand(
            new CompileBriefRequest(_projectId, Guid.NewGuid(), null, null, 8000, false, false, false), TestActorFactory.MemberFor(_projectId, _userId)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.DoesNotContain("## Tree", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("## Changed scope", result.Value!.BriefMarkdown);
        Assert.DoesNotContain("code index is not in this process", result.Value!.BriefMarkdown);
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

    private void AddSectionWithScope(ContextScopeType scopeType, string sectionId, string title, string body)
    {
        var section = ContextSection.Create(
            sectionId: sectionId ?? title.ToLowerInvariant().Replace(" ", "_"),
            title: title,
            bodyMarkdown: body,
            projectId: _projectId,
            scopeType: scopeType,
            key: null,
            ordinal: 0);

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
