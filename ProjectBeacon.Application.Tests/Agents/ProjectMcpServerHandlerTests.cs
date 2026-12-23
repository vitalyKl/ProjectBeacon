namespace ProjectBeacon.Application.Tests;

using Application.Agents;
using Application.Authorization;
using Application.Runtime;
using Application.Persistence;
using Application.Security;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

public sealed class ProjectMcpServerHandlerTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly IBeaconDbFactory _factory;
    private readonly AuthorizationService _authorization = new();
    private readonly ISecretProtector _secrets = TestProtectors.Dev();

    public ProjectMcpServerHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
        _factory = HandlerSqlite.Factory(_connection);
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Save_EncryptsCredentials_AndListNeverReturnsSecretValues()
    {
        var (projectId, actor) = await SeedProject();
        var save = new SaveProjectMcpServersHandler(_factory, _authorization, _secrets);
        var list = new ListProjectMcpServersHandler(_factory, _authorization, _secrets);
        var server = new McpServerConfiguration(
            "github", "stdio", "npx", ["-y", "@modelcontextprotocol/server-github"],
            Environment: new Dictionary<string, string> { ["GITHUB_PERSONAL_ACCESS_TOKEN"] = "super-secret-value" });

        var saved = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(server, ReplaceSecrets: true)], actor), TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);

        var cipher = _db.Projects.IgnoreQueryFilters().AsNoTracking().Single(project => project.Id == projectId).McpServersCipher;
        Assert.DoesNotContain("super-secret-value", cipher);
        Assert.StartsWith(ISecretProtector.V2Prefix, cipher);

        var result = await list.HandleAsync(new ListProjectMcpServersCommand(projectId, actor), TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        var view = Assert.Single(result.Value!);
        Assert.True(view.HasSecrets);
        Assert.Contains("GITHUB_PERSONAL_ACCESS_TOKEN", view.EnvironmentKeys);
        Assert.DoesNotContain("super-secret-value", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task List_RedactsCredentialArgumentsFromLegacyStoredConfigurations()
    {
        var (projectId, actor) = await SeedProject();
        var legacyServer = new McpServerConfiguration(
            "legacy", "stdio", "node",
            ["server.js", "--token", "legacy-token-value", "-H", "Authorization: Bearer legacy-header-secret"]);
        var json = JsonSerializer.Serialize(new[] { legacyServer }, ListProjectMcpServersHandler.JsonOptions);
        var project = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(row => row.Id == projectId, cancellationToken: TestContext.Current.CancellationToken);
        project.SetMcpServersCipher(_secrets.Seal(json));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var list = new ListProjectMcpServersHandler(_factory, _authorization, _secrets);
        var result = await list.HandleAsync(new ListProjectMcpServersCommand(projectId, actor), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var view = Assert.Single(result.Value!);
        Assert.Equal(
            new[] { "server.js", "--token", "<redacted>", "-H", "<redacted>" },
            view.Arguments);
        var serialized = JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain("legacy-token-value", serialized);
        Assert.DoesNotContain("legacy-header-secret", serialized);
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("PATHEXT")]
    [InlineData("COMSPEC")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("LD_PRELOAD")]
    [InlineData("LD_LIBRARY_PATH")]
    [InlineData("DYLD_INSERT_LIBRARIES")]
    [InlineData("PYTHONPATH")]
    [InlineData("PYTHONSTARTUP")]
    [InlineData("JAVA_TOOL_OPTIONS")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("BASH_ENV")]
    public async Task Save_RejectsProjectEnvironmentOverridesThatCanAlterCodeLoading(string name)
    {
        var (projectId, actor) = await SeedProject();
        var save = new SaveProjectMcpServersHandler(_factory, _authorization, _secrets);
        var server = new McpServerConfiguration(
            "local", "stdio", "node", ["server.js"],
            Environment: new Dictionary<string, string> { [name] = "attacker-controlled" });

        var result = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(server, ReplaceSecrets: true)], actor), TestContext.Current.CancellationToken);

        Assert.False(result.Success, name);
        Assert.Contains(name, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_RejectsCredentialValuesInCommandArguments()
    {
        var (projectId, actor) = await SeedProject();
        var save = new SaveProjectMcpServersHandler(_factory, _authorization, _secrets);
        var credentialArguments = new[]
        {
            new[] { "--token", "secret-value" },
            new[] { "--api-key=secret-value" },
            new[] { "--private-key", "private-key.pem" },
            new[] { "--password", "password-value" },
            new[] { "--client-secret=secret-value" },
            new[] { "--user=alice:password" },
            new[] { "--basic-auth=alice:password" },
            new[] { "--auth=Bearer secret-value" }
        };

        foreach (var arguments in credentialArguments)
        {
            var result = await save.HandleAsync(new SaveProjectMcpServersCommand(
                projectId,
                [new ProjectMcpServerSaveItem(new McpServerConfiguration(
                    "local", "stdio", "node", arguments), ReplaceSecrets: true)],
                actor), TestContext.Current.CancellationToken);

            Assert.False(result.Success, string.Join(" ", arguments));
            Assert.Contains("Store credentials in encrypted environment variables or HTTP headers", result.Error);
        }
    }

    [Fact]
    public async Task Save_UpdatingCommandWithoutCredentials_PreservesStoredCredentials()
    {
        var (projectId, actor) = await SeedProject();
        var save = new SaveProjectMcpServersHandler(_factory, _authorization, _secrets);
        var original = new McpServerConfiguration(
            "github", "stdio", "npx", ["-y", "server-github"],
            Environment: new Dictionary<string, string> { ["GITHUB_TOKEN"] = "keep-me" });
        var first = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(original, ReplaceSecrets: true)], actor), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var edited = original with { Command = "node", Arguments = ["server.js"] };
        var second = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(edited)], actor), TestContext.Current.CancellationToken);
        Assert.True(second.Success, second.Error);

        var stored = _secrets.Open(_db.Projects.IgnoreQueryFilters().AsNoTracking()
            .Single(project => project.Id == projectId).McpServersCipher);
        var parsed = JsonSerializer.Deserialize<List<McpServerConfiguration>>(
            stored, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("keep-me", Assert.Single(parsed!).Environment!["GITHUB_TOKEN"]);
        Assert.Equal("node", Assert.Single(second.Value!).Command);
    }

    [Fact]
    public async Task Save_RejectsInsecureRemoteEndpointsAndCredentialBearingUris()
    {
        var (projectId, actor) = await SeedProject();
        var save = new SaveProjectMcpServersHandler(_factory, _authorization, _secrets);
        foreach (var endpoint in new[]
        {
            "http://example.com/mcp",
            "https://user:password@example.com/mcp",
            "https://example.com/mcp?token=secret",
            "https://example.com/mcp#fragment"
        })
        {
            var result = await save.HandleAsync(new SaveProjectMcpServersCommand(
                projectId,
                [new ProjectMcpServerSaveItem(new McpServerConfiguration(
                    "remote", "streamable-http", Endpoint: endpoint))],
                actor), TestContext.Current.CancellationToken);
            Assert.False(result.Success, endpoint);
        }

        var first = new McpServerConfiguration("github", "stdio", "npx");
        var duplicate = first with { Name = "GITHUB" };
        var duplicateResult = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(first), new ProjectMcpServerSaveItem(duplicate)], actor), TestContext.Current.CancellationToken);
        Assert.False(duplicateResult.Success);
    }

    [Fact]
    public void ListMapping_RemovesCredentialBearingPartsFromLegacyEndpointUris()
    {
        var server = new McpServerConfiguration(
            "remote", "streamable-http", Endpoint: "https://user:secret@example.com/mcp?token=value#fragment");

        var dto = ListProjectMcpServersHandler.Map(server);

        Assert.Equal("https://example.com/mcp", dto.Endpoint);
    }

    [Fact]
    public async Task Save_CanExplicitlyClearPreviouslyStoredCredentials()
    {
        var (projectId, actor) = await SeedProject();
        var save = new SaveProjectMcpServersHandler(_factory, _authorization, _secrets);
        var original = new McpServerConfiguration(
            "github", "stdio", "npx",
            Environment: new Dictionary<string, string> { ["GITHUB_TOKEN"] = "remove-me" });
        var first = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(original, ReplaceSecrets: true)], actor), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var cleared = await save.HandleAsync(new SaveProjectMcpServersCommand(
            projectId, [new ProjectMcpServerSaveItem(original with { Environment = null }, ReplaceSecrets: true)], actor), TestContext.Current.CancellationToken);
        Assert.True(cleared.Success, cleared.Error);
        Assert.False(Assert.Single(cleared.Value!).HasSecrets);
    }

    private async Task<(Guid ProjectId, ActorContext Actor)> SeedProject()
    {
        var org = Org.Create("MCP tests", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();

        var project = Project.Create("MCP project", null, org.Id);
        _db.Projects.Add(project);
        await _db.SaveChangesAsync();

        var user = User.Create("mcp-owner", "mcp-owner@example.test", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync();

        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync();

        var actor = new ActorContext(ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        return (project.Id, actor);
    }
}
