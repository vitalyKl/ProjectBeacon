using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using ProjectBeacon.Web.Resources;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Domain.Entities.Content;
using ProjectBeacon.Domain.Entities.Agents;
using ProjectBeacon.Domain.Entities.Devices;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class TaskDetailRenderTests : BUnitRenderBase
{
    [Fact]
    public void TaskDetail_RendersWithTaskInfo()
    {
        // Arrange
        var task = DbContext.Tasks.First();

        // Act
        // Rendered through the popover host: the overflow-menu items only exist in the
        // DOM when a MudPopoverProvider is in the render tree (MudBlazor 9 teleports them).
        var cut = Bunit.Render<TaskDetailPopoverHost>(builder => builder.Add(c => c.TaskId, task.Id));

        // Assert
        var html = cut.Markup;
        Assert.Contains(task.Title, html);
        Assert.Contains("beacon-task-hero", html);
        Assert.Contains("beacon-task-grid", html);
        Assert.Contains("beacon-task-details-nav", html);
        Assert.DoesNotContain("beacon-task-tabs", html);
        Assert.Contains("beacon-state", html);
        Assert.Contains("Start task", html);
        // Delete now lives in the task overflow menu; open it to reach the item.
        cut.Find("[data-testid='task-more-menu']").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='task-delete']")));
    }




    [Fact]
    public void TaskDetail_OffersChatBoundToTheCurrentTask()
    {
        var task = DbContext.Tasks.First();
        var cut = Bunit.Render<ProjectBeacon.Web.Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        var link = cut.Find($"a[href='/chat?taskId={task.Id:D}']");
        Assert.Contains("Chat", link.TextContent);
    }

    [Fact]
    public void TaskDetail_SecondaryDetailsAreCollapsedUntilSelected()
    {
        var task = DbContext.Tasks.First();
        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Empty(cut.FindAll("[data-testid='task-details-review-panel']"));

        cut.Find("[data-testid='task-details-review']").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='task-details-review-panel']")));

        cut.Find("[data-testid='task-details-review']").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid='task-details-review-panel']")));
    }

    [Fact]
    public void TaskDetail_ReviewerPanelLoadsOnTheNormalLoadPathAndShowsTheAssignedReviewerLogin()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var assigner = DbContext.Users.Single();
        var reviewer = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "panel-reviewer", "panel-reviewer@example.test", "hash");
        DbContext.Users.Add(reviewer);
        DbContext.ProjectMembers.Add(
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
                project.Id, reviewer.Id, MemberRole.Member));
        DbContext.TaskReviewerAssignments.Add(
            ProjectBeacon.Domain.Entities.Tasks.TaskReviewerAssignment.Create(
                task.Id, project.Id, reviewer.Id, assigner.Id, DateTime.UtcNow));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        // The panel must resolve on the primary load path, not only on task-load recovery:
        // the assigned reviewer's login appears without any retry or poll cycle.
        // Reviewer data is grouped with the other review details and remains collapsed by default.
        cut.Find("[data-testid='task-details-review']").Click();
        cut.WaitForAssertion(() => Assert.Contains("panel-reviewer", cut.Markup));
    }

    [Fact]
    public void TaskDetail_DiscussionShowsSafeAuthorLabelsAndLocalTimeWithoutMemberIdentity()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var currentUser = DbContext.Users.Single();
        var participant = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "discussion-participant", "discussion-participant@example.test", "hash");
        DbContext.Users.Add(participant);
        DbContext.ProjectMembers.Add(
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
                project.Id, participant.Id, MemberRole.Member));
        DbContext.TaskComments.AddRange(
            ProjectBeacon.Domain.Entities.Tasks.TaskComment.Create(
                "A comment from the current user.", task.Id, currentUser.Id),
            ProjectBeacon.Domain.Entities.Tasks.TaskComment.Create(
                "A comment from another participant.", task.Id, participant.Id));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));
        cut.Find("[data-testid='task-details-discussion']").Click();
        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();

        Assert.Contains("A comment from the current user.", cut.Markup);
        Assert.Contains("A comment from another participant.", cut.Markup);
        Assert.Contains(localizer["TaskCommentYou"].Value, cut.Markup);
        Assert.Contains(localizer["TaskCommentParticipant"].Value, cut.Markup);
        Assert.DoesNotContain(participant.Email, cut.Markup);
        Assert.DoesNotContain(participant.Login, cut.Markup);
        Assert.DoesNotContain(participant.Id.ToString(), cut.Markup);
        Assert.Equal(2, cut.FindAll(".beacon-task-comment [data-local-time-format='g']").Count);
    }

    [Fact]
    public void TaskPipelinePanel_ShowsTypedExternalGitHubMergeProof()
    {
        var task = DbContext.Tasks.First();
        var proof = new RemoteLandingProofDto(
            "owner/repository",
            42,
            "https://github.com/owner/repository/pull/42",
            $"beacon/task/{task.Id:N}",
            "main",
            new string('a', 40),
            new string('b', 40),
            new string('c', 40),
            DateTime.UtcNow.AddMinutes(-2),
            DateTime.UtcNow.AddMinutes(-1));
        var pipeline = new PipelineStateDto(
            task.Id,
            task.Title,
            Domain.Enums.TaskItemStatus.Done,
            Domain.Enums.TaskPipelineStage.Closed,
            null,
            [],
            [],
            [],
            RemoteLandingProof: proof);

        var cut = Bunit.Render<Features.Tasks.TaskPipelinePanel>(
            builder => builder.Add(component => component.Pipeline, pipeline));

        var link = cut.Find("a[href='https://github.com/owner/repository/pull/42']");
        Assert.Contains("owner/repository #42", link.TextContent);
        Assert.Equal("_blank", link.GetAttribute("target"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Contains("Verified GitHub merge", cut.Markup);
        Assert.Contains(new string('a', 40), cut.Markup);
        Assert.Contains(new string('b', 40), cut.Markup);
    }

    [Fact]
    public void TaskDetail_ShowsWorkstationChoiceWhenMultipleNativeRuntimesAreOnline()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var firstDevice = DbContext.DaemonDevices.Single();
        firstDevice.Heartbeat("{}", """{"agentRuntime":"native"}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(
            project.Id, firstDevice.Id, "/workspace/first"));

        var secondDevice = DaemonDevice.Create(
            "second-native-workstation",
            user.Id,
            "second-fingerprint-" + Guid.NewGuid().ToString("N"),
            "second-token-hash-" + Guid.NewGuid().ToString("N"),
            "second-token-prefix");
        secondDevice.Heartbeat("{}", """{"agentRuntime":"native"}""");
        DbContext.DaemonDevices.Add(secondDevice);
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(
            project.Id, secondDevice.Id, "/workspace/second"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.NotEmpty(cut.FindAll("[data-testid='task-pipeline-workstation']"));
        Assert.Contains("Workstation for this task", cut.Markup);
    }

    [Fact]
    public void TaskDetail_ProjectMemberCanEditButCannotSeeTaskDeleteAction()
    {
        var task = DbContext.Tasks.First();
        // An active pipeline renders the overflow menu for every role, so the member
        // gate below is exercised deterministically (cold review PB-65).
        task.StartPipeline();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var ownerMembership = DbContext.ProjectMembers.Single(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner);
        DbContext.ProjectMembers.Remove(ownerMembership);
        DbContext.ProjectMembers.Add(
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        // Popover host: menu items only render in the DOM with a MudPopoverProvider present.
        var cut = Bunit.Render<TaskDetailPopoverHost>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains(task.Title, cut.Markup);
        Assert.Contains("Edit", cut.Markup);
        // Delete lives in the overflow menu now: open it and prove the item-level gate —
        // cancel/restart are present for the active pipeline, delete is not for a member.
        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();
        cut.Find("[data-testid='task-more-menu']").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role='menuitem']")));
        var menuItems = cut.FindAll("[role='menuitem']");
        Assert.Contains(menuItems, item => item.TextContent.Contains(
            localizer["CancelPipeline"].Value, StringComparison.Ordinal));
        Assert.Contains(menuItems, item => item.TextContent.Contains(
            localizer["RestartPipeline"].Value, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("[data-testid='task-delete']"));
    }

    [Fact]
    public void TaskDetail_ProjectMemberCanAddChecklistStepsButCannotToggleOrDeleteThem()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        DbContext.TaskSteps.Add(ProjectBeacon.Domain.Entities.Tasks.TaskStep.Create(
            task.Id, project.Id, "Member-visible checklist", 0));
        var ownerMembership = DbContext.ProjectMembers.Single(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner);
        DbContext.ProjectMembers.Remove(ownerMembership);
        DbContext.ProjectMembers.Add(
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("Member-visible checklist", cut.Markup);
        Assert.NotEmpty(cut.FindAll("[data-testid='task-step-status']"));
        Assert.Empty(cut.FindAll("[data-testid='task-step-toggle']"));
        Assert.Empty(cut.FindAll("[data-testid='task-step-delete']"));
        Assert.Contains("Add step", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TaskDetail_ProjectOwnerCanToggleAndDeleteChecklistSteps()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        DbContext.TaskSteps.Add(ProjectBeacon.Domain.Entities.Tasks.TaskStep.Create(
            task.Id, project.Id, "Owner-managed checklist", 0));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("Owner-managed checklist", cut.Markup);
        Assert.NotEmpty(cut.FindAll("[data-testid='task-step-toggle']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='task-step-delete']"));
    }

    [Fact]
    public void TaskDetail_ShowsVersionImpactAndReviewerDecisionWhenReleaseManagementIsEnabled()
    {
        var project = DbContext.Projects.Single();
        var task = DbContext.Tasks.First();
        var user = DbContext.Users.Single();
        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "true"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        project.SetVersionPolicyJson(ProjectBeacon.Domain.Entities.Projects.ProjectVersionPolicyCatalog.Serialize(
            new ProjectBeacon.Domain.Entities.Projects.ProjectVersionPolicy(
                "NumericComponents", 4, null, "v{version}", false,
                [new ProjectBeacon.Domain.Entities.Projects.ProjectVersionSourcePolicy(
                    "Directory.Build.props", "Xml", "//Version")],
                ReleaseManagementEnabled: true)));
        task.SetVersionImpact("minor", "Adds an optional API capability without breaking existing clients.");
        task.ReviewVersionImpact(
            "Confirmed", "The change is backward-compatible and the impact is correctly classified.", Guid.NewGuid());
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));
        var localizer = Bunit.Services.GetRequiredService<IStringLocalizer<global::ProjectBeacon.Web.Resources.Web>>();

        Assert.Contains("task-version-impact", cut.Markup);
        Assert.Contains(localizer["TaskVersionImpactTitle"].Value, cut.Markup);
        Assert.Contains(localizer["TaskVersionImpactMinor"].Value, cut.Markup);
        Assert.Contains(localizer["TaskVersionImpactConfirmed"].Value, cut.Markup);
        Assert.Contains("Adds an optional API capability without breaking existing clients.", cut.Markup);
        Assert.Contains("The change is backward-compatible and the impact is correctly classified.", cut.Markup);
    }

    [Fact]
    public void TaskDetail_HidesGitSyncActionFromProjectMembersWithoutAdminRole()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var owner = DbContext.ProjectMembers.Single(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner);
        var member = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "regular-member", "regular-member@example.test", "hash");
        DbContext.Users.Add(member);
        DbContext.ProjectMembers.Add(
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(project.Id, member.Id, MemberRole.Member));

        var device = DbContext.Set<DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        DbContext.WorkstationCommands.Add(WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.GitSync,
            System.Text.Json.JsonSerializer.Serialize(new { projectId = project.Id, mode = "PullFastForward" }),
            project.Id,
            owner.UserId));
        DbContext.SaveChanges();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "regular-member",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, member.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.DoesNotContain("task-repository-sync", cut.Markup);
        Assert.Contains("The Git operation is still running. This page will keep checking its status automatically.", cut.Markup);
    }

    [Fact]
    public void TaskDetail_RestoresPendingGitSyncCommandAfterPageReload()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var device = DbContext.Set<DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        DbContext.WorkstationCommands.Add(WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.GitSync,
            System.Text.Json.JsonSerializer.Serialize(new { projectId = project.Id, mode = "PullFastForward" }),
            project.Id,
            user.Id));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.DoesNotContain("task-repository-sync", cut.Markup);
        Assert.Contains("The Git operation is still running. This page will keep checking its status automatically.", cut.Markup);
        Assert.True(cut.Find("[data-testid='task-pipeline-start']").HasAttribute("disabled"));
    }

    [Fact]
    public void TaskDetail_DoesNotBlockPipelineForGitSyncOnAnotherWorkstation()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var plannerBackend = LocalModelBackend.Create(
            "task-detail-planner-other-sync",
            ModelBackendType.LlamaCpp,
            "llama-server -m model.gguf",
            8192,
            60,
            user.Id);
        DbContext.LocalModelBackends.Add(plannerBackend);
        DbContext.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, plannerBackend.Id, project.Id));

        var selectedDevice = DbContext.Set<DaemonDevice>().Single();
        selectedDevice.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, selectedDevice.Id, "/workspace/selected"));

        var otherUser = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "other-workstation", "other-workstation@example.test", "hash");
        var otherDevice = DaemonDevice.Create(
            "other-workstation",
            otherUser.Id,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N"));
        otherDevice.Heartbeat(
            """{"capabilities":["git-sync-v1"]}""",
            """{"agentRuntime":"external"}""");
        DbContext.Users.Add(otherUser);
        DbContext.DaemonDevices.Add(otherDevice);
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, otherDevice.Id, "/workspace/other"));
        var command = WorkstationCommand.Create(
            otherDevice.Id,
            WorkstationCommandKind.GitSync,
            System.Text.Json.JsonSerializer.Serialize(new { projectId = project.Id, mode = "PullFastForward" }),
            project.Id,
            user.Id);
        command.Claim(TimeSpan.FromMinutes(5), "other-workstation-instance");
        DbContext.WorkstationCommands.Add(command);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("task-repository-sync", cut.Markup);
        Assert.False(cut.Find("[data-testid='task-pipeline-start']").HasAttribute("disabled"));
    }

    [Fact]
    public void TaskDetail_ShowsBehindAndDirtyWarningsWithoutBlocking()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var plannerBackend = LocalModelBackend.Create(
            "task-detail-planner",
            ModelBackendType.LlamaCpp,
            "llama-server -m model.gguf",
            8192,
            60,
            user.Id);
        DbContext.LocalModelBackends.Add(plannerBackend);
        DbContext.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, plannerBackend.Id, project.Id));

        var device = DbContext.Set<DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        var command = WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.GitSync,
            System.Text.Json.JsonSerializer.Serialize(new { projectId = project.Id, mode = "Status" }),
            project.Id,
            user.Id);
        command.Succeed(
            """{"branch":"feature/task-work","upstream":"origin/feature/task-work","ahead":0,"behind":3,"clean":false,"detached":false,"hasUpstream":true,"diverged":false,"headBefore":"0123456789abcdef0123456789abcdef01234567","headAfter":"0123456789abcdef0123456789abcdef01234567","outcome":"UpToDate","reasonCode":null,"stderr":null}""");
        DbContext.WorkstationCommands.Add(command);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("repository-behind-warning", cut.Markup);
        Assert.Contains("3 commit(s) behind", cut.Markup);
        Assert.Contains("Local changes are present.", cut.Markup);
        Assert.Contains("feature/task-work", cut.Markup);
        Assert.Contains("href=\"/project/settings\"", cut.Markup);
        Assert.Contains("task-repository-sync", cut.Markup);
        Assert.Contains("Start task", cut.Markup);
        Assert.False(cut.Find("[data-testid='task-pipeline-start']").HasAttribute("disabled"));
    }

    [Fact]
    public void TaskDetail_ShowsNonBlockingWarningBeforeFirstGitSync()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var plannerBackend = LocalModelBackend.Create(
            "task-detail-first-sync-planner",
            ModelBackendType.LlamaCpp,
            "llama-server -m model.gguf",
            8192,
            60,
            user.Id);
        DbContext.LocalModelBackends.Add(plannerBackend);
        DbContext.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, plannerBackend.Id, project.Id));

        var device = DbContext.Set<DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("repository-sync-reason", cut.Markup);
        Assert.Contains("This repository has not been checked yet.", cut.Markup);
        Assert.Contains("task-repository-sync", cut.Markup);
        Assert.False(cut.Find("[data-testid='task-pipeline-start']").HasAttribute("disabled"));
    }

    [Fact]
    public void TaskDetail_ShowsPlannerBlockerAlongsideFirstSyncWarning()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var device = DbContext.Set<DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("repository-sync-reason", cut.Markup);
        Assert.Contains("This repository has not been checked yet.", cut.Markup);
        Assert.Contains("No model is configured for the Planner role.", cut.Markup);
        Assert.True(cut.Find("[data-testid='task-pipeline-start']").HasAttribute("disabled"));
    }

    [Fact]
    public void TaskDetail_ShowsNoUpstreamReasonWhenRepositoryIsNotBehind()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        var user = DbContext.Users.Single();
        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var device = DbContext.Set<DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectRuntime.Create(project.Id, device.Id, "/workspace/project"));
        var command = WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.GitSync,
            System.Text.Json.JsonSerializer.Serialize(new { projectId = project.Id, mode = "Status" }),
            project.Id,
            user.Id);
        var head = "0123456789abcdef0123456789abcdef01234567";
        command.Succeed(
            $$"""{"branch":"main","upstream":null,"ahead":0,"behind":0,"clean":true,"detached":false,"hasUpstream":false,"diverged":false,"headBefore":"{{head}}","headAfter":"{{head}}","outcome":"UpToDate","reasonCode":null,"stderr":null}""");
        DbContext.WorkstationCommands.Add(command);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        Assert.Contains("repository-sync-reason", cut.Markup);
        Assert.Contains("The current branch has no configured upstream.", cut.Markup);
    }

    [Fact]
    public void TaskDetail_RendersTaskTitle()
    {
        // Arrange
        var task = DbContext.Tasks.First();

        // Act
        var cut = Bunit.Render<Features.Tasks.TaskDetail>(builder => builder.Add(c => c.TaskId, task.Id));

        // Assert
        var html = cut.Markup;
        Assert.Contains(task.Title, html);
    }

    [Fact]
    public void TaskDetail_ExposesTaskProposalsInTheReviewSection()
    {
        var task = DbContext.Tasks.First();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        cut.Find("[data-testid='task-details-review']").Click();
        Assert.Contains("This task has no proposals.", cut.Markup);
    }

    [Fact]
    public void TaskDetail_RendersPageStructure()
    {
        // Arrange
        var task = DbContext.Tasks.First();

        // Act
        var cut = Bunit.Render<Features.Tasks.TaskDetail>(builder => builder.Add(c => c.TaskId, task.Id));

        // Assert
        var html = cut.Markup;
        Assert.Contains("task", html);
    }
    [Fact]
    public async Task TaskDetail_RestoresTaskDescriptionFromHistoryAsANewRevision()
    {
        var project = DbContext.Projects.Single();
        var task = ProjectBeacon.Domain.Entities.Tasks.TaskItem.Create("Task history restore", project.Id);
        DbContext.Tasks.Add(task);
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var user = DbContext.Users.Single();
        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var writer = new ContentWriter();
        task.Update(description: "Original task goal");
        writer.AddVersion(DbContext, task, "Human", user.Id.ToString("D"));
        await DbContext.SaveChangesAsync(CancellationToken.None);

        task.Update(description: "Current task goal");
        var saved = await writer.SaveAsync(
            DbContext, task, "Human", user.Id.ToString("D"), CancellationToken.None);
        Assert.True(saved.Success, saved.Error);
        Assert.Equal(3, saved.Value);

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));

        // Content history is grouped with task context and files.
        cut.Find("[data-testid='task-details-context']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='task-content-history']")));

        cut.Find("[data-testid='task-content-history']").Click();

        var revisionTime = cut.Find("[data-testid='task-history-panel-2'] time[data-local-time]");
        Assert.Equal("g", revisionTime.GetAttribute("data-local-time-format"));

        Assert.Contains("Current task goal", cut.Markup);
        cut.Find("[data-testid='task-history-panel-2'] .mud-expand-panel-header").Click();

        Assert.Contains("Original task goal", cut.Markup);
        Assert.Contains("restore-task-revision-2", cut.Markup);
        cut.Find("[data-testid='restore-task-revision-2']").Click();

        await DbContext.Entry(task).ReloadAsync(CancellationToken.None);
        Assert.Equal("Original task goal", task.Description);
        Assert.Equal(4, task.ContentRevision);

        var history = await DbContext.ContentVersions
            .Where(version => version.TargetKind == ContentTargetKind.TaskDescription
                && version.TargetId == task.Id)
            .OrderBy(version => version.Revision)
            .ToListAsync(CancellationToken.None);
        Assert.Equal(new[] { 2, 3, 4 }, history.Select(version => version.Revision).ToArray());
        Assert.Contains("Original task goal", cut.Markup);
        cut.Find("[data-testid='task-history-panel-4']");
    }


    [Fact]
    public void TaskDetail_ShowsPublishedAgentReportUsingAuthorizedWorkspaceReads()
    {
        var task = DbContext.Tasks.First();
        var project = DbContext.Projects.Single();
        DbContext.TaskWorkspaceSections.Add(ProjectBeacon.Domain.Entities.Tasks.TaskWorkspaceSection.Create(
            task.Id,
            project.Id,
            "report/planner",
            "Planner final report",
            "Plan is ready for review.",
            "Report",
            "Full planner report body.",
            "ApiToken",
            "review-token",
            "Planner",
            authorProfileKey: "Planner profile"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Tasks.TaskDetail>(
            builder => builder.Add(component => component.TaskId, task.Id));
        cut.Find("[data-testid='task-details-review']").Click();

        Assert.Contains("Planner profile", cut.Markup);
        Assert.Contains("Plan is ready for review.", cut.Markup);

        cut.Find("[data-testid='agent-report-open']").Click();

        Assert.Contains("Full planner report body.", cut.Markup);
    }

}
