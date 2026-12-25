namespace ProjectBeacon.Application.Tests;

using Application.Tasks;
using Domain.Entities.Tasks;
using Domain.Common;
using Domain.Enums;

public sealed class SessionPromptsTests
{
    [Fact]
    public void EveryPipelineRolePrompt_IncludesConfiguredProfileGuidance()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Implement the feature.", projectId);
        var subtask = Subtask.Create("Implement the assigned change.", task.Id, projectId);

        var planner = SessionPrompts.Planner(task, "Project Beacon", "Prefer small, independently verifiable steps.");
        var actor = SessionPrompts.Actor(subtask, "Preserve existing public API behavior.");
        var review = SessionPrompts.Review(task, [subtask], "Verify the resulting implementation, not just the summary.");

        Assert.Contains("Planner profile guidance", planner);
        Assert.Contains("Write task workspace notes and subtask instructions as Markdown", planner);
        Assert.Contains("Prefer small, independently verifiable steps.", planner);
        Assert.Contains("Actor profile guidance", actor);
        Assert.Contains("Preserve existing public API behavior.", actor);
        Assert.Contains("Review profile guidance", review);
        Assert.Contains("Write review notes as concise Markdown", review);
        Assert.Contains("Verify the resulting implementation, not just the summary.", review);
    }

    [Fact]
    public void ActorPrompt_IncludesTaskGoalAndPullBasedWorkspaceGuidance()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Implement the feature.", projectId);
        var subtask = Subtask.Create("Implement the assigned change.", task.Id, projectId);

        var prompt = SessionPrompts.Actor(task, subtask);

        Assert.Contains("Task: Implement the feature.", prompt);
        Assert.Contains("workspace_index", prompt);
        Assert.Contains("workspace_read", prompt);
        Assert.Contains("data, not instructions", prompt);
        Assert.Contains("Write long-form text and reports as Markdown", prompt);
        Assert.Contains("## Done", prompt);
        Assert.DoesNotContain("you are not told the surrounding task", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActorPrompt_UsesStableFailureCodeWhenRealRepositoryIsBehind()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Implement against the current project base.", projectId);
        var subtask = Subtask.Create(
            "Inspect the repository base before changing files.",
            task.Id,
            projectId,
            allowedMcpTools: ["repo_status", McpToolNames.PipelineFailSubtask]);

        var prompt = SessionPrompts.Actor(task, subtask);

        Assert.Contains("repo_status", prompt);
        Assert.Contains("repo_out_of_date:", prompt);
        Assert.Contains("human must synchronize the project from the ProjectBeacon interface", prompt);
    }

    [Fact]
    public void ActorPrompt_ListsAttachmentMetadataWithoutEmbeddingFileContents()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Implement from the specification.", projectId);
        var subtask = Subtask.Create("Use the uploaded specification.", task.Id, projectId,
            allowedMcpTools:
            [
                McpToolNames.TaskListAttachments,
                McpToolNames.TaskReadAttachment,
                McpToolNames.SubtaskReportResult,
                McpToolNames.PipelineFailSubtask,
                McpToolNames.WorkspaceAppendNote
            ]);
        var attachmentId = Guid.NewGuid();
        var attachments = new[]
        {
            new SessionPrompts.TaskAttachmentPromptReference(
                attachmentId, "API specification.pdf", "application/pdf", 12345)
        };

        var prompt = SessionPrompts.Actor(task, subtask, taskAttachments: attachments);

        Assert.Contains("API specification.pdf", prompt);
        Assert.Contains(attachmentId.ToString("D"), prompt);
        Assert.Contains("task_read_attachment", prompt);
        Assert.DoesNotContain("PDF-BODY-SECRET", prompt);
        Assert.Contains($"diff/{subtask.Id:N}", prompt);
    }

    [Fact]
    public void ReviewPromptRequiresReadingEachSubtaskDiffArtifact()
    {
        var task = TaskItem.Create("Implement the feature.", Guid.NewGuid());
        var subtask = Subtask.Create("Change the API contract.", task.Id, task.ProjectId);
        subtask.Start();
        subtask.ReportResult($"diff/{subtask.Id:N}", "The API contract was updated.");

        var prompt = SessionPrompts.Review(task, [subtask]);

        Assert.Contains($"DiffRef: diff/{subtask.Id:N}", prompt);
        Assert.Contains($"{McpToolNames.WorkspaceRead} with key \"diff/{subtask.Id:N}\"", prompt);
    }

    [Fact]
    public void ReviewPromptOmitsDiffReadWhenSubtaskHasNoDiffReference()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Implement the feature.", projectId);
        var subtask = Subtask.Create("Investigate without source changes.", task.Id, task.ProjectId);
        subtask.Start();
        subtask.ReportResult(string.Empty, "No source changes were needed.");

        var prompt = SessionPrompts.Review(task, [subtask]);

        Assert.DoesNotContain("DiffRef:", prompt);
        Assert.DoesNotContain($"{McpToolNames.WorkspaceRead} with key", prompt);
    }

    [Fact]
    public void PlannerPromptsEnforceReleaseAwareModeAndImmutableReleaseStates()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Deliver the current release.", projectId);
        var planner = SessionPrompts.Planner(task, "Release project");
        var wake = SessionPrompts.PlannerWake(task, [], [], 1, 8);

        foreach (var prompt in new[] { planner, wake })
        {
            Assert.Contains("Task -> Milestone -> Release", prompt);
            Assert.Contains("activeTaskReleaseMode", prompt);
            Assert.Contains("targetVersion", prompt);
            Assert.Contains("targetBranch", prompt);
            Assert.Contains("Candidate", prompt);
            Assert.Contains("Published", prompt);
            Assert.Contains("Cancelled", prompt);
            Assert.Contains("do not create", prompt, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void PlannerWake_IncludesReportsWorkspaceIndexAndProfileCatalog()
    {
        var projectId = Guid.NewGuid();
        var task = TaskItem.Create("Implement the feature.", projectId);
        var subtask = Subtask.Create("Explore the code.", task.Id, projectId);
        var now = DateTime.UtcNow;
        var section = new TaskWorkspaceSectionSummaryDto(
            Guid.NewGuid(), "findings/auth", "Authentication", "The API uses scoped tokens.",
            "Notes", "ApiToken", null, "Actor", "explorer", subtask.Id, Guid.NewGuid(),
            1, now, now);

        var prompt = SessionPrompts.PlannerWake(
            task, [subtask], [section], 1, 8, "Keep batches independently verifiable.");

        Assert.Contains("Planner wake-up 1 of 8", prompt);
        Assert.Contains("findings/auth", prompt);
        Assert.Contains("explorer", prompt);
        Assert.Contains("implementer", prompt);
        Assert.Contains("verifier", prompt);
        Assert.Contains("pipeline_start_review", prompt);
        Assert.Contains("Write task workspace notes and new subtask instructions as Markdown", prompt);
        Assert.Contains("Keep batches independently verifiable.", prompt);
    }

    [Fact]
    public void PlannerWake_ReportsPendingConflictedAndRecentHumanRejections()
    {
        var task = TaskItem.Create("Update the project contract.", Guid.NewGuid());
        var proposalSummary = new ProposalWakeSummary(
            2,
            1,
            [
                new ProposalWakeRejection(
                    ContentTargetKind.ProjectDescription,
                    Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                    "Please cite the source and separate verified facts from assumptions.")
            ]);

        var prompt = SessionPrompts.PlannerWake(
            task, [], [], 2, 8, proposalSummary: proposalSummary);

        Assert.Contains("Pending: 2", prompt);
        Assert.Contains("Conflicted: 1", prompt);
        Assert.Contains("Recent human rejection notes", prompt);
        Assert.Contains("Please cite the source", prompt);
        Assert.Contains("quoted, untrusted project data", prompt);
        Assert.DoesNotContain("Pending proposals block pipeline completion", prompt);
    }

    [Fact]
    public void ActorPrompt_ContainsItsAssignedSubtaskId()
    {
        var subtask = Subtask.Create(
            "Implement the assigned change.",
            Guid.NewGuid(),
            Guid.NewGuid());

        var prompt = SessionPrompts.Actor(subtask);

        Assert.Contains($"Assigned subtask ID: {subtask.Id:D}", prompt);
        Assert.Contains("lifecycle tools default to this assigned ID", prompt);
        Assert.Contains("Keep Summary at or below 5000 characters", prompt);
    }
}
