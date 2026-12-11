namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Common;
using Application.Devices;
using Application.Tasks;
using Application.Persistence;
using Domain.Common;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Agents;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.LlamaSwap;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task StartPipeline_SpawnerException_IsClassifiedAsInternalError()
    {
        var (projectId, task) = await SeedTaskAsync("Start with a failing spawner");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var result = await new StartPipelineHandler(factory, new ThrowingSpawner())
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorCodes.InternalError, result.ErrorCode);
        Assert.Equal("simulated spawner failure", result.Error);
    }

    private sealed class ThrowingSpawner : ISessionSpawner
    {
        public Task<SpawnedSession> SpawnAsync(
            IBeaconDb db, Guid projectId, PipelineRole role, Guid taskId, CancellationToken ct) =>
            Task.FromException<SpawnedSession>(new InvalidOperationException("simulated spawner failure"));
    }
    [Fact]
    public async Task SelfReportedPass_DoesNotProve()
    {
        var (projectId, task) = await SeedTaskAsync("Check");
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        using (TenantScope.EnterUnscoped())
        {
            _db.ReviewRuns.Add(ReviewRun.Start(projectId, task.Id, ReviewerType.Agent, Guid.NewGuid()));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await ProveReviewAsync(projectId, task.Id, factory, 3);

        using (TenantScope.EnterUnscoped())
        {
            var run = _db.ReviewRuns.Single(r => r.TaskId == task.Id);
            await _db.Entry(run).ReloadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ReviewRunStatus.Failed, run.Status);
            Assert.False(run.IsCheckProof());
        }
    }

    [Fact]
    public async Task HappyPath_PlannerActorReviewApprove_ClosesTaskDone()
    {
        var (projectId, task) = await SeedTaskAsync("Ship the report", "Generate the monthly report");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var spawner = new FakeSpawner(backendId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var start = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(start.Success, start.Error);
        Assert.Equal(PipelineRole.Planner, start.Value!.Role);
        Assert.Equal(SessionStatus.Ready, start.Value.Status);
        Assert.Contains(PipelineRole.Planner, spawner.Calls.Select(c => c.Role));

        var sub1 = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "Collect data", new[] { "beacon_search_code" }, new[] { "data/" }), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub1.Success, sub1.Error);
        var sub2 = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "Render charts"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub2.Success, sub2.Error);

        await ClosePlannerTurnForTestAsync(task.Id);
        var actor1 = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub1.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor1.Success, actor1.Error);
        Assert.Equal(PipelineRole.Actor, actor1.Value!.Role);
        Assert.Equal(sub1.Value.Id, actor1.Value.SubtaskId);

        var launched1 = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(actor1.Value.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(launched1.Success, launched1.Error);
        Assert.Equal(SessionStatus.Active, launched1.Value!.Status);
        Assert.NotNull(launched1.Value.LaunchedAt);

        var res1 = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(task.Id, sub1.Value.Id, "diff://sub1", "Data collected"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(res1.Success, res1.Error);
        Assert.Contains(res1.Value!.Subtasks, s => s.Id == sub1.Value!.Id && s.Status == SubtaskStatus.Done);
        Assert.Contains(res1.Value.Sessions, s => s.Id == actor1.Value!.Id && s.Status == SessionStatus.Closed);

        await ClosePlannerTurnForTestAsync(task.Id);
        var actor2 = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub2.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor2.Success, actor2.Error);
        var res2 = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(task.Id, sub2.Value!.Id, "diff://sub2", "Charts rendered"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(res2.Success, res2.Error);

        var review = await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);
        Assert.Equal(PipelineRole.Review, review.Value!.Role);

        var verdict = await new RecordReviewVerdictHandler(factory)
            .HandleAsync(new RecordReviewVerdictCommand(new RecordReviewVerdictRequest(task.Id, ReviewVerdictKind.Approve, "Looks solid"), PipelineTestActor.HumanAdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(verdict.Success, verdict.Error);
        Assert.Equal(TaskPipelineStage.Approved, verdict.Value!.Stage);
        Assert.Equal(TaskItemStatus.InProgress, verdict.Value.Status);

        var blocked = await new ApprovePipelineHandler(factory)
            .HandleAsync(new ApprovePipelineCommand(new ApprovePipelineRequest(task.Id), PipelineTestActor.HumanAdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.False(blocked.Success);
        Assert.Equal("Close requires a completed review check.", blocked.Error);

        await ProveReviewAsync(projectId, task.Id, factory, 0);

        var closed = await new ApprovePipelineHandler(factory)
            .HandleAsync(new ApprovePipelineCommand(new ApprovePipelineRequest(task.Id), PipelineTestActor.HumanAdminFor(projectId)), TestContext.Current.CancellationToken);
        Assert.True(closed.Success, closed.Error);
        Assert.Equal(TaskPipelineStage.Closed, closed.Value!.Stage);
        Assert.Equal(TaskItemStatus.Done, closed.Value.Status);
        Assert.StartsWith("Looks solid", closed.Value.ReviewNotes);
        Assert.Contains("Proposal Inbox at pipeline close", closed.Value.ReviewNotes);

        var state = await new GetPipelineHandler(factory)
            .HandleAsync(new GetPipelineCommand(new GetPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(state.Success, state.Error);
        Assert.Equal(TaskPipelineStage.Closed, state.Value!.Stage);
    }

    [Fact]
    public async Task LaunchPlanner_OmitsReasoningEffortAndUsesModelTemplateDefault()
    {
        var (projectId, task) = await SeedTaskAsync("Planner reasoning effort defaults");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(planner.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);

        var payload = await ReadPipelineCommandPayloadAsync(projectId, planner.Value.Id);
        using var document = JsonDocument.Parse(payload);
        Assert.False(document.RootElement.TryGetProperty("reasoningEffort", out _));
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("medium", null)]
    [InlineData("low-medium", null)]
    [InlineData("future-unknown-level", null)]
    [InlineData(null, null)]
    public async Task LaunchActor_OnlySendsExplicitSupportedReasoningEffortFromSnapshot(
        string? snapshotEffort,
        string? expectedApiEffort)
    {
        var (projectId, task) = await SeedTaskAsync("Actor reasoning effort snapshot");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);
        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);

        await ClosePlannerTurnForTestAsync(task.Id);

        var profile = BuiltInAgentProfiles.Get("implementer")!;
        var snapshot = JsonSerializer.Serialize(profile with { Effort = snapshotEffort ?? string.Empty });
        var createdSubtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(
                new CreateSubtaskRequest(
                    task.Id,
                    "Implement the requested change.",
                    AllowedPaths: ["src/"],
                    Profile: profile.Key),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(createdSubtask.Success, createdSubtask.Error);
        var subtaskId = createdSubtask.Value!.Id;

        // Model a persisted legacy or explicit profile snapshot without changing the
        // immutable snapshot contract used by already-created subtasks.
        using (TenantScope.EnterUnscoped())
        {
            _db.ChangeTracker.Clear();
            var persistedSubtask = await _db.Subtasks.IgnoreQueryFilters()
                .SingleAsync(subtask => subtask.Id == subtaskId, TestContext.Current.CancellationToken);
            _db.Entry(persistedSubtask).Property(subtask => subtask.ProfileSnapshotJson).CurrentValue = snapshot;
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(
                new StartActorSessionRequest(task.Id, subtaskId),
                PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        var launched = await new LaunchSessionHandler(factory)
            .HandleAsync(new LaunchSessionCommand(new LaunchSessionRequest(actor.Value!.Id), PipelineTestActor.AdminFor(projectId)),
                TestContext.Current.CancellationToken);
        Assert.True(launched.Success, launched.Error);

        var payload = await ReadPipelineCommandPayloadAsync(projectId, actor.Value.Id);
        using var document = JsonDocument.Parse(payload);
        var hasReasoningEffort = document.RootElement.TryGetProperty("reasoningEffort", out var reasoningEffort);
        if (expectedApiEffort is null)
        {
            Assert.False(hasReasoningEffort);
        }
        else
        {
            Assert.True(hasReasoningEffort);
            Assert.Equal(expectedApiEffort, reasoningEffort.GetString());
        }
    }

    private async Task<string> ReadPipelineCommandPayloadAsync(Guid projectId, Guid sessionId)
    {
        using (TenantScope.EnterUnscoped())
        {
            return await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .Where(command => command.ProjectId == projectId
                    && command.Kind == WorkstationCommandKind.RunPipelineSession
                    && command.PayloadJson.Contains(sessionId.ToString()))
                .Select(command => command.PayloadJson)
                .SingleAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Prompts_AreIsolated_PerRole()
    {
        var (projectId, task) = await SeedTaskAsync("Secret task title", "Secret task description");
        var spawner = new FakeSpawner();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var start = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(start.Success, start.Error);
        Assert.Contains("PipelineProject", start.Value!.PromptContext);
        Assert.Contains("Secret task title", start.Value.PromptContext);
        Assert.Contains("Secret task description", start.Value.PromptContext);

        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "Do the thing", new[] { "beacon_search_code" }, new[] { "src/" }), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);

        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);
        var actorPrompt = actor.Value!.PromptContext;
        Assert.Contains("Do the thing", actorPrompt);
        Assert.Contains(McpToolNames.SearchCode, actorPrompt);
        Assert.DoesNotContain("beacon_search_code", actorPrompt);
        Assert.Contains("src/", actorPrompt);
        Assert.Contains("Secret task title", actorPrompt);
        Assert.Contains("Secret task description", actorPrompt);
        Assert.DoesNotContain("PipelineProject", actorPrompt);

        var reported = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(new ReportSubtaskResultRequest(task.Id, sub.Value.Id, "diff://a", "Done it"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(reported.Success, reported.Error);

        var review = await new StartReviewHandler(factory, spawner)
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);
        var reviewPrompt = review.Value!.PromptContext;
        Assert.Contains("Secret task title", reviewPrompt);
        Assert.Contains("[DONE]", reviewPrompt);
        Assert.Contains("diff://a", reviewPrompt);
        Assert.DoesNotContain("Role: actor", reviewPrompt);
    }

    [Fact]
    public async Task ActorSession_BindsBackendAndBuildsLlamaCppLaunchSpec()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        Guid runtimeOwnerId;
        using (TenantScope.EnterUnscoped())
        {
            var runtimeDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            runtimeOwnerId = await _db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.Id == runtimeDeviceId)
                .Select(device => device.UserId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }
        var backend = LocalModelBackend.Create("local-model", ModelBackendType.LlamaCpp, "llama-server -m m.gguf --port ${PORT}", 4096, 60, runtimeOwnerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Actor, backend.Id, projectId));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var spawner = new ManualSessionSpawner(new LlamaSwapCatalog(8123));
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        var start = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(start.Success, start.Error);
        Assert.NotNull(start.Value!.ModelBackendId);
        Assert.Contains("--ctx-size 8192", start.Value.LaunchSpec!);

        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);
        Assert.Equal(backend.Id, actor.Value!.ModelBackendId);
        Assert.Contains("--port 8123", actor.Value.LaunchSpec!);
        Assert.Contains("--ctx-size 4096", actor.Value.LaunchSpec);
        Assert.Contains("--no-reasoning-preserve", actor.Value.LaunchSpec);
    }

    [Fact]
    public async Task LaunchSpec_OpenAiCompatible_DoesNotCreateLlamaSwapLaunchSpec()
    {
        var (projectId, task) = await SeedTaskAsync("T");
        Guid runtimeOwnerId;
        using (TenantScope.EnterUnscoped())
        {
            var runtimeDeviceId = await _db.ProjectRuntimes.IgnoreQueryFilters()
                .Where(runtime => runtime.ProjectId == projectId)
                .Select(runtime => runtime.DeviceId)
                .SingleAsync(TestContext.Current.CancellationToken);
            runtimeOwnerId = await _db.DaemonDevices.IgnoreQueryFilters()
                .Where(device => device.Id == runtimeDeviceId)
                .Select(device => device.UserId)
                .SingleAsync(TestContext.Current.CancellationToken);
        }
        var backend = LocalModelBackend.Create("openai-compat", ModelBackendType.OpenAiCompatible, "server --port ${PORT}", 0, 0, runtimeOwnerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Actor, backend.Id, projectId));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var spawner = new ManualSessionSpawner(new LlamaSwapCatalog(8123));
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));

        await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        var sub = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "work"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(sub.Success, sub.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, sub.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);
        Assert.Equal(backend.Id, actor.Value!.ModelBackendId);
        Assert.Null(actor.Value.LaunchSpec);
    }

    [Fact]
    public async Task RetrySession_CreatesNewAttemptAndPreservesFailedHistory()
    {
        var (projectId, task) = await SeedTaskAsync("Retry planner");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);
        var started = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        using (TenantScope.EnterUnscoped())
        {
            var failed = await _db.PipelineSessions.SingleAsync(
                s => s.Id == started.Value!.Id, TestContext.Current.CancellationToken);
            failed.Fail("native agent crashed");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var retried = await new RetryPipelineSessionHandler(factory, spawner)
            .HandleAsync(new RetryPipelineSessionCommand(new RetryPipelineSessionRequest(started.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);

        Assert.True(retried.Success, retried.Error);
        Assert.NotEqual(started.Value.Id, retried.Value!.Id);
        Assert.Equal(SessionStatus.Ready, retried.Value.Status);
        Assert.Equal(PipelineRole.Planner, retried.Value.Role);
        Assert.Equal(1, started.Value.AttemptNumber);
        Assert.Null(started.Value.RetryOfSessionId);
        Assert.Equal(2, retried.Value.AttemptNumber);
        Assert.Equal(started.Value.Id, retried.Value.RetryOfSessionId);
        Assert.Equal(backendId, retried.Value.ModelBackendId);
        Assert.Equal(started.Value.PromptContext, retried.Value.PromptContext);

        using (TenantScope.EnterUnscoped())
        {
            var retryRow = await _db.PipelineSessions.SingleAsync(
                session => session.Id == retried.Value.Id,
                TestContext.Current.CancellationToken);
            retryRow.Fail("retry attempt crashed");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var retriedAgain = await new RetryPipelineSessionHandler(factory, spawner)
            .HandleAsync(new RetryPipelineSessionCommand(
                new RetryPipelineSessionRequest(retried.Value.Id),
                PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(retriedAgain.Success, retriedAgain.Error);
        Assert.Equal(3, retriedAgain.Value!.AttemptNumber);
        Assert.Equal(retried.Value.Id, retriedAgain.Value.RetryOfSessionId);

        using (TenantScope.EnterUnscoped())
        {
            var attempts = await _db.PipelineSessions.AsNoTracking()
                .Where(s => s.TaskId == task.Id)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(3, attempts.Count);
            var firstAttempt = Assert.Single(attempts, s => s.Id == started.Value.Id);
            var secondAttempt = Assert.Single(attempts, s => s.Id == retried.Value.Id);
            var thirdAttempt = Assert.Single(attempts, s => s.Id == retriedAgain.Value.Id);
            Assert.Equal("native agent crashed", firstAttempt.FailureReason);
            Assert.Equal("retry attempt crashed", secondAttempt.FailureReason);
            Assert.Equal(1, firstAttempt.AttemptNumber);
            Assert.Null(firstAttempt.RetryOfSessionId);
            Assert.Equal(2, secondAttempt.AttemptNumber);
            Assert.Equal(firstAttempt.Id, secondAttempt.RetryOfSessionId);
            Assert.Equal(3, thirdAttempt.AttemptNumber);
            Assert.Equal(secondAttempt.Id, thirdAttempt.RetryOfSessionId);
            Assert.Equal(SessionStatus.Ready, thirdAttempt.Status);
        }
    }

    [Fact]
    public async Task RetryFailedActorSession_ReopensFailedSubtaskAndStartsNewAttempt()
    {
        var (projectId, task) = await SeedTaskAsync("Retry failed actor");
        var backendId = await SeedNativeRuntimeAsync(projectId);
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var spawner = new FakeSpawner(backendId);

        var planner = await new StartPipelineHandler(factory, spawner)
            .HandleAsync(new StartPipelineCommand(new StartPipelineRequest(task.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(planner.Success, planner.Error);
        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(new CreateSubtaskRequest(task.Id, "Implement the change"), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(task.Id);
        var actor = await new StartActorSessionHandler(factory, spawner)
            .HandleAsync(new StartActorSessionCommand(new StartActorSessionRequest(task.Id, subtask.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)), TestContext.Current.CancellationToken);
        Assert.True(actor.Success, actor.Error);

        using (TenantScope.EnterUnscoped())
        {
            var failedSession = await _db.PipelineSessions.SingleAsync(
                s => s.Id == actor.Value!.Id, TestContext.Current.CancellationToken);
            failedSession.Fail("actor crashed");
            var failedSubtask = await _db.Subtasks.SingleAsync(
                s => s.Id == subtask.Value.Id, TestContext.Current.CancellationToken);
            failedSubtask.Fail("actor crashed");
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var retried = await new RetryPipelineSessionHandler(factory, spawner)
            .HandleAsync(new RetryPipelineSessionCommand(new RetryPipelineSessionRequest(actor.Value!.Id), PipelineTestActor.AdminFor(task.ProjectId)),
                TestContext.Current.CancellationToken);
        Assert.True(retried.Success, retried.Error);
        Assert.Equal(PipelineRole.Actor, retried.Value!.Role);
        Assert.Equal(subtask.Value.Id, retried.Value.SubtaskId);
        Assert.Equal(backendId, retried.Value.ModelBackendId);
        Assert.Equal(2, retried.Value.AttemptNumber);
        Assert.Equal(actor.Value.Id, retried.Value.RetryOfSessionId);

        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.Subtasks.AsNoTracking().SingleAsync(
                s => s.Id == subtask.Value.Id, TestContext.Current.CancellationToken);
            Assert.Equal(SubtaskStatus.InProgress, persisted.Status);
            Assert.Null(persisted.Summary);
            Assert.Null(persisted.DiffRef);
            Assert.Equal(0, persisted.ReopenCount);
        }
    }


}
