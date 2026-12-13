namespace ProjectBeacon.Application.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.Authorization;
using Application.Devices;
using Application.Projects;
using Application.Persistence;
using Application.Releases;
using Application.Tasks;
using Domain.Common;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Audit;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class PipelineHandlerTests
{
    [Fact]
    public async Task VerifiedProductionHotfix_FlowsThroughReviewLandingAndCreatesOneForwardPort()
    {
        var org = Org.Create("Hotfix workflow organization");
        var owner = User.Create(
            "hotfix-flow-" + Guid.NewGuid().ToString("N"),
            "hotfix-flow-" + Guid.NewGuid().ToString("N") + "@beacon.local",
            "hash");
        var project = Project.Create("Hotfix workflow project", null, org.Id);
        project.SetVersionPolicyJson(ProjectVersionPolicyCatalog.Serialize(
            new ProjectVersionPolicy("NumericComponents", 4, null, "v{version}", false, [], true)));
        project.Update(reviewCheckCommand: "dotnet test");

        var device = DaemonDevice.Create(
            "hotfix-flow-workstation",
            owner.Id,
            "hotfix-flow-fingerprint-" + Guid.NewGuid().ToString("N"),
            "hotfix-flow-token-hash",
            "bcd_hotfix_flow_" + Guid.NewGuid().ToString("N"));
        device.Heartbeat(
            JsonSerializer.Serialize(new
            {
                capabilities = new[] { "pipeline-stop-ack-v1", "git-land-v1" },
                agentRuntime = new { runtime = "native", available = true, healthy = true }
            }),
            """{"agentRuntime":"native","workspaceMode":"Branch"}""");

        var backend = LocalModelBackend.Create(
            "hotfix-flow-model",
            ModelBackendType.LlamaCpp,
            "llama-server -m model.gguf",
            8192,
            60,
            owner.Id);
        using (TenantScope.EnterUnscoped())
        {
            _db.Orgs.Add(org);
            _db.Users.Add(owner);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
            _db.DaemonDevices.Add(device);
            _db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, Path.GetTempPath()));
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, backend.Id, project.Id));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var deployedAt = DateTime.UtcNow.AddMinutes(-1);
        var deployedSha = new string('a', 40);
        var release = Release.Create(
            "Production 0.7.5.8",
            "Latest independently verified production deployment.",
            project.Id,
            "0.7.5.8",
            "main",
            1);
        release.TransitionTo(ReleaseStatus.InProgress);

        var candidateId = Guid.NewGuid();
        var prepareCommandId = Guid.NewGuid();
        var verifyCommandId = Guid.NewGuid();
        var publishCommandId = Guid.NewGuid();
        release.BeginPreparation(device.Id, candidateId, prepareCommandId, """{"version":"0.7.5.8"}""");
        release.RecordPrepareSuccess(prepareCommandId, """{"status":"prepared"}""");
        release.BeginVerification(device.Id, verifyCommandId);
        var candidate = ReleaseCandidateSnapshot.Create(
            project.Id,
            release.Id,
            candidateId,
            device.Id,
            "0.7.5.8",
            "v0.7.5.8",
            "main",
            new string('b', 40),
            new string('c', 40),
            deployedSha,
            new string('d', 40),
            project.VersionPolicyRevision,
            release.Revision,
            new string('e', 64),
            """{"files":[],"checks":[]}""",
            deployedAt.AddMinutes(-2));
        release.MarkCandidate(candidate);
        using (TenantScope.EnterUnscoped())
        {
            _db.ReleaseCandidateSnapshots.Add(candidate);
            release.BeginPublication(device.Id, publishCommandId, """{"candidateId":"immutable"}""");
            release.CompletePublication(
                publishCommandId,
                candidate.TagName,
                12345,
                "https://github.com/vitalyKl/ProjectBeacon/actions/runs/12345",
                candidate.Version,
                deployedSha,
                deployedAt,
                """{"tagPushed":true,"deploymentVerified":true}""");
            _db.Releases.Add(release);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var tenant = new TenantContext();
        tenant.Assign(project.Id, org.Id, unscoped: false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var ownerActor = new ActorContext(
            ActorType.Human, owner.Id, false, null, null,
            project.Id, null, ApiTokenCapability.None);
        var hotfixResult = await new CreateHotfixTaskHandler(
                factory, new AuthorizationService(), new EfAuditWriter())
            .HandleAsync(new CreateHotfixTaskCommand(
                project.Id,
                release.Id,
                new CreateHotfixTaskRequest(
                    "Fix production regression",
                    "Repair the verified production issue without changing the release baseline.",
                    Guid.NewGuid()),
                ownerActor),
                TestContext.Current.CancellationToken);

        Assert.True(hotfixResult.Success, hotfixResult.Error);
        var hotfixId = hotfixResult.Value!.Id;
        Assert.Equal(TaskType.Bug, hotfixResult.Value.Type);
        Assert.Equal(TaskPriority.High, hotfixResult.Value.Priority);
        Assert.Equal(release.Id, hotfixResult.Value.HotfixSourceReleaseId);
        Assert.Equal(deployedSha, hotfixResult.Value.HotfixDeployedSha);
        Assert.Equal("main", hotfixResult.Value.HotfixTargetBranch);
        Assert.Equal(device.Id, await _db.Tasks.IgnoreQueryFilters()
            .Where(task => task.Id == hotfixId)
            .Select(task => task.PipelineDeviceId)
            .SingleAsync(TestContext.Current.CancellationToken));

        var pipelineActor = PipelineTestActor.AdminFor(project.Id);
        var started = await new StartPipelineHandler(factory, new FakeSpawner())
            .HandleAsync(new StartPipelineCommand(
                new StartPipelineRequest(hotfixId, device.Id), pipelineActor),
                TestContext.Current.CancellationToken);
        Assert.True(started.Success, started.Error);

        var subtask = await new CreateSubtaskHandler(factory)
            .HandleAsync(new CreateSubtaskCommand(
                new CreateSubtaskRequest(hotfixId, "Implement the production fix."),
                pipelineActor),
                TestContext.Current.CancellationToken);
        Assert.True(subtask.Success, subtask.Error);
        await ClosePlannerTurnForTestAsync(hotfixId);
        var reported = await new ReportSubtaskResultHandler(factory)
            .HandleAsync(new ReportSubtaskResultCommand(
                new ReportSubtaskResultRequest(
                    hotfixId, subtask.Value!.Id, "diff://hotfix-flow", "Production fix is ready for review."),
                pipelineActor),
                TestContext.Current.CancellationToken);
        Assert.True(reported.Success, reported.Error);

        var review = await new StartReviewHandler(factory, new FakeSpawner())
            .HandleAsync(new StartReviewCommand(new StartReviewRequest(hotfixId), pipelineActor),
                TestContext.Current.CancellationToken);
        Assert.True(review.Success, review.Error);
        var approval = await new RecordReviewVerdictHandler(factory)
            .HandleAsync(new RecordReviewVerdictCommand(
                new RecordReviewVerdictRequest(
                    hotfixId, ReviewVerdictKind.Approve, "Review the production fix against the deployed branch."),
                ownerActor),
                TestContext.Current.CancellationToken);
        Assert.True(approval.Success, approval.Error);
        Assert.Equal(TaskPipelineStage.Approved, approval.Value!.Stage);

        var reviewCheck = await new RecordReviewCheckHandler(factory, new EnqueueCommandHandler(factory))
            .HandleAsync(new RecordReviewCheckCommand(
                new RecordReviewCheckRequest(hotfixId, device.Id, owner.Id, "dotnet test"),
                ownerActor),
                TestContext.Current.CancellationToken);
        Assert.True(reviewCheck.Success, reviewCheck.Error);
        var sourceSha = new string('1', 40);
        var reviewTreeSha = new string('2', 40);
        var checkCommandHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes("dotnet test"))).ToLowerInvariant();
        var reviewCheckCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(row => row.ProjectId == project.Id
                && row.DeviceId == device.Id
                && row.Kind == WorkstationCommandKind.RunReviewCheck,
                TestContext.Current.CancellationToken);
        var reviewCheckResult = JsonSerializer.Serialize(new
        {
            exitCode = 0,
            checkOutput = "All review checks passed.",
            checkedSourceSha = sourceSha,
            checkedTreeSha = reviewTreeSha,
            checkCommandHash,
            checkedBaseBranch = "main"
        });
        var reviewCompletion = await new CompleteCommandHandler(factory)
            .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                reviewCheckCommand.Id, device.Id, true, reviewCheckResult, null)),
                TestContext.Current.CancellationToken);
        Assert.True(reviewCompletion.Success, reviewCompletion.Error);

        var reviewProof = await _db.ReviewRuns.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(run => run.ProjectId == project.Id && run.TaskId == hotfixId,
                TestContext.Current.CancellationToken);
        Assert.True(reviewProof.IsLandingProof());

        var requested = await new RequestLandingHandler(factory, new EnqueueCommandHandler(factory))
            .HandleAsync(new RequestLandingCommand(
                new RequestLandingRequest(hotfixId, "Land the verified production Hotfix."),
                ownerActor),
                TestContext.Current.CancellationToken);
        Assert.True(requested.Success, requested.Error);
        var landingId = requested.Value!.Id;
        var targetHeadSha = new string('3', 40);
        var candidateTreeSha = new string('4', 40);
        var candidateCheckHash = new string('5', 64);
        var previewCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(row => row.ProjectId == project.Id
                && row.DeviceId == device.Id
                && row.Kind == WorkstationCommandKind.GitLand
                && row.PayloadJson.Contains(landingId.ToString("D")),
                TestContext.Current.CancellationToken);
        var previewResult = JsonSerializer.Serialize(new
        {
            status = "previewed",
            targetBranch = "main",
            targetHeadSha,
            candidateTreeSha,
            checkOutputHash = candidateCheckHash,
            checkExitCode = 0
        });
        var previewCompletion = await new CompleteCommandHandler(factory)
            .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                previewCommand.Id, device.Id, true, previewResult, null)),
                TestContext.Current.CancellationToken);
        Assert.True(previewCompletion.Success, previewCompletion.Error);

        var execute = await new ExecuteLandingHandler(factory, new EnqueueCommandHandler(factory))
            .HandleAsync(new ExecuteLandingCommand(
                new ExecuteLandingRequest(hotfixId, landingId, Automatic: false),
                ownerActor),
                TestContext.Current.CancellationToken);
        Assert.True(execute.Success, execute.Error);
        var executeCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(row => row.ProjectId == project.Id
                && row.DeviceId == device.Id
                && row.Kind == WorkstationCommandKind.GitLand
                && row.PayloadJson.Contains(landingId.ToString("D"))
                && row.PayloadJson.Contains("\"action\":\"Execute\""),
                TestContext.Current.CancellationToken);
        const string mergeCommitSha = "6666666666666666666666666666666666666666";
        const string postMergeCheckHash = "7777777777777777777777777777777777777777777777777777777777777777";
        var landedResult = JsonSerializer.Serialize(new
        {
            status = "landed",
            targetBranch = "main",
            sourceSha,
            targetHeadSha,
            candidateTreeSha,
            mergeCommitSha,
            postMergeCheckExitCode = 0,
            postMergeCheckOutputHash = postMergeCheckHash
        });
        var executeCompletion = await new CompleteCommandHandler(factory)
            .HandleAsync(new CompleteCommandCommand(new CompleteCommandRequest(
                executeCommand.Id, device.Id, true, landedResult, null)),
                TestContext.Current.CancellationToken);
        Assert.True(executeCompletion.Success, executeCompletion.Error);

        var landedAttempt = await _db.LandingAttempts.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(attempt => attempt.Id == landingId, TestContext.Current.CancellationToken);
        Assert.Equal(LandingAttemptStatus.Landed, landedAttempt.Status);
        Assert.Equal(mergeCommitSha, landedAttempt.MergeCommitSha);
        var forwardPort = await _db.Tasks.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(task => task.ProjectId == project.Id && task.ForwardPortOfTaskId == hotfixId,
                TestContext.Current.CancellationToken);
        Assert.Equal(TaskType.Task, forwardPort.Type);
        Assert.Equal(TaskPriority.High, forwardPort.Priority);
        Assert.Equal(device.Id, forwardPort.PipelineDeviceId);
        Assert.Contains("Production deployed SHA: " + deployedSha, forwardPort.Description);
        Assert.Contains("Hotfix landing merge commit: " + mergeCommitSha, forwardPort.Description);
        Assert.Equal(1, await _db.Tasks.IgnoreQueryFilters().CountAsync(
            task => task.ProjectId == project.Id && task.ForwardPortOfTaskId == hotfixId,
            TestContext.Current.CancellationToken));
    }
}
