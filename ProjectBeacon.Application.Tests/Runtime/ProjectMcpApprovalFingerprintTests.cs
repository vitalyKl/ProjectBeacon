namespace ProjectBeacon.Application.Tests.Runtime;

using System.Text.Json;
using ProjectBeacon.Application.Runtime;
using Xunit;

public sealed class ProjectMcpApprovalFingerprintTests
{
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Fact]
    public void DescriptorFingerprint_ExcludesSecretValues_ButIncludesVariableNamesAndNonSecretValues()
    {
        var first = new McpServerConfiguration(
            "github", "stdio", "npx", ["-y", "github-mcp@1.2.3"],
            Environment: new Dictionary<string, string>
            {
                ["GITHUB_TOKEN"] = "token-one",
                ["MODE"] = "readonly"
            });
        var rotated = first with
        {
            Environment = new Dictionary<string, string>
            {
                ["GITHUB_TOKEN"] = "token-two",
                ["MODE"] = "readonly"
            }
        };
        var changedMode = rotated with
        {
            Environment = new Dictionary<string, string>
            {
                ["GITHUB_TOKEN"] = "token-three",
                ["MODE"] = "readwrite"
            }
        };

        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, first),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated));
        Assert.NotEqual(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, changedMode));
    }

    [Fact]
    public void DescriptorFingerprint_ExcludesSecretHeaderValues_ButIncludesNonSecretHeaderValues()
    {
        var first = new McpServerConfiguration(
            "remote", "streamable-http", Endpoint: "https://mcp.example.test/mcp",
            Headers: new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer one",
                ["X-Region"] = "eu-west"
            });
        var rotated = first with
        {
            Headers = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer two",
                ["X-Region"] = "eu-west"
            }
        };
        var changedRegion = rotated with
        {
            Headers = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer three",
                ["X-Region"] = "us-east"
            }
        };

        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, first),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated));
        Assert.NotEqual(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, changedRegion));
    }

    [Fact]
    public void WithoutEndpointCredentials_StripsUserInfoQueryAndFragmentWithoutChangingFingerprint()
    {
        var original = new McpServerConfiguration(
            "remote", "streamable-http",
            Endpoint: "https://user:password@mcp.example.test/server?token=secret#fragment-secret",
            Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer header-secret" });

        var safe = ProjectMcpApprovalFingerprint.WithoutEndpointCredentials(original, out var withheld);

        Assert.True(withheld);
        Assert.Equal("https://mcp.example.test/server", safe.Endpoint);
        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, original),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, safe));
        var serialized = JsonSerializer.Serialize(safe);
        Assert.DoesNotContain("user:password", serialized);
        Assert.DoesNotContain("?token=secret", serialized);
        Assert.DoesNotContain("#fragment-secret", serialized);
        Assert.Contains("Bearer header-secret", serialized);
    }

    [Fact]
    public void WithoutEndpointCredentials_OmitsMalformedLegacyEndpoint()
    {
        var original = new McpServerConfiguration(
            "remote", "streamable-http", Endpoint: "not-an-absolute-url-with-secret");

        var safe = ProjectMcpApprovalFingerprint.WithoutEndpointCredentials(original, out var withheld);

        Assert.True(withheld);
        Assert.Null(safe.Endpoint);
        Assert.DoesNotContain("not-an-absolute-url-with-secret", JsonSerializer.Serialize(safe));
    }

    [Fact]
    public void WithoutSecretValues_PreservesDescriptorAndWithholdsOnlyCredentialValues()
    {
        var original = new McpServerConfiguration(
            "github", "stdio", "node",
            ["server.js", "--token", "legacy-token", "--signature", "legacy-signature", "--passphrase", "legacy-passphrase"],
            Environment: new Dictionary<string, string>
            {
                ["GITHUB_TOKEN"] = "environment-token",
                ["GITHUB_WEBHOOK_SIGNATURE"] = "webhook-signature",
                ["MODE"] = "readonly"
            },
            Headers: new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer header-token",
                ["X-Hub-Signature"] = "header-signature",
                ["X-Region"] = "eu-west"
            });

        var safe = ProjectMcpApprovalFingerprint.WithoutSecretValues(original, out var withheld);

        Assert.True(withheld);
        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, original),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, safe));
        Assert.Equal(
            new[] { "server.js", "--token", "<redacted>", "--signature", "<redacted>", "--passphrase", "<redacted>" },
            safe.Arguments);
        Assert.Equal(string.Empty, safe.Environment!["GITHUB_TOKEN"]);
        Assert.Equal(string.Empty, safe.Environment["GITHUB_WEBHOOK_SIGNATURE"]);
        Assert.Equal("readonly", safe.Environment["MODE"]);
        Assert.Equal(string.Empty, safe.Headers!["Authorization"]);
        Assert.Equal(string.Empty, safe.Headers["X-Hub-Signature"]);
        Assert.Equal("eu-west", safe.Headers["X-Region"]);
        var json = JsonSerializer.Serialize(safe);
        Assert.DoesNotContain("legacy-token", json);
        Assert.DoesNotContain("environment-token", json);
        Assert.DoesNotContain("header-token", json);
        Assert.DoesNotContain("legacy-signature", json);
        Assert.DoesNotContain("legacy-passphrase", json);
        Assert.DoesNotContain("webhook-signature", json);
        Assert.DoesNotContain("header-signature", json);
    }

    [Fact]
    public void WithoutSecretValues_DoesNotMarkServerWithoutCredentialsAsWithheld()
    {
        var original = new McpServerConfiguration(
            "local", "stdio", "node", ["server.js"],
            Environment: new Dictionary<string, string> { ["MODE"] = "readonly" },
            Headers: new Dictionary<string, string> { ["X-Region"] = "eu-west" });

        var safe = ProjectMcpApprovalFingerprint.WithoutSecretValues(original, out var withheld);

        Assert.False(withheld);
        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, original),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, safe));
        Assert.Equal(original.Name, safe.Name);
        Assert.Equal(original.Command, safe.Command);
        Assert.Equal(original.Arguments, safe.Arguments);
        Assert.Equal(
            original.Environment!.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            safe.Environment!.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        Assert.Equal(
            original.Headers!.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
            safe.Headers!.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void DescriptorFingerprint_ChangesWhenCommandArgumentsChange()
    {
        var first = new McpServerConfiguration("local", "stdio", "node", ["server.js"]);
        var changed = first with { Arguments = ["other-server.js"] };

        Assert.NotEqual(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, first),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, changed));
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("PATHEXT")]
    [InlineData("COMSPEC")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("PYTHONPATH")]
    [InlineData("PYTHONSTARTUP")]
    [InlineData("LD_PRELOAD")]
    [InlineData("LD_LIBRARY_PATH")]
    [InlineData("DYLD_INSERT_LIBRARIES")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("CORECLR_PROFILER")]
    [InlineData("SYSTEMROOT")]
    [InlineData("WINDIR")]
    [InlineData("HOME")]
    [InlineData("USERPROFILE")]
    [InlineData("APPDATA")]
    [InlineData("LOCALAPPDATA")]
    [InlineData("TEMP")]
    [InlineData("TMP")]
    [InlineData("TMPDIR")]
    [InlineData("XDG_CONFIG_HOME")]
    [InlineData("XDG_DATA_HOME")]
    [InlineData("XDG_CACHE_HOME")]
    [InlineData("SSH_AUTH_SOCK")]
    [InlineData("NODE_EXTRA_CA_CERTS")]
    [InlineData("NODE_TLS_REJECT_UNAUTHORIZED")]
    [InlineData("PYTHONHTTPSVERIFY")]
    [InlineData("GIT_SSL_NO_VERIFY")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("DOTNET_HOST_PATH")]
    [InlineData("DOTNET_CLI_HOME")]
    [InlineData("RUBYLIB")]
    [InlineData("PERL5LIB")]
    [InlineData("CLASSPATH")]
    [InlineData("JAVA_HOME")]
    [InlineData("BASH_ENV")]
    [InlineData("PSModulePath")]
    [InlineData("PSExecutionPolicyPreference")]
    [InlineData("COR_ENABLE_PROFILING")]
    [InlineData("COR_PROFILER")]
    public void ProtectedEnvironmentNames_AreRejected(string name)
    {
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateProjectEnvironment(
            new Dictionary<string, string> { [name] = "attacker-controlled" }));
    }

    [Theory]
    [InlineData("MODE")]
    [InlineData("LOG_LEVEL")]
    [InlineData("SERVICE_REGION")]
    public void OrdinaryEnvironmentNames_AreAllowed(string name)
    {
        Assert.Null(ProjectMcpApprovalFingerprint.ValidateProjectEnvironment(
            new Dictionary<string, string> { [name] = "safe-value" }));
    }

    [Theory]
    [InlineData("DATABASE_URL")]
    [InlineData("POSTGRES_DSN")]
    [InlineData("APP_CONNECTION_STRING")]
    [InlineData("GITHUB_APP_PRIVATE_KEY")]
    [InlineData("GITHUB_WEBHOOK_SIGNATURE")]
    [InlineData("CLIENT_PASSPHRASE")]
    [InlineData("SERVICE_COOKIE")]
    public void DescriptorFingerprint_ExcludesAdditionalCredentialValuePatterns(string name)
    {
        var first = new McpServerConfiguration(
            "local", "stdio", "node", ["server.js"],
            Environment: new Dictionary<string, string> { [name] = "credential-one" });
        var rotated = first with
        {
            Environment = new Dictionary<string, string> { [name] = "credential-two" }
        };

        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, first),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated));
    }

    [Fact]
    public void DescriptorFingerprint_RedactsCredentialArgumentValues()
    {
        var first = new McpServerConfiguration(
            "local", "stdio", "node",
            ["--token", "first-token-value", "--mode", "read-only"]);
        var rotated = first with
        {
            Arguments = ["--token", "second-token-value", "--mode", "read-only"]
        };

        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, first),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(first.Arguments));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--api-key=inline-secret"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--private-key", "key.pem"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--access-key=access-secret"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--signing-key", "signing-key.pem"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--signature=signature-secret"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--passphrase", "private-passphrase"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--auth=inline-secret"]));
        Assert.Null(ProjectMcpApprovalFingerprint.ValidateArguments(["--mode", "read-only"]));

        var firstUser = first with { Arguments = ["--user=first-user:secret", "--mode", "read-only"] };
        var rotatedUser = firstUser with
        {
            Arguments = ["--user=second-user:secret", "--mode", "read-only"]
        };
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(firstUser.Arguments));
        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, firstUser),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotatedUser));

        var firstBasicAuth = first with { Arguments = ["--basic-auth=first-secret"] };
        var rotatedBasicAuth = firstBasicAuth with { Arguments = ["--basic-auth=second-secret"] };
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(firstBasicAuth.Arguments));
        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, firstBasicAuth),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotatedBasicAuth));
    }

    [Fact]
    public void CredentialHeaderArguments_AreRejectedAndRedactedFromFingerprint()
    {
        var authorization = new McpServerConfiguration(
            "local", "stdio", "node", ["-H", "Authorization: Bearer first-value"]);
        var rotated = authorization with
        {
            Arguments = ["-H", "Authorization: Bearer second-value"]
        };

        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(authorization.Arguments));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--header=Cookie: session-value"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--headers", "X-API-Key: secret"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["--headers", "X-Hub-Signature: signature-secret"]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments([
            "--headers",
            """{"Content-Type":"application/json","Authorization":"Bearer secret"}"""
        ]));
        Assert.NotNull(ProjectMcpApprovalFingerprint.ValidateArguments(["-u", "user:password"]));
        Assert.Null(ProjectMcpApprovalFingerprint.ValidateArguments(["-H", "Content-Type: application/json"]));
        Assert.Equal(
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, authorization),
            ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(ProjectId, rotated));
    }

    [Fact]
    public void IsReportedApproved_RequiresProjectServerAndDescriptorMatch()
    {
        var projectId = Guid.NewGuid();
        const string server = "github";
        var descriptor = new string('a', 64);
        var report = new ProjectMcpApprovalReport(
            projectId, server, descriptor, new string('b', 64));
        var json = JsonSerializer.Serialize(new
        {
            projectMcpApprovals = new[] { report }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(ProjectMcpApprovalFingerprint.IsReportedApproved(json, projectId, server, descriptor));
        Assert.False(ProjectMcpApprovalFingerprint.IsReportedApproved(json, Guid.NewGuid(), server, descriptor));
        Assert.False(ProjectMcpApprovalFingerprint.IsReportedApproved(json, projectId, "other", descriptor));
        Assert.False(ProjectMcpApprovalFingerprint.IsReportedApproved(json, projectId, server, new string('c', 64)));
        Assert.False(ProjectMcpApprovalFingerprint.IsReportedApproved("not-json", projectId, server, descriptor));
    }
}
