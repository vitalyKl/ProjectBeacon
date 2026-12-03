namespace ProjectBeacon.Cli.Tests;

using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class McpJsonRpcErrorDiagnosticsTests
{
    [Theory]
    [InlineData(-32700, "could not parse")]
    [InlineData(-32600, "request envelope")]
    [InlineData(-32601, "not supported")]
    [InlineData(-32602, "tool arguments")]
    [InlineData(-32603, "internal error")]
    [InlineData(-32020, "metadata")]
    [InlineData(-32021, "capability")]
    [InlineData(-32022, "protocol version")]
    public void KnownJsonRpcErrorsHaveActionableSafeDiagnostics(int code, string expectedPhrase)
    {
        var error = JsonNode.Parse(
            $$"""{"code":{{code}},"message":"SECRET_TOKEN=do-not-forward"}""")!;

        var message = McpJsonRpcErrorDiagnostics.Describe(error);

        Assert.Contains(expectedPhrase, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(code.ToString(), message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_TOKEN", message, StringComparison.Ordinal);
        Assert.DoesNotContain("do-not-forward", message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownJsonRpcErrorDoesNotForwardRemoteMessage()
    {
        var error = JsonNode.Parse(
            """{"code":-31999,"message":"database password is private"}""")!;

        var message = McpJsonRpcErrorDiagnostics.Describe(error);

        Assert.Contains("unclassified", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-31999", message, StringComparison.Ordinal);
        Assert.DoesNotContain("database password", message, StringComparison.OrdinalIgnoreCase);
    }
}
