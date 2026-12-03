namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client;
using Xunit;

public sealed class ProjectMcpApprovalStoreTests
{
    [Theory]
    [InlineData("github")]
    [InlineData("github_mcp")]
    [InlineData("a-1")]
    [InlineData("1server")]
    public void ValidateServerName_AcceptsSupportedNames(string value)
    {
        ProjectMcpApprovalStore.ValidateServerName(value, nameof(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" server")]
    [InlineData("-github")]
    [InlineData("_github")]
    [InlineData("github\nmcp")]
    [InlineData("mcp server")]
    [InlineData("mcp/../../server")]
    [InlineData("сервер")]
    [InlineData("1234567890123456789012345")]
    public void ValidateServerName_RejectsInvalidNames(string value)
    {
        Assert.Throws<ArgumentException>(() =>
            ProjectMcpApprovalStore.ValidateServerName(value, nameof(value)));
    }
}
