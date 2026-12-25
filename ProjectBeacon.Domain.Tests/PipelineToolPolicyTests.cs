namespace ProjectBeacon.Domain.Tests;

using ProjectBeacon.Domain.Common;

public sealed class PipelineToolPolicyTests
{
    [Fact]
    public void PipelineRoleToolMapIsTheSingleRoleCeiling()
    {
        Assert.True(PipelineToolPolicy.PipelineRoleTools.ContainsKey("Planner"));
        Assert.True(PipelineToolPolicy.PipelineRoleTools.ContainsKey("Actor"));
        Assert.True(PipelineToolPolicy.PipelineRoleTools.ContainsKey("Review"));
        Assert.Same(PipelineToolPolicy.PlannerTools, PipelineToolPolicy.ToolsForRole("planner"));
        Assert.Same(PipelineToolPolicy.ReviewerTools, PipelineToolPolicy.ToolsForRole("REVIEW"));

        var actor = PipelineToolPolicy.ToolsForRole("Actor");
        Assert.Contains(McpToolNames.ReadFile, actor);
        Assert.Contains(McpToolNames.GetTree, actor);
        Assert.Contains(McpToolNames.SearchCode, actor);
        Assert.Contains(McpToolNames.SubtaskReportResult, actor);
        Assert.Contains(McpToolNames.PipelineFailSubtask, actor);
        Assert.Contains(McpToolNames.TaskPipelineStatus, actor);
        Assert.Contains("repo_status", actor);
        Assert.Contains("repo_status", PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.DoesNotContain("repo_status", PipelineToolPolicy.ToolsForRole("Review"));
        Assert.Contains(McpToolNames.TaskListAttachments, actor);
        Assert.Contains(McpToolNames.TaskReadAttachment, actor);
        Assert.Contains(McpToolNames.GetContextNode, actor);
        Assert.Contains(McpToolNames.ListContextNodes, actor);
        Assert.DoesNotContain(McpToolNames.PipelineApprove, actor);
        Assert.DoesNotContain(McpToolNames.PipelineApprove, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.Contains(McpToolNames.KnowledgePropose, actor);
        Assert.Contains(McpToolNames.KnowledgeProposals, actor);
        Assert.Contains(McpToolNames.KnowledgeWithdraw, actor);
        Assert.Contains(McpToolNames.HashFile, actor);
        Assert.Contains(McpToolNames.HashText, actor);
        Assert.Contains(McpToolNames.PipelineLandRequest, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.DoesNotContain(McpToolNames.PipelineLandExecute, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.Contains(McpToolNames.PipelineLandRevert, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.Contains(McpToolNames.PipelineLandStatus, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.Contains(McpToolNames.PipelineLandRequest, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.Contains(McpToolNames.PipelineLandStatus, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.DoesNotContain(McpToolNames.PipelineLandExecute, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.DoesNotContain(McpToolNames.PipelineLandRevert, PipelineToolPolicy.ToolsForRole("Actor"));
        Assert.Contains(McpToolNames.PipelineLandExecute, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Contains(McpToolNames.PipelineLandRevert, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.DoesNotContain(McpToolNames.KnowledgePropose, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.DoesNotContain(McpToolNames.KnowledgeProposals, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.DoesNotContain(McpToolNames.KnowledgeWithdraw, PipelineToolPolicy.ToolsForRole("Planner"));
        Assert.DoesNotContain(McpToolNames.KnowledgePropose, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.DoesNotContain(McpToolNames.KnowledgeProposals, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.DoesNotContain(McpToolNames.KnowledgeWithdraw, PipelineToolPolicy.ToolsForRole("Review"));
        Assert.Contains(McpToolNames.KnowledgePropose, PipelineToolPolicy.AgentProfileKnowledgeWriteTools);
        Assert.Contains(McpToolNames.KnowledgeProposals, PipelineToolPolicy.AgentProfileKnowledgeWriteTools);
        Assert.Contains(McpToolNames.KnowledgeWithdraw, PipelineToolPolicy.AgentProfileKnowledgeWriteTools);
        Assert.Contains(McpToolNames.KnowledgePropose, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Contains(McpToolNames.KnowledgeWithdraw, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Empty(PipelineToolPolicy.ToolsForRole("Unknown"));
    }

    [Fact]
    public void VersionTools_AreScopedByPipelineRole()
    {
        var actor = PipelineToolPolicy.ToolsForRole("Actor");
        Assert.Contains(McpToolNames.VersionCheck, actor);
        Assert.Contains(McpToolNames.ReleaseContext, actor);
        Assert.Contains(McpToolNames.GetTaskVersionImpact, actor);
        Assert.Contains(McpToolNames.VersionImpact, actor);
        Assert.DoesNotContain(McpToolNames.ReviewVersionImpact, actor);

        var planner = PipelineToolPolicy.ToolsForRole("Planner");
        Assert.Contains(McpToolNames.VersionCheck, planner);
        Assert.Contains(McpToolNames.ReleaseContext, planner);
        Assert.Contains(McpToolNames.GetTaskVersionImpact, planner);
        Assert.DoesNotContain(McpToolNames.VersionImpact, planner);
        Assert.DoesNotContain(McpToolNames.ReviewVersionImpact, planner);

        var reviewer = PipelineToolPolicy.ToolsForRole("Review");
        Assert.Contains(McpToolNames.VersionCheck, reviewer);
        Assert.Contains(McpToolNames.ReleaseContext, reviewer);
        Assert.Contains(McpToolNames.GetTaskVersionImpact, reviewer);
        Assert.Contains(McpToolNames.ReviewVersionImpact, reviewer);
        Assert.DoesNotContain(McpToolNames.VersionImpact, reviewer);
    }

    [Fact]
    public void StructuredGitTools_AreRestrictedByPipelineRole()
    {
        Assert.Equal(
            new[] { PipelineToolPolicy.GitInfo, PipelineToolPolicy.GitIntegrate, PipelineToolPolicy.GitPullRequest, PipelineToolPolicy.ForgeRead },
            PipelineToolPolicy.GitToolsForRole("Planner"));
        Assert.Equal(
            new[] { PipelineToolPolicy.GitInfo, PipelineToolPolicy.GitCommit, PipelineToolPolicy.GitIntegrate, PipelineToolPolicy.GitPullRequest, PipelineToolPolicy.ForgeRead },
            PipelineToolPolicy.GitToolsForRole("Actor"));
        Assert.DoesNotContain(PipelineToolPolicy.GitPublish, PipelineToolPolicy.GitToolsForRole("Actor"));
        Assert.DoesNotContain(PipelineToolPolicy.GitPublish, PipelineToolPolicy.GitToolsForRole("Planner"));
        Assert.DoesNotContain(PipelineToolPolicy.GitPublish, PipelineToolPolicy.GitToolsForRole("Review"));
        Assert.False(PipelineToolPolicy.IsGitToolAllowed("Actor", PipelineToolPolicy.GitPublish));
        Assert.True(PipelineToolPolicy.IsGitToolAllowed("Actor", PipelineToolPolicy.GitPublish, allowAgentGitPublish: true));
        Assert.False(PipelineToolPolicy.IsGitToolAllowed("Review", PipelineToolPolicy.GitPublish, allowAgentGitPublish: true));
        Assert.Equal(
            new[] { PipelineToolPolicy.GitInfo, PipelineToolPolicy.GitPullRequest, PipelineToolPolicy.ForgeRead },
            PipelineToolPolicy.GitToolsForRole("Review"));
        Assert.Empty(PipelineToolPolicy.GitToolsForRole("Eval"));
        Assert.Empty(PipelineToolPolicy.GitToolsForRole(null));
    }

    [Fact]
    public void InteractivePlan_AllowsGitInspectionButDeniesGitMutation()
    {
        Assert.Contains(PipelineToolPolicy.GitInfo, PipelineToolPolicy.InteractivePlanTools);
        Assert.Contains(PipelineToolPolicy.ForgeRead, PipelineToolPolicy.InteractivePlanTools);
        Assert.DoesNotContain(PipelineToolPolicy.ForgeRead, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Contains(PipelineToolPolicy.GitCommit, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Contains(PipelineToolPolicy.GitIntegrate, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Contains(PipelineToolPolicy.GitPublish, PipelineToolPolicy.PipelinePlanDeniedTools);
        Assert.Contains(PipelineToolPolicy.GitPullRequest, PipelineToolPolicy.PipelinePlanDeniedTools);
    }
}
