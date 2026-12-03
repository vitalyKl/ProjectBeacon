namespace ProjectBeacon.Cli.Tests;

using System.Net;
using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class McpStreamableHttpClientTests
{
    [Theory]
    [InlineData("https://user:password@example.com/mcp")]
    [InlineData("https://example.com/mcp?token=secret")]
    [InlineData("https://example.com/mcp#fragment")]
    [InlineData("http://example.com/mcp")]
    [InlineData("file:///tmp/mcp")]
    public void ParseSafeEndpoint_RejectsUnsafeOrUnsupportedUris(string endpoint)
    {
        Assert.Throws<InvalidOperationException>(
            () => McpStreamableHttpClient.ParseSafeEndpoint(endpoint));
    }

    [Fact]
    public void ParseSafeEndpoint_AllowsHttpsAndLoopbackDevelopmentHttp()
    {
        Assert.Equal("https", McpStreamableHttpClient.ParseSafeEndpoint("https://example.com/mcp").Scheme);
        Assert.True(McpStreamableHttpClient.ParseSafeEndpoint("http://127.0.0.1:8080/mcp").IsLoopback);
    }

    [Fact]
    public void ModernRequestsCarryPerRequestProtocolIdentityAndCapabilities()
    {
        var request = McpStreamableHttpClient.CreateRequestBody(
            7,
            "tools/call",
            new JsonObject
            {
                ["name"] = "weather_lookup",
                ["arguments"] = new JsonObject { ["city"] = "Amsterdam" }
            },
            legacy: false);

        var metadata = request["params"]!["_meta"]!;
        Assert.Equal("2026-07-28", metadata["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
        Assert.Equal("projectbeacon-native", metadata["io.modelcontextprotocol/clientInfo"]!["name"]!.GetValue<string>());
        Assert.NotNull(metadata["io.modelcontextprotocol/clientCapabilities"]);
        Assert.Equal("weather_lookup", request["params"]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("2025-03-26", false)]
    [InlineData("2025-06-18", true)]
    [InlineData("2025-11-25", true)]
    public void LegacyProtocolVersionHeader_IsOnlyUsedByRevisionsThatDefineIt(
        string version,
        bool expected)
    {
        Assert.Equal(expected, McpStreamableHttpClient.UsesLegacyProtocolVersionHeader(version));
    }

    [Fact]
    public void LegacyRequestsKeepTheInitializeHandshakeShape()
    {
        var request = McpStreamableHttpClient.CreateRequestBody(
            1, "initialize",
            new JsonObject
            {
                ["protocolVersion"] = "2025-11-25",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "projectbeacon-native", ["version"] = "1" }
            },
            legacy: true);

        Assert.Null(request["params"]!["_meta"]);
        Assert.Equal("2025-11-25", request["params"]!["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    public void StreamableHttpTools_ExposeHeaderParametersAndStripTheTransportExtension()
    {
        var tools = JsonNode.Parse(
            """
            [
              {
                "name":"execute_sql",
                "description":"run a query",
                "inputSchema":{
                  "type":"object",
                  "properties":{
                    "region":{"type":"string","x-mcp-header":"Region"},
                    "options":{"type":"object","properties":{"country":{"type":"string","x-mcp-header":"Country"}}},
                    "query":{"type":"string"}
                  },
                  "required":["region","query"]
                }
              }
            ]
            """)!.AsArray();

        var converted = McpStreamableHttpClient.ConvertToolsForStreamableHttp(
            tools, null, out var mappings);

        Assert.Single(converted);
        Assert.Null(converted[0]!["function"]!["parameters"]!["properties"]!["region"]!["x-mcp-header"]);
        var headers = McpStreamableHttpClient.BuildToolParameterHeaders(
            "execute_sql",
            JsonNode.Parse("""{"region":"us-west1","options":{"country":"NL"},"query":"select 1"}""")!.AsObject(),
            mappings);
        Assert.Equal("us-west1", headers["Mcp-Param-Region"]);
        Assert.Equal("NL", headers["Mcp-Param-Country"]);
    }

    [Fact]
    public void StreamableHttpTools_ExcludeInvalidOrDuplicateHeaderAnnotations()
    {
        var warnings = new List<string>();
        var tools = JsonNode.Parse(
            """
            [
              {
                "name":"duplicate",
                "inputSchema":{
                  "type":"object",
                  "properties":{
                    "first":{"type":"string","x-mcp-header":"Region"},
                    "second":{"type":"string","x-mcp-header":"region"}
                  }
                }
              },
              {
                "name":"invalid",
                "inputSchema":{
                  "type":"object",
                  "properties":{
                    "region":{"type":"string","x-mcp-header":"Bad Header"}
                  }
                }
              },
              {
                "name":"number",
                "inputSchema":{
                  "type":"object",
                  "properties":{"quantity":{"type":"number","x-mcp-header":"Quantity"}}
                }
              },
              {
                "name":"nested-in-array",
                "inputSchema":{
                  "type":"object",
                  "properties":{
                    "filters":{"type":"array","items":{"type":"object","properties":{"region":{"type":"string","x-mcp-header":"Region"}}}}
                  }
                }
              },
              {
                "name":"safe",
                "inputSchema":{"type":"object","properties":{"query":{"type":"string"}}}
              }
            ]
            """)!.AsArray();

        var converted = McpStreamableHttpClient.ConvertToolsForStreamableHttp(
            tools, warnings.Add, out var mappings);

        Assert.Single(converted);
        Assert.Equal("safe", converted[0]!["function"]!["name"]!.GetValue<string>());
        Assert.Empty(mappings);
        Assert.Equal(4, warnings.Count);
    }

    [Theory]
    [InlineData("weather_lookup", "weather_lookup")]
    [InlineData("tool name", "tool name")]
    [InlineData(" padded ", "=?base64?IHBhZGRlZCA=?=")]
    [InlineData("天气", "=?base64?5aSp5rCU?=")]
    [InlineData("=?base64?literal?=", "=?base64?PT9iYXNlNjQ/bGl0ZXJhbD89?=")]
    public void StandardHeaderValuesUseBase64OnlyWhenRequired(string value, string expected)
    {
        Assert.Equal(expected, McpStreamableHttpClient.EncodeStandardHeaderValue(value));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "", true)]
    [InlineData(HttpStatusCode.NotFound, "", true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, "not an MCP JSON-RPC response", true)]
    [InlineData(HttpStatusCode.InternalServerError, "", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":-32020,"message":"Header mismatch"}}""", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":-32021,"message":"Missing capability"}}""", false)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":-32601,"message":"Method not found"}}""", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":-32022,"data":{"supported":["2025-11-25"]}}}""", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":-32022,"data":{"supported":["2025-03-26"]}}}""", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":-32022,"data":{"supported":["2026-07-28"]}}}""", false)]
    public void HttpErrorFallbackOnlyOccursForLegacyOrSupportedVersions(
        HttpStatusCode status,
        string body,
        bool expected)
    {
        Assert.Equal(expected, McpStreamableHttpClient.ShouldFallbackToLegacy(status, body));
    }

    [Fact]
    public void UnsupportedProtocolVersion_SelectsTheNewestMutuallySupportedLegacyVersion()
    {
        var error = JsonNode.Parse(
            """
            {"code":-32022,"data":{"supported":["2025-03-26","2025-11-25","2024-11-05"]}}
            """)!.AsObject();

        Assert.Equal(
            "2025-11-25",
            McpStreamableHttpClient.SelectSupportedLegacyVersion(error));
    }

    [Fact]
    public void UnsupportedProtocolVersion_DoesNotSelectUnknownOrModernVersions()
    {
        var error = JsonNode.Parse(
            """
            {"code":-32022,"data":{"supported":["2026-07-28","2024-11-05","1900-01-01"]}}
            """)!.AsObject();

        Assert.Null(McpStreamableHttpClient.SelectSupportedLegacyVersion(error));
    }

    [Theory]
    [InlineData(-32020, false)]
    [InlineData(-32021, false)]
    [InlineData(-32601, false)]
    [InlineData(-32002, true)]
    [InlineData(-32022, false)]
    public void RpcFallbackDoesNotMisclassifyRecognizedModernErrors(int code, bool expected)
    {
        var error = new JsonObject
        {
            ["code"] = code,
            ["message"] = "test",
            ["data"] = new JsonObject
            {
                ["supported"] = new JsonArray { JsonValue.Create("2025-11-25") }
            }
        };

        Assert.Equal(expected, McpStreamableHttpClient.ShouldFallbackToLegacy(code, error));
    }
}
