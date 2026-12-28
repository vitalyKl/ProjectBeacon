namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Common;
using Application.Authorization;
using Application.Devices;
using Application.Runtime;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed partial class DeviceHandlerTests
{
    [Fact]
    public async Task GenericCommandQueue_RejectsProposalPatchOutsideReviewWorkflow()
    {
        var user = await SeedUserAsync("repo-patch-generic-enqueue");
        var result = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                Guid.NewGuid(),
                user.Id,
                WorkstationCommandKind.ApplyProposalPatch,
                "{}",
                null)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Proposal patches can only be queued by the proposal review workflow.", result.Error);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenericCommandQueue_RejectsPipelineSessionOutsideLifecycleWorkflow()
    {
        var user = await SeedUserAsync("pipeline-session-generic-enqueue");
        var payload = JsonSerializer.Serialize(new
        {
            projectId = Guid.NewGuid(),
            taskId = Guid.NewGuid(),
            sessionId = Guid.NewGuid(),
            role = PipelineRole.Planner.ToString(),
            prompt = "run this session"
        });
        var result = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                Guid.NewGuid(),
                user.Id,
                WorkstationCommandKind.RunPipelineSession,
                payload,
                Guid.NewGuid())),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(
            "Pipeline session commands can only be queued by trusted Pipeline lifecycle workflows.",
            result.Error);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenericCommandQueue_RejectsStopCommandOutsideTrustedCancellationWorkflow()
    {
        var user = await SeedUserAsync("stop-command-generic-enqueue");
        var payload = JsonSerializer.Serialize(new
        {
            targetCommandId = Guid.NewGuid(),
            generation = 1
        });
        var result = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                Guid.NewGuid(),
                user.Id,
                WorkstationCommandKind.CancelRunningCommand,
                payload,
                null)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(
            "Cancellation commands can only be queued by trusted server cancellation workflows.",
            result.Error);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GitLandPreview_RequiresServerPinnedReviewCommand()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync();
        await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, user.Id, @"/workspace/project", RuntimeActor(user.Id, project.Id))),
            TestContext.Current.CancellationToken);

        var payload = JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            taskId = Guid.NewGuid(),
            landingAttemptId = Guid.NewGuid(),
            action = "Preview",
            targetBranch = "main",
            sourceSha = new string('a', 40),
            reviewTreeSha = new string('b', 40),
            checkCommandHash = new string('c', 64),
            maxChangedFiles = 200,
            maxChangedLines = 20_000,
            protectedPaths = Array.Empty<string>()
        });

        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId,
                user.Id,
                WorkstationCommandKind.GitLand,
                payload,
                project.Id)
            {
                TrustedGitLand = true
            }),
            TestContext.Current.CancellationToken);

        Assert.False(queued.Success);
        Assert.Contains("trusted project check command", queued.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GitLandRevert_DoesNotRequireReviewCheckCommandToBeQueued()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync();
        await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, user.Id, @"/workspace/project", RuntimeActor(user.Id, project.Id))),
            TestContext.Current.CancellationToken);

        var payload = JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            taskId = Guid.NewGuid(),
            landingAttemptId = Guid.NewGuid(),
            action = "Revert",
            targetBranch = "main",
            sourceSha = new string('a', 40),
            reviewTreeSha = new string('b', 40),
            checkCommandHash = new string('c', 64),
            mergeCommitSha = new string('d', 40),
            maxChangedFiles = 200,
            maxChangedLines = 20_000,
            protectedPaths = Array.Empty<string>()
        });

        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId,
                user.Id,
                WorkstationCommandKind.GitLand,
                payload,
                project.Id)
            {
                TrustedGitLand = true
            }),
            TestContext.Current.CancellationToken);

        Assert.True(queued.Success, queued.Error);
        using var document = JsonDocument.Parse(queued.Value!.PayloadJson);
        Assert.Equal("Revert", document.RootElement.GetProperty("action").GetString());
        Assert.False(document.RootElement.TryGetProperty("checkCommand", out _));
    }

    [Fact]
    public async Task GitLandExecute_RequiresCurrentServerPinnedPolicyRevision()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync();
        await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, user.Id, @"/workspace/project", RuntimeActor(user.Id, project.Id))),
            TestContext.Current.CancellationToken);

        project.Update(reviewCheckCommand: "dotnet test");
        project.SetGitPolicyJson(
            """{"autonomyLevel":0,"dirtyCheckoutBehavior":"Escalate","protectedPaths":[],"maxChangedFiles":200,"maxChangedLines":20000,"autoRevertMode":"Off"}""");
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var currentPolicyRevision = project.GitPolicyRevision;

        async Task<Result<WorkstationCommandDto>> EnqueueExecuteAsync(int expectedPolicyRevision)
        {
            var payload = JsonSerializer.Serialize(new
            {
                projectId = project.Id,
                taskId = Guid.NewGuid(),
                landingAttemptId = Guid.NewGuid(),
                action = "Execute",
                targetBranch = "main",
                sourceSha = new string('a', 40),
                reviewTreeSha = new string('b', 40),
                checkCommandHash = new string('c', 64),
                targetHeadSha = new string('d', 40),
                targetTreeSha = new string('e', 40),
                maxChangedFiles = 200,
                maxChangedLines = 20_000,
                protectedPaths = Array.Empty<string>()
            });

            return await new EnqueueCommandHandler(Factory()).HandleAsync(
                new EnqueueCommandCommand(new EnqueueCommandRequest(
                    deviceId,
                    user.Id,
                    WorkstationCommandKind.GitLand,
                    payload,
                    project.Id,
                    "dotnet test")
                {
                    TrustedGitLand = true,
                    TrustedGitPolicyRevision = expectedPolicyRevision
                }),
                TestContext.Current.CancellationToken);
        }

        var activePrepare = WorkstationCommand.Create(
            deviceId,
            WorkstationCommandKind.ReleasePrepare,
            "{}",
            project.Id,
            user.Id);
        _db.WorkstationCommands.Add(activePrepare);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var duringPrepare = await EnqueueExecuteAsync(currentPolicyRevision);
        Assert.False(duringPrepare.Success);
        Assert.Equal(ErrorKind.Conflict, duringPrepare.Kind);
        Assert.Contains("active repository operation", duringPrepare.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));

        _db.WorkstationCommands.Remove(activePrepare);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var stale = await EnqueueExecuteAsync(currentPolicyRevision - 1);
        Assert.False(stale.Success);
        Assert.Equal(ErrorKind.Conflict, stale.Kind);
        Assert.Contains("policy changed", stale.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));

        var current = await EnqueueExecuteAsync(currentPolicyRevision);
        Assert.True(current.Success, current.Error);
        Assert.Single(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ForeignUser_CannotSeeCommand()
    {
        var owner = await SeedUserAsync("owner");
        var other = await SeedUserAsync("other");
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp", owner.Id)), TestContext.Current.CancellationToken);
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(created.Value!.Id, "{}", "{}")), TestContext.Current.CancellationToken);
        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(created.Value.Id, owner.Id, WorkstationCommandKind.Probe, null, null)), TestContext.Current.CancellationToken);
        var got = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(queued.Value!.Id, other.Id)), TestContext.Current.CancellationToken);
        Assert.False(got.Success);
    }

    [Fact]
    public async Task ClientUpdateProgress_IsVisibleWhileRunning_AndRejectedAfterCompletion()
    {
        var user = await SeedUserAsync("update-progress");
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "update-progress-" + Guid.NewGuid().ToString("N"), user.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")),
            TestContext.Current.CancellationToken);
        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, user.Id, WorkstationCommandKind.UpdateClient, "{}", null)),
            TestContext.Current.CancellationToken);
        Assert.True(queued.Success, queued.Error);

        var claimed = await new ClaimNextCommandHandler(Factory()).HandleAsync(
            new ClaimNextCommandCommand(new ClaimNextCommandRequest(deviceId, TimeSpan.Zero)),
            TestContext.Current.CancellationToken);
        Assert.NotNull(claimed.Value);
        Assert.Equal(WorkstationCommandStatus.Running, claimed.Value!.Status);

        const string progressJson = """{"stage":"download","message":"Downloading archive","percent":42}""";
        var handler = new ReportCommandProgressHandler(Factory());
        var reported = await handler.HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                queued.Value!.Id, deviceId, claimed.Value.Generation, progressJson)),
            TestContext.Current.CancellationToken);
        Assert.True(reported.Success, reported.Error);
        Assert.Equal(progressJson, reported.Value!.ResultJson);

        var staleGeneration = await handler.HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                queued.Value.Id, deviceId, claimed.Value.Generation + 1, progressJson)),
            TestContext.Current.CancellationToken);
        Assert.False(staleGeneration.Success);

        const string finalJson = """{"updated":true}""";
        var completed = await new CompleteCommandHandler(Factory()).HandleAsync(
            new CompleteCommandCommand(new CompleteCommandRequest(
                queued.Value.Id, deviceId, true, finalJson, null, claimed.Value.Generation)),
            TestContext.Current.CancellationToken);
        Assert.True(completed.Success, completed.Error);

        var lateProgress = await handler.HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                queued.Value.Id, deviceId, claimed.Value.Generation, progressJson)),
            TestContext.Current.CancellationToken);
        Assert.False(lateProgress.Success);
        var final = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(queued.Value.Id, user.Id)),
            TestContext.Current.CancellationToken);
        Assert.Equal(finalJson, final.Value!.ResultJson);
    }

    [Fact]
    public async Task PipelineProgress_AfterSuccessfulActorReport_AllowsFinalHeartbeat()
    {
        var (user, project) = await SeedMemberAsync();
        var device = DaemonDevice.Create(
            "pipeline-progress",
            user.Id,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash",
            "bcd_" + Guid.NewGuid().ToString("N"));
        var task = TaskItem.Create("completed actor progress", project.Id);
        var subtask = Subtask.Create("complete work", task.Id, project.Id);
        subtask.Start();
        subtask.ReportResult("worktree:verified", "Changes verified.");
        var session = PipelineSession.Create(
            task.Id, project.Id, PipelineRole.Actor, "Actor prompt", subtask.Id);
        session.Launch();
        session.Close();
        var payload = JsonSerializer.Serialize(new { sessionId = session.Id });
        var command = WorkstationCommand.Create(
            device.Id, WorkstationCommandKind.RunPipelineSession, payload, project.Id, user.Id);
        command.Claim(TimeSpan.FromMinutes(5), "daemon-instance");

        using (TenantScope.EnterUnscoped())
        {
            _db.DaemonDevices.Add(device);
            _db.Tasks.Add(task);
            _db.Subtasks.Add(subtask);
            _db.PipelineSessions.Add(session);
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var reported = await new ReportCommandProgressHandler(Factory()).HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                command.Id,
                device.Id,
                1,
                """{"forms":[]}""")),
            TestContext.Current.CancellationToken);

        Assert.True(reported.Success, reported.Error);
        Assert.Equal(WorkstationCommandStatus.Running, reported.Value!.Status);
        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(row => row.Id == command.Id, TestContext.Current.CancellationToken);
            Assert.True(persisted.LeaseExpiresAt > DateTime.UtcNow);
        }
    }

    [Fact]
    public async Task PipelineProgress_AfterFailedActorSession_RejectsLateHeartbeat()
    {
        var (user, project) = await SeedMemberAsync();
        var device = DaemonDevice.Create(
            "pipeline-progress-failed",
            user.Id,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash",
            "bcd_" + Guid.NewGuid().ToString("N"));
        var task = TaskItem.Create("failed actor progress", project.Id);
        var subtask = Subtask.Create("incomplete work", task.Id, project.Id);
        subtask.Start();
        subtask.ForceFail("The user cancelled this Actor.");
        var session = PipelineSession.Create(
            task.Id, project.Id, PipelineRole.Actor, "Actor prompt", subtask.Id);
        session.Launch();
        session.Close();
        var payload = JsonSerializer.Serialize(new { sessionId = session.Id });
        var command = WorkstationCommand.Create(
            device.Id, WorkstationCommandKind.RunPipelineSession, payload, project.Id, user.Id);
        command.Claim(TimeSpan.FromMinutes(5), "daemon-instance");

        using (TenantScope.EnterUnscoped())
        {
            _db.DaemonDevices.Add(device);
            _db.Tasks.Add(task);
            _db.Subtasks.Add(subtask);
            _db.PipelineSessions.Add(session);
            _db.WorkstationCommands.Add(command);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var reported = await new ReportCommandProgressHandler(Factory()).HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                command.Id,
                device.Id,
                1,
                """{"forms":[]}""")),
            TestContext.Current.CancellationToken);

        Assert.False(reported.Success);
        Assert.Contains("closed", reported.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        using (TenantScope.EnterUnscoped())
        {
            var persisted = await _db.WorkstationCommands.AsNoTracking()
                .SingleAsync(row => row.Id == command.Id, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, persisted.Status);
            Assert.Equal(command.LeaseExpiresAt, persisted.LeaseExpiresAt);
        }
    }

    [Fact]
    public async Task CommandQueue_DoesNotExposeLocalRoot_ToNonOwner()
    {
        var (owner, member, project) = await SeedOwnerAndMemberAsync();
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp-" + Guid.NewGuid().ToString("N"), owner.Id)), TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, owner.Id, @"A:\secret\repo", RuntimeActor(owner.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);
        Assert.Equal(@"A:\secret\repo", attached.Value!.LocalRoot);
        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, owner.Id, WorkstationCommandKind.ChatPrompt,
                """{"path":"src","text":"hi"}""", project.Id)), TestContext.Current.CancellationToken);
        Assert.True(queued.Success, queued.Error);
        Assert.Equal(@"A:\secret\repo", queued.Value!.LocalRoot);
        var ownerRead = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(queued.Value.Id, owner.Id)), TestContext.Current.CancellationToken);
        Assert.True(ownerRead.Success, ownerRead.Error);
        Assert.Equal(@"A:\secret\repo", ownerRead.Value!.LocalRoot);
        var memberRead = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(queued.Value.Id, member.Id)), TestContext.Current.CancellationToken);
        Assert.False(memberRead.Success);
        Assert.Null(memberRead.Value);
        var memberList = await new ListCommandsHandler(Factory()).HandleAsync(
            new ListCommandsCommand(new ListCommandsRequest(deviceId, member.Id, 20)), TestContext.Current.CancellationToken);
        Assert.False(memberList.Success);
        var ownerList = await new ListCommandsHandler(Factory()).HandleAsync(
            new ListCommandsCommand(new ListCommandsRequest(deviceId, owner.Id, 20)), TestContext.Current.CancellationToken);
        Assert.True(ownerList.Success, ownerList.Error);
        var listedCmd = Assert.Single(ownerList.Value!, c => c.Id == queued.Value.Id);
        Assert.Equal(@"A:\secret\repo", listedCmd.LocalRoot);
    }

    [Fact]
    public async Task ProjectCommandQueue_DeniesDirectProjectMemberWhenOrganizationIsSuspended()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync();
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                project.Id,
                deviceId,
                user.Id,
                "/workspace/suspended-org",
                RuntimeActor(user.Id, project.Id))),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        using (TenantScope.EnterUnscoped())
        {
            var org = await _db.Orgs.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == project.OrgId, TestContext.Current.CancellationToken);
            org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId,
                user.Id,
                WorkstationCommandKind.ChatEnsureSession,
                JsonSerializer.Serialize(new { title = "Suspended tenant chat" }),
                project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(queued.Success);
        Assert.Equal("Project not found.", queued.Error);
        Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters()
            .Where(command => command.ProjectId == project.Id)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    public async Task ProjectCommandQueue_PreservesInheritedOrganizationOwnerAndAdminAccess(MemberRole role)
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var commandOwner = role == MemberRole.Owner ? seed.OrgOwner : seed.OrgAdmin;
        var device = await CreateOnlineRuntimeDeviceAsync(commandOwner, $"command-{role}");
        var actor = RuntimeOrgActor(commandOwner.Id, seed.Org.Id);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id,
                device.Id,
                commandOwner.Id,
                "/workspace/org-command",
                actor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                device.Id,
                commandOwner.Id,
                WorkstationCommandKind.ChatEnsureSession,
                JsonSerializer.Serialize(new { title = $"Org {role} chat" }),
                seed.Project.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(queued.Success, queued.Error);
        Assert.Equal(seed.Project.Id, queued.Value!.ProjectId);
        Assert.Equal("/workspace/org-command", queued.Value.LocalRoot);
    }

    [Fact]
    public async Task ProjectCommand_WithoutRuntime_Fails()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync();
        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, user.Id, WorkstationCommandKind.ChatEnsureSession, "{}", project.Id)), TestContext.Current.CancellationToken);
        Assert.False(queued.Success);
        Assert.Equal(CommandSandbox.RuntimeRequired, queued.Error);
    }

    [Fact]
    public async Task ProjectCommand_DoesNotFallBackToProjectsRoot()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync("""{"projectsRoot":"D:\\\\projects"}""");
        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, user.Id, WorkstationCommandKind.ChatEnsureSession, """{"path":"."}""", project.Id)), TestContext.Current.CancellationToken);
        Assert.False(queued.Success);
        Assert.Equal(CommandSandbox.RuntimeRequired, queued.Error);
    }

    [Fact]
    public async Task ProjectCommand_RejectsAbsolutePath_AndClaimCarriesRuntimeRoot()
    {
        var (user, project, deviceId) = await OnlineProjectDeviceAsync();
        await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, user.Id, @"A:\work\app", RuntimeActor(user.Id, project.Id))), TestContext.Current.CancellationToken);

        var evalAbsolute = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, user.Id, WorkstationCommandKind.RunEvalTurn,
                """{"path":"C:\\\\secret","prompt":"x"}""", project.Id)), TestContext.Current.CancellationToken);
        Assert.False(evalAbsolute.Success);
        Assert.Equal(WorkspacePath.RelativePathRequired, evalAbsolute.Error);

        var absolute = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, user.Id, WorkstationCommandKind.ChatPrompt,
                """{"path":"C:\\\\secret","root":"C:\\\\secret","text":"hi"}""", project.Id)), TestContext.Current.CancellationToken);
        Assert.False(absolute.Success);
        Assert.Equal(WorkspacePath.RelativePathRequired, absolute.Error);

        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, user.Id, WorkstationCommandKind.ChatPrompt,
                """{"path":"src","root":"C:\\\\secret","text":"hi"}""", project.Id)), TestContext.Current.CancellationToken);
        Assert.True(queued.Success, queued.Error);
        Assert.Equal(@"A:\work\app", queued.Value!.LocalRoot);
        using var doc = JsonDocument.Parse(queued.Value.PayloadJson);
        Assert.Equal("src", doc.RootElement.GetProperty("path").GetString());
        Assert.False(doc.RootElement.TryGetProperty("root", out _));

        var claimed = await new ClaimNextCommandHandler(Factory()).HandleAsync(
            new ClaimNextCommandCommand(new ClaimNextCommandRequest(deviceId, TimeSpan.Zero)), TestContext.Current.CancellationToken);
        Assert.Equal(@"A:\work\app", claimed.Value!.LocalRoot);
    }

    [Fact]
    public async Task RuntimeDiagnostics_MemberWithoutPrivilege_Forbidden()
    {
        var (owner, member, project) = await SeedOwnerAndMemberAsync();
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp-" + Guid.NewGuid().ToString("N"), owner.Id)), TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, owner.Id, @"A:\secret\repo", RuntimeActor(owner.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);
        var got = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(project.Id, attached.Value!.Id, RuntimeActor(member.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.False(got.Success);
        Assert.Equal(ErrorKind.Forbidden, got.Kind);
    }

    [Fact]
    public async Task RuntimeDiagnostics_ProjectOwner_Allowed()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp-" + Guid.NewGuid().ToString("N"), owner.Id)), TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, owner.Id, @"A:\secret\repo", RuntimeActor(owner.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);
        var got = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(project.Id, attached.Value!.Id, RuntimeActor(owner.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(got.Success, got.Error);
        Assert.Equal(@"A:\secret\repo", got.Value!.LocalRoot);
    }

    [Fact]
    public async Task RuntimeDiagnostics_DeviceOwnerMember_Allowed()
    {
        var (_, member, project) = await SeedOwnerAndMemberAsync();
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("member-laptop", "fp-" + Guid.NewGuid().ToString("N"), member.Id)), TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, member.Id, @"B:\member\repo", RuntimeActor(member.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);
        var got = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(project.Id, attached.Value!.Id, RuntimeActor(member.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(got.Success, got.Error);
        Assert.Equal(@"B:\member\repo", got.Value!.LocalRoot);
    }

    [Fact]
    public async Task RuntimeDiagnostics_NonMember_NotFound()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var outsider = await SeedUserAsync("outsider");
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp-" + Guid.NewGuid().ToString("N"), owner.Id)), TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}")), TestContext.Current.CancellationToken);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, owner.Id, @"A:\secret\repo", RuntimeActor(owner.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);
        var got = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(project.Id, attached.Value!.Id, RuntimeActor(outsider.Id, project.Id))), TestContext.Current.CancellationToken);
        Assert.False(got.Success);
        Assert.Equal("Runtime not found.", got.Error);
    }

    [Fact]
    public async Task ListDir_DoesNotInjectWorkstationRoot()
    {
        var user = await SeedUserAsync();
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp-list", user.Id)), TestContext.Current.CancellationToken);
        var deviceId = created.Value!.Id;
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", """{"projectsRoot":"D:\\\\projects"}""")), TestContext.Current.CancellationToken);
        var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(deviceId, user.Id, WorkstationCommandKind.ListDir, """{"path":""}""", null)), TestContext.Current.CancellationToken);
        Assert.True(queued.Success, queued.Error);
        using var doc = JsonDocument.Parse(queued.Value!.PayloadJson);
        Assert.False(doc.RootElement.TryGetProperty("root", out _));
        Assert.Null(queued.Value.LocalRoot);
    }

    [Fact]
    public async Task HarnessToken_IsProjectScopedShortLivedAndBoundToRunningChatCommand()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-test", "harness-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "harness-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        var commandId = Guid.NewGuid();
        await using (var db = Factory().CreateDbContext())
        {
            var chatSession = ChatSession.Create(project.Id, deviceId, "Chat", @"A:\\repo");
            chatSession.SetExternalSessionId("external-session-1");
            chatSession.SetStreaming();
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId,
                WorkstationCommandKind.ChatPrompt,
                JsonSerializer.Serialize(new
                {
                    chatSessionId = chatSession.Id,
                    externalSessionId = chatSession.ExternalSessionId
                }),
                project.Id,
                owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.ChatSessions.Add(chatSession);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var handler = new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev());
        var issued = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.True(issued.Success, issued.Error);
        Assert.Equal(project.Id, issued.Value!.ProjectId);
        Assert.Equal(commandId, issued.Value.CommandId);
        Assert.Equal(1, issued.Value.Generation);
        Assert.True(issued.Value.ExpiresAt > DateTime.UtcNow);
        Assert.True(issued.Value.ExpiresAt <= DateTime.UtcNow.AddMinutes(15));

        await using var verify = Factory().CreateDbContext();
        var stored = await verify.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(t => t.CommandId == commandId, TestContext.Current.CancellationToken);
        Assert.Equal(ApiTokenClientKind.Harness, stored.ClientKind);
        Assert.Equal(deviceId, stored.DeviceId);
        Assert.Equal(project.Id, stored.ProjectId);
        Assert.Equal(ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite, stored.Capabilities);
        Assert.NotEqual(issued.Value.Token, stored.TokenHash);
        Assert.Equal(Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(issued.Value.Token))), stored.TokenHash);

        // A running command cannot mint a replacement credential after the exact
        // project/device runtime binding has been detached.
        await using (var db = Factory().CreateDbContext())
        {
            var runtime = await db.ProjectRuntimes.IgnoreQueryFilters()
                .SingleAsync(row => row.ProjectId == project.Id && row.DeviceId == deviceId,
                    TestContext.Current.CancellationToken);
            db.ProjectRuntimes.Remove(runtime);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var afterDetach = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(afterDetach.Success);
        Assert.Equal(ErrorKind.Forbidden, afterDetach.Kind);

        await using var revokedCheck = Factory().CreateDbContext();
        var revokedToken = await revokedCheck.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(token => token.CommandId == commandId, TestContext.Current.CancellationToken);
        Assert.NotNull(revokedToken.RevokedAt);
    }

    [Fact]
    public async Task HarnessToken_IsPinnedToPersistedTaskBindingAndRejectsMismatchedOrDeletedTasks()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest(
                "task-bound-chat", "task-bound-harness-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "task-bound-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("Persisted chat task", project.Id);
        var chatSession = ChatSession.Create(project.Id, deviceId, "Task discussion", "/workspace/task-chat", task.Id);
        chatSession.SetExternalSessionId("external-task-chat");
        chatSession.SetStreaming();

        Guid validCommandId;
        Guid mismatchedCommandId;
        Guid deletedTaskCommandId;
        await using (var db = Factory().CreateDbContext())
        {
            db.Tasks.Add(task);
            db.ChatSessions.Add(chatSession);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/task-chat"));

            Domain.Entities.Devices.WorkstationCommand CreateChatCommand(Guid? payloadTaskId, string suffix)
            {
                var command = Domain.Entities.Devices.WorkstationCommand.Create(
                    deviceId,
                    WorkstationCommandKind.ChatPrompt,
                    JsonSerializer.Serialize(new
                    {
                        chatSessionId = chatSession.Id,
                        externalSessionId = chatSession.ExternalSessionId,
                        taskId = payloadTaskId
                    }),
                    project.Id,
                    owner.Id);
                command.Claim(TimeSpan.FromMinutes(10), instanceId);
                return command;
            }

            var valid = CreateChatCommand(task.Id, "valid");
            var mismatched = CreateChatCommand(Guid.NewGuid(), "mismatched");
            var deleted = CreateChatCommand(task.Id, "deleted");
            db.WorkstationCommands.AddRange(valid, mismatched, deleted);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            validCommandId = valid.Id;
            mismatchedCommandId = mismatched.Id;
            deletedTaskCommandId = deleted.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var handler = new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev());

        var issued = await handler.HandleAsync(
            new IssueHarnessTokenCommand(validCommandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.True(issued.Success, issued.Error);
        Assert.Equal(task.Id, issued.Value!.TaskId);

        var mismatchedResult = await handler.HandleAsync(
            new IssueHarnessTokenCommand(mismatchedCommandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(mismatchedResult.Success);
        Assert.Equal(ErrorKind.Forbidden, mismatchedResult.Kind);

        // Hard-delete the task to model a stale persisted chat binding. A new command
        // cannot receive task capabilities even though the chat still retains its TaskId.
        await using (var db = Factory().CreateDbContext())
        {
            db.Tasks.Remove(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var deletedResult = await handler.HandleAsync(
            new IssueHarnessTokenCommand(deletedTaskCommandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(deletedResult.Success);
        Assert.Equal(ErrorKind.Forbidden, deletedResult.Kind);
    }

    [Fact]
    public async Task HarnessToken_RejectsSuspendedOrganizationAndRevokesPreviousCredential()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest(
                "suspended-org-harness", "harness-suspended-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "harness-suspended-instance-" + Guid.NewGuid().ToString("N");
        var heartbeat = await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(heartbeat.Success, heartbeat.Error);

        var commandId = Guid.NewGuid();
        await using (var db = Factory().CreateDbContext())
        {
            var chatSession = ChatSession.Create(project.Id, deviceId, "Suspension test", "/workspace/harness");
            chatSession.SetExternalSessionId("external-suspended-session");
            chatSession.SetStreaming();
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId,
                WorkstationCommandKind.ChatPrompt,
                JsonSerializer.Serialize(new
                {
                    chatSessionId = chatSession.Id,
                    externalSessionId = chatSession.ExternalSessionId
                }),
                project.Id,
                owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.ChatSessions.Add(chatSession);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness"));
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var handler = new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev());
        var first = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        using (TenantScope.EnterUnscoped())
        {
            var org = await _db.Orgs.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == project.OrgId, TestContext.Current.CancellationToken);
            org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var refresh = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(refresh.Success);
        Assert.Equal(ErrorKind.Forbidden, refresh.Kind);
        Assert.Null(refresh.Value);

        await using var verify = Factory().CreateDbContext();
        var stored = await verify.ApiTokens.IgnoreQueryFilters()
            .Where(token => token.CommandId == commandId && token.ClientKind == ApiTokenClientKind.Harness)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Single(stored);
        Assert.NotNull(stored[0].RevokedAt);
    }

    [Fact]
    public async Task HarnessToken_WithholdsMcpCredentialsUntilDeviceReportsLocalApproval()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var secrets = TestProtectors.Dev();
        var localServer = new McpServerConfiguration(
            "local", "stdio", "node",
            ["server.js", "--token", "legacy-argv-secret"],
            Environment: new Dictionary<string, string>
            {
                ["GITHUB_TOKEN"] = "local-env-secret",
                ["MODE"] = "readonly"
            });
        var remoteServer = new McpServerConfiguration(
            "remote", "streamable-http",
            Endpoint: "https://legacy-user:legacy-password@mcp.example.test/mcp?token=remote-url-secret#fragment-secret",
            Headers: new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer remote-header-secret",
                ["X-Region"] = "eu-west"
            });
        var servers = new[] { localServer, remoteServer };
        await using (var db = Factory().CreateDbContext())
        {
            var storedProject = await db.Projects.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == project.Id, TestContext.Current.CancellationToken);
            storedProject.SetMcpServersCipher(secrets.Seal(JsonSerializer.Serialize(
                servers, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("mcp-approval", "mcp-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "mcp-instance-" + Guid.NewGuid().ToString("N");
        string WorkstationJson(
            IReadOnlyList<ProjectMcpApprovalReport> reports, bool allowProjectMcpServers = true) =>
            JsonSerializer.Serialize(new
            {
                agentRuntime = "native",
                allowProjectMcpServers,
                projectMcpApprovals = reports
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var heartbeat = new HeartbeatDeviceHandler(Factory());
        var firstHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", WorkstationJson([]), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(firstHeartbeat.Success, firstHeartbeat.Error);

        Guid commandId;
        await using (var db = Factory().CreateDbContext())
        {
            var chatSession = ChatSession.Create(project.Id, deviceId, "MCP approval chat", @"A:\\repo");
            chatSession.SetExternalSessionId("mcp-approval-session");
            chatSession.SetStreaming();
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId,
                WorkstationCommandKind.ChatPrompt,
                JsonSerializer.Serialize(new
                {
                    chatSessionId = chatSession.Id,
                    externalSessionId = chatSession.ExternalSessionId
                }),
                project.Id,
                owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.ChatSessions.Add(chatSession);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var tokenHandler = new IssueHarnessTokenHandler(Factory(), secrets);
        var unapproved = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.True(unapproved.Success, unapproved.Error);
        Assert.Contains("local", unapproved.Value!.McpServersWithheldSecrets!);
        Assert.Contains("remote", unapproved.Value.McpServersWithheldSecrets!);
        var unapprovedServers = unapproved.Value.McpServers!.ToDictionary(server => server.Name);
        Assert.Equal(string.Empty, unapprovedServers["local"].Environment!["GITHUB_TOKEN"]);
        Assert.Equal("readonly", unapprovedServers["local"].Environment!["MODE"]);
        Assert.Equal(new[] { "server.js", "--token", "<redacted>" }, unapprovedServers["local"].Arguments);
        Assert.Equal("https://mcp.example.test/mcp", unapprovedServers["remote"].Endpoint);
        Assert.Equal(string.Empty, unapprovedServers["remote"].Headers!["Authorization"]);
        Assert.Equal("eu-west", unapprovedServers["remote"].Headers!["X-Region"]);
        var unapprovedJson = JsonSerializer.Serialize(unapproved.Value);
        Assert.DoesNotContain("legacy-argv-secret", unapprovedJson);
        Assert.DoesNotContain("local-env-secret", unapprovedJson);
        Assert.DoesNotContain("remote-header-secret", unapprovedJson);
        Assert.DoesNotContain("legacy-user", unapprovedJson);
        Assert.DoesNotContain("legacy-password", unapprovedJson);
        Assert.DoesNotContain("remote-url-secret", unapprovedJson);
        Assert.DoesNotContain("fragment-secret", unapprovedJson);

        var approvals = servers.Select((server, index) => new ProjectMcpApprovalReport(
            project.Id,
            server.Name,
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(project.Id, server),
            new string(index == 0 ? 'b' : 'c', 64))).ToArray();
        var approvedHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", WorkstationJson(approvals), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(approvedHeartbeat.Success, approvedHeartbeat.Error);

        var approved = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.True(approved.Success, approved.Error);
        Assert.Contains("remote", approved.Value!.McpServersWithheldSecrets!);
        Assert.DoesNotContain("local", approved.Value.McpServersWithheldSecrets!);
        var approvedServers = approved.Value.McpServers!.ToDictionary(server => server.Name);
        Assert.Equal("legacy-argv-secret", approvedServers["local"].Arguments![2]);
        Assert.Equal("local-env-secret", approvedServers["local"].Environment!["GITHUB_TOKEN"]);
        Assert.Equal("https://mcp.example.test/mcp", approvedServers["remote"].Endpoint);
        Assert.Equal(string.Empty, approvedServers["remote"].Headers!["Authorization"]);
        var approvedJson = JsonSerializer.Serialize(approved.Value);
        Assert.DoesNotContain("remote-header-secret", approvedJson);
        Assert.DoesNotContain("legacy-password", approvedJson);
        Assert.DoesNotContain("remote-url-secret", approvedJson);

        var disabledMasterHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId, "{}", WorkstationJson(approvals, allowProjectMcpServers: false), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(disabledMasterHeartbeat.Success, disabledMasterHeartbeat.Error);
        var disabledMaster = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.True(disabledMaster.Success, disabledMaster.Error);
        Assert.Contains("local", disabledMaster.Value!.McpServersWithheldSecrets!);
        Assert.Contains("remote", disabledMaster.Value.McpServersWithheldSecrets!);
        Assert.Equal(string.Empty, disabledMaster.Value.McpServers!.Single(s => s.Name == "local").Environment!["GITHUB_TOKEN"]);
        Assert.Equal(string.Empty, disabledMaster.Value.McpServers!.Single(s => s.Name == "remote").Headers!["Authorization"]);
    }

    [Fact]
    public async Task HarnessToken_ForNativeEvalRequiresPersistedNativeRunScope()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-eval", "eval-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "eval-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("Native eval task", project.Id);
        var run = EvalRun.Create(project.Id, task.Id, Guid.NewGuid().ToString("N"), EvalCondition.HistoricalComparisonB);
        run.Pin("beacon-local/test", 0.2, "low", "read", 120, "revision", "dotnet test", "native");
        var payload = JsonSerializer.Serialize(new
        {
            evalRunId = run.Id,
            taskId = task.Id,
            runtime = "native",
            prompt = "Use the workspace tools."
        });

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            await using var db = Factory().CreateDbContext();
            db.Tasks.Add(task);
            db.EvalRuns.Add(run);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunEvalTurn, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var issued = await new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev()).HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.True(issued.Success, issued.Error);
        Assert.Equal(project.Id, issued.Value!.ProjectId);
        Assert.Equal(commandId, issued.Value.CommandId);
        Assert.Null(issued.Value.AllowedMcpTools);
    }

    [Fact]
    public async Task HarnessToken_ForNativeEvalRequiresMatchingPersistedRuntime()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-eval", "eval-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "eval-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("Native eval task", project.Id);
        var run = EvalRun.Create(project.Id, task.Id, Guid.NewGuid().ToString("N"), EvalCondition.WithBrief);
        run.Pin("provider/test", 0.2, "low", "read", 120, "revision", "dotnet test", "native");
        var payload = JsonSerializer.Serialize(new
        {
            evalRunId = run.Id,
            taskId = task.Id,
            runtime = "native",
            prompt = "Inspect the workspace."
        });

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            await using var db = Factory().CreateDbContext();
            db.Tasks.Add(task);
            db.EvalRuns.Add(run);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunEvalTurn, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var issued = await new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev()).HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.True(issued.Success, issued.Error);
        Assert.Equal(project.Id, issued.Value!.ProjectId);
        Assert.Null(issued.Value.AllowedMcpTools);

        using var dbCheck = Factory().CreateDbContext();
        var stored = await dbCheck.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(token => token.CommandId == commandId, TestContext.Current.CancellationToken);
        Assert.Equal(ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead, stored.Capabilities);
    }

    [Fact]
    public async Task HarnessToken_ForMafEvalRequiresMatchingPersistedRuntimeAndReadOnlyCapability()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("maf-eval", "eval-maf-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "eval-maf-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId, "{}", """{"agentRuntime":"maf"}""", instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("MAF eval task", project.Id);
        var run = EvalRun.Create(project.Id, task.Id, Guid.NewGuid().ToString("N"), EvalCondition.WithBrief);
        run.Pin("provider/test", 0.2, "high", "read", 120, "revision", "dotnet test", "maf");
        var payload = JsonSerializer.Serialize(new
        {
            evalRunId = run.Id,
            taskId = task.Id,
            runtime = "maf",
            prompt = "Inspect the workspace."
        });

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            await using var db = Factory().CreateDbContext();
            db.Tasks.Add(task);
            db.EvalRuns.Add(run);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/maf-eval"));
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunEvalTurn, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var tokenHandler = new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev());

        var staleRuntime = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(staleRuntime.Success);
        Assert.Contains("configured and active workstation runtimes", staleRuntime.Error, StringComparison.OrdinalIgnoreCase);

        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId,
                """{"agentRuntime":{"runtime":"maf","available":false,"healthy":false,"error":"MAF runtime is not ready"}}""",
                """{"agentRuntime":"maf"}""",
                instanceId)),
            TestContext.Current.CancellationToken);

        var unhealthyRuntime = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(unhealthyRuntime.Success);
        Assert.Equal(ErrorKind.Forbidden, unhealthyRuntime.Kind);
        Assert.Contains("unavailable or unhealthy", unhealthyRuntime.Error, StringComparison.OrdinalIgnoreCase);

        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId,
                """{"agentRuntime":{"runtime":"maf","available":true,"healthy":true}}""",
                """{"agentRuntime":"maf"}""",
                instanceId)),
            TestContext.Current.CancellationToken);

        var issued = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.True(issued.Success, issued.Error);
        Assert.Equal(project.Id, issued.Value!.ProjectId);
        Assert.Null(issued.Value.AllowedMcpTools);

        await using var verify = Factory().CreateDbContext();
        var stored = await verify.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(token => token.CommandId == commandId, TestContext.Current.CancellationToken);
        Assert.Equal(ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead, stored.Capabilities);
    }

    [Fact]
    public async Task HarnessToken_RejectsEvalPayloadWithDifferentRuntime()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-eval", "eval-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "eval-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("Native eval task", project.Id);
        var run = EvalRun.Create(project.Id, task.Id, Guid.NewGuid().ToString("N"), EvalCondition.WithBrief);
        run.Pin("provider/test", 0.2, "low", "read", 120, "revision", "dotnet test", "native");
        var payload = JsonSerializer.Serialize(new
        {
            evalRunId = run.Id,
            taskId = task.Id,
            runtime = "unsupported",
            prompt = "Try to use native tools."
        });

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            await using var db = Factory().CreateDbContext();
            db.Tasks.Add(task);
            db.EvalRuns.Add(run);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunEvalTurn, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var issued = await new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev()).HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.False(issued.Success);
        Assert.Equal(ErrorKind.Forbidden, issued.Kind);
    }

    [Fact]
    public async Task HarnessToken_ForActorPipeline_ReturnsToolsFromPersistedSubtaskScope()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-test", "harness-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "harness-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId,
                """{"agentRuntime":{"runtime":"maf","available":true,"healthy":true}}""",
                """{"agentRuntime":"native"}""",
                instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("Native pipeline task", project.Id);
        var subtask = Subtask.Create(
            "Implement and verify the requested change",
            task.Id,
            project.Id,
            ["read_file", "write_file", "run_command"],
            ["src"]);
        subtask.Start();
        var session = PipelineSession.Create(
            task.Id, project.Id, PipelineRole.Actor, "Work only on the assigned subtask.", subtask.Id);
        session.Launch();
        var payload = JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            taskId = task.Id,
            subtaskId = subtask.Id,
            sessionId = session.Id,
            role = "Actor",
            runtime = "native",
            prompt = session.PromptContext,
            model = "beacon-local/test-model"
        });

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            await using var db = Factory().CreateDbContext();
            db.Tasks.Add(task);
            db.Subtasks.Add(subtask);
            db.PipelineSessions.Add(session);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunPipelineSession, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var handler = new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev());

        var staleRuntime = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(staleRuntime.Success);
        Assert.Equal(ErrorKind.Forbidden, staleRuntime.Kind);
        Assert.Contains("configured and active workstation runtimes", staleRuntime.Error, StringComparison.OrdinalIgnoreCase);

        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId,
                """{"agentRuntime":{"runtime":"native","available":false,"healthy":false,"error":"Runtime health check failed"}}""",
                """{"agentRuntime":"native"}""",
                instanceId)),
            TestContext.Current.CancellationToken);

        var unhealthyRuntime = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(unhealthyRuntime.Success);
        Assert.Equal(ErrorKind.Forbidden, unhealthyRuntime.Kind);
        Assert.Contains("unavailable or unhealthy", unhealthyRuntime.Error, StringComparison.OrdinalIgnoreCase);

        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId,
                """{"agentRuntime":{"runtime":"native","available":true,"healthy":true}}""",
                """{"agentRuntime":"native"}""",
                instanceId)),
            TestContext.Current.CancellationToken);

        var issued = await handler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.True(issued.Success, issued.Error);
        Assert.Equal(new[] { "read_file", "write_file", "run_command" }, issued.Value!.AllowedMcpTools);
    }

    [Fact]
    public async Task HarnessToken_ForActorRechecksLocalMcpApprovalBeforeReleasingSecrets()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var secrets = TestProtectors.Dev();
        var server = new McpServerConfiguration(
            "github", "streamable-http",
            Endpoint: "https://mcp.example.test/mcp",
            Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer actor-secret-token" });
        await using (var db = Factory().CreateDbContext())
        {
            var storedProject = await db.Projects.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == project.Id, TestContext.Current.CancellationToken);
            storedProject.SetMcpServersCipher(secrets.Seal(JsonSerializer.Serialize(
                new[] { server }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-actor-mcp", "actor-mcp-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "actor-mcp-instance-" + Guid.NewGuid().ToString("N");
        string WorkstationJson(
            IReadOnlyList<ProjectMcpApprovalReport> reports, bool allowProjectMcpServers = true) =>
            JsonSerializer.Serialize(new
            {
                agentRuntime = "native",
                allowProjectMcpServers,
                projectMcpApprovals = reports
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var heartbeat = new HeartbeatDeviceHandler(Factory());
        var firstHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", WorkstationJson([]), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(firstHeartbeat.Success, firstHeartbeat.Error);

        var task = TaskItem.Create("Actor MCP token task", project.Id);
        task.PinPipelineDevice(deviceId);
        var subtask = Subtask.Create(
            "Use the granted GitHub MCP tools",
            task.Id,
            project.Id,
            ["mcp_github_search"],
            ["src"]);
        subtask.Start();
        var session = PipelineSession.Create(
            task.Id, project.Id, PipelineRole.Actor, "Use only the assigned GitHub MCP tools.", subtask.Id);
        session.Launch();
        var payload = JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            taskId = task.Id,
            subtaskId = subtask.Id,
            sessionId = session.Id,
            role = "Actor",
            prompt = session.PromptContext,
            model = "beacon-local/test-model"
        });

        Guid commandId;
        await using (var db = Factory().CreateDbContext())
        {
            db.Tasks.Add(task);
            db.Subtasks.Add(subtask);
            db.PipelineSessions.Add(session);
            db.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, deviceId, "/workspace/harness-token"));
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunPipelineSession, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var tokenHandler = new IssueHarnessTokenHandler(Factory(), secrets);
        var unapproved = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(unapproved.Success);
        Assert.Equal(ErrorKind.Forbidden, unapproved.Kind);
        Assert.Null(unapproved.Value);

        var report = new ProjectMcpApprovalReport(
            project.Id,
            server.Name,
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(project.Id, server),
            new string('a', 64));
        var approvedHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", WorkstationJson([report]), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(approvedHeartbeat.Success, approvedHeartbeat.Error);

        var approved = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.True(approved.Success, approved.Error);
        var approvedServer = Assert.Single(approved.Value!.McpServers!);
        Assert.Equal("Bearer actor-secret-token", approvedServer.Headers!["Authorization"]);
        Assert.Null(approved.Value.McpServersWithheldSecrets);

        var revokedHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId, "{}", WorkstationJson([], allowProjectMcpServers: false), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(revokedHeartbeat.Success, revokedHeartbeat.Error);
        var rejectedRefresh = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(rejectedRefresh.Success);
        Assert.Equal(ErrorKind.Forbidden, rejectedRefresh.Kind);

        await using var tokenDb = Factory().CreateDbContext();
        var previousToken = await tokenDb.ApiTokens.IgnoreQueryFilters()
            .SingleAsync(row => row.CommandId == commandId && row.ClientKind == ApiTokenClientKind.Harness,
                TestContext.Current.CancellationToken);
        Assert.NotNull(previousToken.RevokedAt);

        var unsafeLegacyServer = server with
        {
            Endpoint = "https://legacy-user:legacy-password@mcp.example.test/mcp?token=legacy-url-secret"
        };
        await using (var db = Factory().CreateDbContext())
        {
            var storedProject = await db.Projects.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == project.Id, TestContext.Current.CancellationToken);
            storedProject.SetMcpServersCipher(secrets.Seal(JsonSerializer.Serialize(
                new[] { unsafeLegacyServer }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var reenabledHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId, "{}", WorkstationJson([report]), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(reenabledHeartbeat.Success, reenabledHeartbeat.Error);
        var rejectedLegacyUrl = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(rejectedLegacyUrl.Success);
        Assert.Equal(ErrorKind.Forbidden, rejectedLegacyUrl.Kind);
        Assert.DoesNotContain("legacy-url-secret", rejectedLegacyUrl.Error ?? string.Empty);
        Assert.DoesNotContain("legacy-password", rejectedLegacyUrl.Error ?? string.Empty);

        var otherDeviceId = Guid.NewGuid();
        await using (var db = Factory().CreateDbContext())
        {
            var storedProject = await db.Projects.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == project.Id, TestContext.Current.CancellationToken);
            storedProject.SetMcpServersCipher(secrets.Seal(JsonSerializer.Serialize(
                new[] { server }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            await db.Tasks.IgnoreQueryFilters()
                .Where(row => row.Id == task.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    row => row.PipelineDeviceId, (Guid?)otherDeviceId), TestContext.Current.CancellationToken);
        }

        var repinnedHeartbeat = await heartbeat.HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                deviceId, "{}", WorkstationJson([report]), instanceId)),
            TestContext.Current.CancellationToken);
        Assert.True(repinnedHeartbeat.Success, repinnedHeartbeat.Error);
        var rejectedWrongDevice = await tokenHandler.HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);
        Assert.False(rejectedWrongDevice.Success);
        Assert.Equal(ErrorKind.Forbidden, rejectedWrongDevice.Kind);
        Assert.Contains("pinned to a different workstation", rejectedWrongDevice.Error ?? string.Empty);
        Assert.DoesNotContain("actor-secret-token", rejectedWrongDevice.Error ?? string.Empty);
    }

    [Fact]
    public async Task HarnessToken_RejectsPipelinePayloadThatDoesNotMatchPersistedSession()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-test", "harness-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "harness-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        var task = TaskItem.Create("Native pipeline task", project.Id);
        var session = PipelineSession.Create(task.Id, project.Id, PipelineRole.Planner, "Plan the task.");
        session.Launch();
        var payload = JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            taskId = task.Id,
            sessionId = session.Id,
            subtaskId = Guid.NewGuid(),
            role = "Actor",
            prompt = session.PromptContext,
            model = "beacon-local/test-model"
        });

        Guid commandId;
        using (TenantScope.EnterUnscoped())
        {
            await using var db = Factory().CreateDbContext();
            db.Tasks.Add(task);
            db.PipelineSessions.Add(session);
            var work = Domain.Entities.Devices.WorkstationCommand.Create(
                deviceId, WorkstationCommandKind.RunPipelineSession, payload, project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var actor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var issued = await new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev()).HandleAsync(
            new IssueHarnessTokenCommand(commandId, 1, actor), TestContext.Current.CancellationToken);

        Assert.False(issued.Success);
        Assert.Equal(ErrorKind.Forbidden, issued.Kind);
    }

    [Fact]
    public async Task HarnessToken_RejectsStaleGenerationAndNonDeviceActor()
    {
        var (owner, _, project) = await SeedOwnerAndMemberAsync();
        var device = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("native-test", "harness-" + Guid.NewGuid().ToString("N"), owner.Id)),
            TestContext.Current.CancellationToken);
        var deviceId = device.Value!.Id;
        var instanceId = "harness-instance-" + Guid.NewGuid().ToString("N");
        await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, "{}", "{}", instanceId)),
            TestContext.Current.CancellationToken);

        Guid commandId;
        await using (var db = Factory().CreateDbContext())
        {
            var work = Domain.Entities.Devices.WorkstationCommand.Create(deviceId, WorkstationCommandKind.ChatPrompt, "{}", project.Id, owner.Id);
            work.Claim(TimeSpan.FromMinutes(10), instanceId);
            db.WorkstationCommands.Add(work);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            commandId = work.Id;
        }

        var handler = new IssueHarnessTokenHandler(Factory(), TestProtectors.Dev());
        var deviceActor = new Application.Authorization.ActorContext(
            ActorType.Device, owner.Id, false, null, deviceId, null, null, ApiTokenCapability.None);
        var stale = await handler.HandleAsync(new IssueHarnessTokenCommand(commandId, 2, deviceActor), TestContext.Current.CancellationToken);
        Assert.False(stale.Success);

        var humanActor = new Application.Authorization.ActorContext(
            ActorType.Human, owner.Id, false, null, null, project.Id, null, ApiTokenCapability.None);
        var human = await handler.HandleAsync(new IssueHarnessTokenCommand(commandId, 1, humanActor), TestContext.Current.CancellationToken);
        Assert.False(human.Success);

        await using var verify = Factory().CreateDbContext();
        Assert.Empty(await verify.ApiTokens.IgnoreQueryFilters()
            .Where(t => t.CommandId == commandId)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

}
