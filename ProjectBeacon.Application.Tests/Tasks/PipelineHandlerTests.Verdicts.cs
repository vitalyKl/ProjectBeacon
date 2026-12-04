namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Devices;
using Application.Tasks;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task ReportSubtaskResult_PersistsServerWorkspaceReport()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "implement the requested feature"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var result = await new ReportSubtaskResultHandler(factory).HandleAsync(
            new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(
                task.Id, subtask.Value.Id, "diff://verified", "Implemented and verified the feature.",
                "Implementation completed"), PipelineTestActor.AdminFor(task.ProjectId)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(SubtaskStatus.Done, result.Value!.Subtasks.Single().Status);
        using (TenantScope.EnterUnscoped())
        {
            var report = await _db.TaskWorkspaceSections.AsNoTracking()
                .SingleAsync(section => section.TaskId == task.Id && section.AuthorSubtaskId == subtask.Value.Id,
                    TestContext.Current.CancellationToken);
            Assert.Equal("report/" + subtask.Value.Id.ToString("N") + "/attempt-1", report.Key);
            Assert.Equal("Report", report.Kind);
            Assert.Equal("Server", report.AuthorType);
            Assert.Equal("Actor", report.AuthorRole);
            Assert.Equal("Implementation completed", report.Abstract);
            Assert.Equal("Implemented and verified the feature.", report.Content);
            Assert.Equal(actor.Value!.Id, report.AuthorSessionId);
        }
    }

    [Fact]
    public async Task ReviewVerdict_RequiresProjectAdminOrTaskScopedReviewToken()
    {
        var done = await SeedDoneSubtaskAsync("Review verdict authorization");
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        var reviewBackendId = await SeedNativeRuntimeAsync(done.ProjectId);
        var spawner = new FakeSpawner(reviewBackendId);
        var review = await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);

        var launched = await new LaunchSessionHandler(factory).HandleAsync(
            new LaunchSessionCommand(
                new LaunchSessionRequest(review.Value!.Id),
                PipelineTestActor.AdminFor(done.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);
        Assert.Equal(SessionStatus.Active, launched.Value!.Status);

        var memberActor = await CreateProjectActorAsync(done.ProjectId, MemberRole.Member);
        var handler = new RecordReviewVerdictHandler(factory);

        var memberDenied = await handler.HandleAsync(
            new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.Approve, "Member cannot approve."),
                memberActor),
            TestContext.Current.CancellationToken);
        Assert.False(memberDenied.Success);
        Assert.Equal(ErrorKind.Forbidden, memberDenied.Kind);

        var manualTokenDenied = await handler.HandleAsync(
            new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.Approve, "Generic token cannot approve."),
                PipelineTestActor.AdminFor(done.ProjectId)),
            TestContext.Current.CancellationToken);
        Assert.False(manualTokenDenied.Success);
        Assert.Equal(ErrorKind.Forbidden, manualTokenDenied.Kind);

        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(0, await _db.ReviewVerdicts.CountAsync(
                verdict => verdict.TaskId == done.Task.Id,
                TestContext.Current.CancellationToken));
            Assert.Equal(TaskPipelineStage.Reviewing,
                await _db.Tasks.Where(task => task.Id == done.Task.Id)
                    .Select(task => task.PipelineStage)
                    .SingleAsync(TestContext.Current.CancellationToken));
        }

        var reviewerToken = PipelineTestActor.ReviewerFor(done.ProjectId, done.Task.Id, review.Value!.Id);
        var approved = await handler.HandleAsync(
            new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.Approve, "Scoped Review token approval."),
                reviewerToken),
            TestContext.Current.CancellationToken);
        Assert.True(approved.Success, approved.Error);
        Assert.Equal(TaskPipelineStage.Approved, approved.Value!.Stage);
    }

    [Fact]
    public async Task ProjectOwnerCanSubmitHumanReviewVerdict()
    {
        var done = await SeedDoneSubtaskAsync("Project Owner review verdict");
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        var review = await new StartReviewHandler(factory, new FakeSpawner())
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);

        var ownerActor = await CreateProjectActorAsync(done.ProjectId, MemberRole.Owner);
        var approved = await new RecordReviewVerdictHandler(factory).HandleAsync(
            new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.Approve, "Project Owner approval."),
                ownerActor),
            TestContext.Current.CancellationToken);

        Assert.True(approved.Success, approved.Error);
        Assert.Equal(TaskPipelineStage.Approved, approved.Value!.Stage);
    }

    [Fact]
    public async Task Verdict_MissingNoteOrSubtask_Fails()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(task.Id, sub.Value!.Id, "diff://a", "ok"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var review = await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);

        var noNote = await new RecordReviewVerdictHandler(factory)
            .HandleAsync(new RecordReviewVerdictCommand(new RecordReviewVerdictRequest(task.Id, ReviewVerdictKind.Approve, "  "), PipelineTestActor.HumanAdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(noNote.Success);
        Assert.Equal("Verdict note is required.", noNote.Error);

        var reopenWithoutSub = await new RecordReviewVerdictHandler(factory)
            .HandleAsync(new RecordReviewVerdictCommand(new RecordReviewVerdictRequest(task.Id, ReviewVerdictKind.ReopenSubtask, "fix it"), PipelineTestActor.HumanAdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(reopenWithoutSub.Success);
        Assert.Contains("SubtaskId is required", reopenWithoutSub.Error);
    }
    private async Task<ActorContext> CreateProjectActorAsync(Guid projectId, MemberRole role)
    {
        var userKey = Guid.NewGuid().ToString("N");
        var user = User.Create(
            "pipeline-review-" + userKey,
            "pipeline-review-" + userKey + "@beacon.local",
            "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(user);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            _db.ProjectMembers.Add(
                ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(projectId, user.Id, role));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return new ActorContext(
            ActorType.Human, user.Id, false, null, null,
            projectId, null, ApiTokenCapability.None);
    }

    private const string ReopenCyclesEnv = "BEACON_MAX_REOPEN_CYCLES";
    private const string WorkerTokenEnv = "BEACON_WORKER_TOKEN";

    private sealed class EnvGuard : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;
        private readonly string? _value;

        public EnvGuard(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            _value = value;
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }

    private sealed class DoneSubtask
    {
        public required Guid ProjectId { get; init; }
        public required TaskItem Task { get; init; }
        public required Guid SubtaskId { get; init; }
    }

    private async Task<DoneSubtask> SeedDoneSubtaskAsync(string title = "T")
    {
        var (projectId, task) = await SeedTaskAsync(title);
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var start = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)));
        Assert.True(start.Success, start.Error);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)));
        Assert.True(sub.Success, sub.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var reported = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(task.Id, sub.Value!.Id, "diff://a", "ok"), PipelineTestActor.AdminFor(task.ProjectId)));
        Assert.True(reported.Success, reported.Error);
        return new DoneSubtask { ProjectId = projectId, Task = task, SubtaskId = sub.Value.Id };
    }

    [Fact]
    public async Task Verdict_ReopenSubtask_ReopensForRevisionThenReworks()
    {
        var done = await SeedDoneSubtaskAsync();
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        using (new EnvGuard(ReopenCyclesEnv, null))
        {
            var review = await new StartReviewHandler(factory, spawner)
                .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(review.Success, review.Error);

            var reopened = await new RecordReviewVerdictHandler(factory)
                .HandleAsync(new RecordReviewVerdictCommand(
                    new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.ReopenSubtask, "Fix the null check", done.SubtaskId), PipelineTestActor.HumanAdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(reopened.Success, reopened.Error);
            Assert.Equal(TaskPipelineStage.ReopenedForRevision, reopened.Value!.Stage);
            Assert.Equal(TaskItemStatus.InProgress, reopened.Value.Status);
            var subtask = reopened.Value.Subtasks.Single(s => s.Id == done.SubtaskId);
            Assert.Equal(SubtaskStatus.Pending, subtask.Status);
            Assert.Equal(1, subtask.ReopenCount);
            Assert.Contains("Fix the null check", subtask.Instructions);
            Assert.Single(reopened.Value.Verdicts);

            await ClosePlannerTurnForTestAsync(done.Task.Id);
            var actor = await new StartActorSessionHandler(factory, spawner)
                .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(done.Task.Id, done.SubtaskId), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(actor.Success, actor.Error);
            Assert.Equal(TaskPipelineStage.Executing,
                (await new GetPipelineHandler(factory).HandleAsync(new GetPipelineCommand(new GetPipelineRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken)).Value!.Stage);

            var redone = await new ReportSubtaskResultHandler(factory)
                .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(done.Task.Id, done.SubtaskId, "diff://a2", "fixed"), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(redone.Success, redone.Error);
            Assert.Equal(SubtaskStatus.Done, redone.Value!.Subtasks.Single(s => s.Id == done.SubtaskId).Status);
            using (TenantScope.EnterUnscoped())
            {
                var reports = await _db.TaskWorkspaceSections.AsNoTracking()
                    .Where(section => section.TaskId == done.Task.Id
                        && section.AuthorSubtaskId == done.SubtaskId
                        && section.Kind == "Report")
                    .OrderBy(section => section.Key)
                    .ToListAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, reports.Count);
                Assert.Contains(reports, report => report.Key.EndsWith("/attempt-1", StringComparison.Ordinal));
                Assert.Contains(reports, report => report.Key.EndsWith("/attempt-2", StringComparison.Ordinal));
            }

            var review2 = await new StartReviewHandler(factory, spawner)
                .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(review2.Success, review2.Error);
            var approved = await new RecordReviewVerdictHandler(factory)
                .HandleAsync(new RecordReviewVerdictCommand(
                    new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.Approve, "Good now"), PipelineTestActor.HumanAdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(approved.Success, approved.Error);
            Assert.Equal(TaskPipelineStage.Approved, approved.Value!.Stage);
        }
    }

    [Fact]
    public async Task HumanReviewReopen_AdvancesToActorWithoutReviewCommandCompletion()
    {
        var done = await SeedDoneSubtaskAsync("Human review reopens work");
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        var spawner = new FakeSpawner();
        var review = await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);

        var queue = new PipelineActorQueueDispatcher(factory, spawner);
        var reopened = await new RecordReviewVerdictHandler(factory, pipelineQueue: queue)
            .HandleAsync(new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.ReopenSubtask,
                    "Address the review finding.", done.SubtaskId),
                PipelineTestActor.HumanAdminFor(done.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(reopened.Success, reopened.Error);
        var current = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(done.Task.Id),
                PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(current.Success, current.Error);
        Assert.Equal(TaskPipelineStage.Executing, current.Value!.Stage);
        Assert.Equal(SubtaskStatus.InProgress,
            current.Value.Subtasks.Single(subtask => subtask.Id == done.SubtaskId).Status);
        Assert.Contains(current.Value.Sessions, session =>
            session.Role == PipelineRole.Actor
            && session.SubtaskId == done.SubtaskId
            && session.Status is SessionStatus.Ready or SessionStatus.Active);
        Assert.Contains(current.Value.Sessions, session =>
            session.Id == review.Value!.Id && session.Status == SessionStatus.Closed);
    }

    [Fact]
    public async Task Verdict_ReopenSubtask_LimitExceeded_ForceFailsSubtask()
    {
        var done = await SeedDoneSubtaskAsync();
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        using (new EnvGuard(ReopenCyclesEnv, "1"))
        {
            await new StartReviewHandler(factory, spawner)
                .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            var first = await new RecordReviewVerdictHandler(factory)
                .HandleAsync(new RecordReviewVerdictCommand(
                    new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.ReopenSubtask, "note 1", done.SubtaskId), PipelineTestActor.HumanAdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(first.Success, first.Error);
            Assert.Equal(1, first.Value!.Subtasks.Single(s => s.Id == done.SubtaskId).ReopenCount);

            await ClosePlannerTurnForTestAsync(done.Task.Id);
            var actor = await new StartActorSessionHandler(factory, spawner)
                .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(done.Task.Id, done.SubtaskId), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(actor.Success, actor.Error);
            await new ReportSubtaskResultHandler(factory)
                .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(done.Task.Id, done.SubtaskId, "diff://b", "ok"), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            await new StartReviewHandler(factory, spawner)
                .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);

            var second = await new RecordReviewVerdictHandler(factory)
                .HandleAsync(new RecordReviewVerdictCommand(
                    new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.ReopenSubtask, "note 2", done.SubtaskId), PipelineTestActor.HumanAdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            Assert.True(second.Success, second.Error);
            var subtask = second.Value!.Subtasks.Single(s => s.Id == done.SubtaskId);
            Assert.Equal(SubtaskStatus.Failed, subtask.Status);
            Assert.Contains("Reopen limit", subtask.Summary!);
            Assert.Equal(TaskPipelineStage.ReopenedForRevision, second.Value.Stage);
        }
    }

    [Fact]
    public async Task ForceClose_RequiresPrivilegeAndClosesStuckPipeline()
    {
        var done = await SeedDoneSubtaskAsync();
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        using (new EnvGuard(WorkerTokenEnv, null))
        {
            await new StartReviewHandler(factory, spawner)
                .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
            await new RecordReviewVerdictHandler(factory)
                .HandleAsync(new RecordReviewVerdictCommand(
                    new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.ReopenSubtask, "stuck", done.SubtaskId), PipelineTestActor.HumanAdminFor(done.ProjectId)), TestContext.Current.CancellationToken);

            var strangerActor = new ActorContext(
                ActorType.Human, Guid.NewGuid(), false, null, null,
                done.ProjectId, null, ApiTokenCapability.None);
            var stranger = await new ForceClosePipelineHandler(factory)
                .HandleAsync(new ForceClosePipelineCommand(
                    new ForceClosePipelineRequest(done.Task.Id, "cleanup"), strangerActor),
                    TestContext.Current.CancellationToken);
            Assert.False(stranger.Success);
            Assert.Equal("Force close requires admin privileges.", stranger.Error);

            var nonAdmin = User.Create("member", "member@example.com", "hash");
            var admin = User.Create("root", "root@example.com", "hash", isAdmin: true);
            using (TenantScope.EnterUnscoped())
            {
                _db.Users.AddRange(nonAdmin, admin);
                await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var memberActor = new ActorContext(
                ActorType.Human, nonAdmin.Id, false, null, null,
                done.ProjectId, null, ApiTokenCapability.None);
            var member = await new ForceClosePipelineHandler(factory)
                .HandleAsync(new ForceClosePipelineCommand(
                    new ForceClosePipelineRequest(done.Task.Id, "cleanup"), memberActor),
                    TestContext.Current.CancellationToken);
            Assert.False(member.Success);
            Assert.Equal("Force close requires admin privileges.", member.Error);

            var adminActor = new ActorContext(
                ActorType.Human, admin.Id, true, null, null,
                done.ProjectId, null, ApiTokenCapability.None);
            var asAdmin = await new ForceClosePipelineHandler(factory)
                .HandleAsync(new ForceClosePipelineCommand(
                    new ForceClosePipelineRequest(done.Task.Id, "obsolete"), adminActor),
                    TestContext.Current.CancellationToken);
            Assert.True(asAdmin.Success, asAdmin.Error);
            Assert.Equal(TaskPipelineStage.Closed, asAdmin.Value!.Stage);
            Assert.Equal(TaskItemStatus.Done, asAdmin.Value.Status);
            Assert.StartsWith("force-closed without review: obsolete", asAdmin.Value.ReviewNotes);
            Assert.Contains("Proposal Inbox at pipeline close", asAdmin.Value.ReviewNotes);
        }
    }

    [Fact]
    public async Task ForceClose_WorkerToken_ClosesWithoutReasonMarker()
    {
        var done = await SeedDoneSubtaskAsync();
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(done.ProjectId));
        await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(done.Task.Id), PipelineTestActor.AdminFor(done.ProjectId)), TestContext.Current.CancellationToken);
        await new RecordReviewVerdictHandler(factory)
            .HandleAsync(new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(done.Task.Id, ReviewVerdictKind.ReopenSubtask, "stuck", done.SubtaskId), PipelineTestActor.HumanAdminFor(done.ProjectId)), TestContext.Current.CancellationToken);

        using (new EnvGuard(WorkerTokenEnv, "bcn_test_worker_token"))
        {
            var workerActor = new ActorContext(
                ActorType.Worker, null, false, null, null,
                done.ProjectId, null, ApiTokenCapability.None,
                PipelineTaskId: done.Task.Id);
            var result = await new ForceClosePipelineHandler(factory)
                .HandleAsync(new ForceClosePipelineCommand(
                    new ForceClosePipelineRequest(done.Task.Id), workerActor, "bcn_test_worker_token"),
                    TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            Assert.Equal(TaskPipelineStage.Closed, result.Value!.Stage);
            Assert.StartsWith("force-closed without review", result.Value.ReviewNotes);
            Assert.Contains("Proposal Inbox at pipeline close", result.Value.ReviewNotes);
        }
    }
    [Fact]
    public async Task LaunchSession_DoubleLaunch_Fails()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var spawner = new FakeSpawner(backendId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var start = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(start.Success, start.Error);

        var first = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(start.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        var second = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(start.Value.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(second.Success);
        Assert.Contains("Cannot launch", second.Error);

        var missing = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(Guid.NewGuid()), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.False(missing.Success);
        Assert.Equal("Session not found.", missing.Error);
    }
}
