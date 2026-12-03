namespace ProjectBeacon.Application.Tests;

using Application.Runtime;

public sealed class McpServerGrantPolicyTests
{
    [Fact]
    public void ExactToolGrantBelongsToTheLongestConfiguredServerPrefix()
    {
        var names = new[] { "a", "a_b" };

        Assert.False(McpServerGrantPolicy.IsGrantedToServer("a", names, ["mcp_a_b_read"]));
        Assert.True(McpServerGrantPolicy.IsGrantedToServer("a_b", names, ["mcp_a_b_read"]));
    }

    [Fact]
    public void WildcardGrantMatchesOnlyItsExactServerName()
    {
        var names = new[] { "a", "a_b" };

        Assert.True(McpServerGrantPolicy.IsGrantedToServer("a", names, ["mcp_a_*"]));
        Assert.False(McpServerGrantPolicy.IsGrantedToServer("a_b", names, ["mcp_a_*"]));
        Assert.True(McpServerGrantPolicy.IsGrantedToServer("a_b", names, ["MCP_A_B_*"]));
    }

    [Fact]
    public void MissingOrUnrelatedGrantDoesNotAuthorizeServer()
    {
        var names = new[] { "github" };

        Assert.False(McpServerGrantPolicy.IsGrantedToServer("github", names, null));
        Assert.False(McpServerGrantPolicy.IsGrantedToServer("github", names, []));
        Assert.False(McpServerGrantPolicy.IsGrantedToServer("github", names, ["mcp_github_enterprise_*"]));
    }
}
