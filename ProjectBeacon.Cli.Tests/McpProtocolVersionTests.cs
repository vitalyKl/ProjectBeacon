namespace ProjectBeacon.Cli.Tests;

using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

/// <summary>
/// F2 version-negotiation tests: the MCP stdio client must reject a server that answers with
/// any protocol version other than the one this client speaks, with explicit diagnostics.
/// </summary>
public sealed class McpProtocolVersionTests
{
    [Fact]
    public void EnsureProtocolVersion_AcceptsTheVersionTheClientRequested()
    {
        var init = JsonNode.Parse("""{"protocolVersion":"2024-11-05"}""") as JsonObject;
        McpStdioClient.EnsureProtocolVersion(init!);
    }

    [Fact]
    public void EnsureProtocolVersion_RejectsAMissingVersion()
    {
        var init = JsonNode.Parse("""{"capabilities":{}}""") as JsonObject;
        var ex = Assert.Throws<InvalidDataException>(() => McpStdioClient.EnsureProtocolVersion(init!));
        Assert.Contains("did not return a protocol version", ex.Message);
    }

    [Fact]
    public void EnsureProtocolVersion_RejectsAMismatchedVersionWithExplicitDiagnostics()
    {
        var init = JsonNode.Parse("""{"protocolVersion":"2025-03-26"}""") as JsonObject;
        var ex = Assert.Throws<InvalidDataException>(() => McpStdioClient.EnsureProtocolVersion(init!));
        Assert.Contains("2025-03-26", ex.Message);
        Assert.Contains("2024-11-05", ex.Message);
    }
}