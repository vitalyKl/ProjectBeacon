namespace ProjectBeacon.Cli.Tests;

using Domain.Common;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class NativeAgentToolPolicyTests
{
    [Fact]
    public void RequiresExclusiveWorktreeExecution_ForWorkspaceAndRepositoryMutations()
    {
        var mutations = new[]
        {
            "repo_sync",
            McpToolNames.WriteFile,
            McpToolNames.ApplyPatch,
            "git_commit",
            "git_integrate",
            "git_publish",
            PipelineToolPolicy.GitPullRequest
        };

        foreach (var tool in mutations)
            Assert.True(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution(tool), tool);
    }

    [Theory]
    [InlineData("git_commit")]
    [InlineData("git_integrate")]
    [InlineData("git_publish")]
    [InlineData("git_pr")]
    public void PlanMode_BlocksAllMutatingTaskGitTools(string tool)
    {
        Assert.True(NativeAgentToolPolicy.IsPlanModeCommandExecutionBlocked("plan", tool));
        Assert.False(NativeAgentToolPolicy.IsPlanModeCommandExecutionBlocked("act", tool));
    }

    [Fact]
    public void ForgeRead_IsReadOnlyAndDoesNotReserveTheTaskWorktree()
    {
        Assert.False(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution(PipelineToolPolicy.ForgeRead));
        Assert.False(NativeAgentToolPolicy.IsPlanModeCommandExecutionBlocked("plan", PipelineToolPolicy.ForgeRead));
        Assert.Contains(PipelineToolPolicy.ForgeRead, PipelineToolPolicy.InteractivePlanTools);
        Assert.DoesNotContain(PipelineToolPolicy.ForgeRead, PipelineToolPolicy.PipelinePlanDeniedTools);
    }

    [Fact]
    public void RequiresExclusiveWorktreeExecution_DoesNotSerializeReadOnlyGitInspection()
    {
        Assert.False(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution("git_info"));
        Assert.False(NativeAgentToolPolicy.RequiresExclusiveWorktreeExecution("list_tasks"));
    }

    [Theory]
    [InlineData("{\"verdict\":\"reopen_subtask\"}", true)]
    [InlineData("{\"verdict\":\"approve\"}", false)]
    [InlineData("{\"kind\":\"reopen_subtask\"}", false)]
    public void ReviewerReopenVerdict_IsRecognizedAsSuccessfulTerminalTool(string arguments, bool expected)
    {
        Assert.Equal(expected, NativeAgentToolPolicy.IsSuccessfulTerminalTool(
            "Review", McpToolNames.TaskReviewVerdict, arguments));
    }

    [Fact]
    public void RequiresOrderedBatchExecution_WhenBatchContainsMutation()
    {
        Assert.True(NativeAgentToolPolicy.RequiresOrderedBatchExecution(["write_file", "read_file"]));
        Assert.True(NativeAgentToolPolicy.RequiresOrderedBatchExecution(["read_file", "git_commit"]));
        Assert.False(NativeAgentToolPolicy.RequiresOrderedBatchExecution(["read_file", "search_code"]));
    }

    // TZ §13.6/§14.3: file, workspace, Git-structure, service-inspection and Task Memory
    // tools execute under the scoped authorization alone. Only command execution may ask
    // the user for consent, and that command policy never substitutes for file authority.
    [Theory]
    [InlineData(McpToolNames.ReadFile)]
    [InlineData(McpToolNames.WriteFile)]
    [InlineData(McpToolNames.ApplyPatch)]
    [InlineData(McpToolNames.GetTree)]
    [InlineData(McpToolNames.SearchCode)]
    [InlineData(McpToolNames.HashFile)]
    [InlineData(McpToolNames.HashRange)]
    [InlineData("repo_status")]
    [InlineData("repo_sync")]
    [InlineData("git_info")]
    [InlineData("git_commit")]
    [InlineData("git_integrate")]
    [InlineData("git_publish")]
    [InlineData(PipelineToolPolicy.GitPullRequest)]
    [InlineData(TaskMemoryToolCatalog.PlanRead)]
    [InlineData(TaskMemoryToolCatalog.KnowledgeSave)]
    [InlineData(TaskMemoryToolCatalog.Checkpoint)]
    [InlineData("run_log")]
    [InlineData("service_status")]
    [InlineData("service_logs")]
    [InlineData("service_stop")]
    public void FileAndWorkspaceTools_NeverRequestUserConsent(string tool)
        => Assert.False(NativeAgentToolPolicy.MayRequestUserInput(tool));

    [Theory]
    [InlineData("suggest_command_prefixes")]
    [InlineData("run_command")]
    [InlineData("service_start")]
    public void OnlyCommandExecutionTools_AreConsentGated(string tool)
        => Assert.True(NativeAgentToolPolicy.MayRequestUserInput(tool));

}
