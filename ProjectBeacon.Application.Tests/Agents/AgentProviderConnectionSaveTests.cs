namespace ProjectBeacon.Application.Tests;

using Application.Agents;
using Application.Common;
using Application.Persistence;
using Application.Security;
using Domain.Entities.Agents;
using Domain.Common;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Enums;
using Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Save semantics for provider connections: default/required base URLs (TZ §5.2),
/// keep/replace/clear key handling, connection identity (TZ §4.1: several connections per
/// provider key, unique display name, protocol and execution location).
/// </summary>
public sealed class AgentProviderConnectionSaveTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IDisposable _unscoped;

    public AgentProviderConnectionSaveTests()
    {
        // Keep the unscoped token alive for the whole test: seeding touches User rows and the
        // handler contexts must not run under a fail-closed project scope they never received.
        (_connection, _, _unscoped) = HandlerSqlite.Open();
        _dbFactory = HandlerSqlite.Factory(_connection);
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Create_KnownProviderWithoutUrl_StoresDefault()
    {
        var user = await AddUser("create-default");

        var result = await Save(user.Id, "xai", "grok-3", null, "sk-test");

        Assert.True(result.Success, result.Error);
        Assert.Equal("https://api.x.ai/v1", result.Value!.BaseUrl);
        Assert.True(result.Value.HasApiKey);
    }

    [Fact]
    public async Task Create_ExplicitUrl_WinsOverDefault()
    {
        var user = await AddUser("create-explicit");

        var result = await Save(user.Id, "openai", "gpt-4o", " https://proxy.local/v1 ", "sk-test");

        Assert.True(result.Success, result.Error);
        Assert.Equal("https://proxy.local/v1", result.Value!.BaseUrl);
    }

    [Fact]
    public async Task Create_CustomProviderWithoutUrl_Fails()
    {
        var user = await AddUser("create-custom");

        var result = await Save(user.Id, "my-server", "llama-3", null, null);

        Assert.False(result.Success);
        Assert.Contains("my-server", result.Error);
        Assert.Contains("Base URL is required", result.Error);
    }

    [Fact]
    public async Task Create_CustomProviderWithUrl_StoresIt()
    {
        var user = await AddUser("create-custom-url");

        var result = await Save(user.Id, "my-server", "llama-3", "http://127.0.0.1:11434/v1", "sk-local");

        Assert.True(result.Success, result.Error);
        Assert.Equal("http://127.0.0.1:11434/v1", result.Value!.BaseUrl);
        Assert.True(result.Value.HasApiKey);
    }

    [Fact]
    public async Task Create_InvalidBaseUrl_Fails()
    {
        var user = await AddUser("create-bad-url");

        var result = await Save(user.Id, "my-server", "llama-3", "not-a-url", null);

        Assert.False(result.Success);
        Assert.Contains("absolute HTTP(S) URL", result.Error);
    }

    [Fact]
    public async Task Update_EmptyUrlField_KeepsStoredUrl()
    {
        var user = await AddUser("update-keep-url");
        var created = await Save(user.Id, "my-server", "llama-3", "https://proxy.local/v1", "sk-test");

        var result = await Save(user.Id, "my-server", "llama-4", null, null, id: created.Value!.Id);

        Assert.True(result.Success, result.Error);
        Assert.Equal("llama-4", result.Value!.ModelId);
        Assert.Equal("https://proxy.local/v1", result.Value.BaseUrl);
        Assert.True(result.Value.HasApiKey);
    }

    [Fact]
    public async Task Update_LegacyEmptyUrl_IsHealedWithProviderDefault()
    {
        var user = await AddUser("update-heal");
        var row = AgentProviderConnection.Create(user.Id, "openai", "gpt-4o", "", SecretBox.Seal("sk-test", TestProtectors.LegacyKey));
        await AddRow(row);

        var result = await Save(user.Id, "openai", "gpt-4o", null, null, id: row.Id);

        Assert.True(result.Success, result.Error);
        Assert.Equal("https://api.openai.com/v1", result.Value!.BaseUrl);
    }

    [Fact]
    public async Task Update_ExplicitUrl_ReplacesStoredUrl()
    {
        var user = await AddUser("update-replace");
        var created = await Save(user.Id, "openai", "gpt-4o", null, null);

        var result = await Save(user.Id, "openai", "gpt-4o", "https://proxy.local/v1", null, id: created.Value!.Id);

        Assert.True(result.Success, result.Error);
        Assert.Equal("https://proxy.local/v1", result.Value!.BaseUrl);
    }

    [Fact]
    public async Task Update_ClearApiKey_RemovesStoredKey()
    {
        var user = await AddUser("clear-key");
        var created = await Save(user.Id, "xai", "grok-3", null, "sk-test");

        var result = await new SaveAgentProviderConnectionHandler(_dbFactory, TestProtectors.Dev())
            .HandleAsync(new SaveAgentProviderConnectionCommand(
                new SaveAgentProviderConnectionRequest(user.Id, "xai", "grok-3", null, null, ClearApiKey: true, Id: created.Value!.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.HasApiKey);
        var db = _dbFactory.CreateDbContext();
        var row = await db.AgentProviderConnections.FirstAsync(c => c.Id == created.Value.Id, TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, row.ApiKeyCipher);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Update_NullApiKey_KeepsStoredCipher()
    {
        var user = await AddUser("keep-key");
        var created = await Save(user.Id, "xai", "grok-3", null, "sk-old");

        var result = await Save(user.Id, "xai", "grok-4", null, "   ", id: created.Value!.Id);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.HasApiKey);
    }

    [Fact]
    public async Task Update_ReplacesKeyWhenNewOneSupplied()
    {
        var user = await AddUser("replace-key");
        var created = await Save(user.Id, "xai", "grok-3", null, "sk-old");

        var result = await Save(user.Id, "xai", "grok-3", null, "sk-new", id: created.Value!.Id);

        Assert.True(result.Success, result.Error);
        var db = _dbFactory.CreateDbContext();
        var row = await db.AgentProviderConnections.FirstAsync(c => c.Id == created.Value.Id, TestContext.Current.CancellationToken);
        Assert.Equal("sk-new", TestProtectors.Dev().Open(row.ApiKeyCipher));
        await db.DisposeAsync();
    }

    [Theory]
    [InlineData("", "grok-3")]
    [InlineData("two words", "grok-3")]
    [InlineData("xai", "")]
    [InlineData("xai", "/model")]
    [InlineData("xai", "a//b")]
    public async Task InvalidTokens_Fail(string providerId, string modelId)
    {
        var user = await AddUser("invalid-" + Guid.NewGuid().ToString("N")[..8]);

        var result = await Save(user.Id, providerId, modelId, null, null);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task Create_AnonymousPreset_StoresWithoutKey()
    {
        // A preset provider may still be saved without a key (the UI saves the connection first);
        // readiness is what demands the credential, not the save.
        var user = await AddUser("preset-no-key");

        var result = await Save(user.Id, "anthropic", "claude-sonnet-4-5", null, null);

        Assert.True(result.Success, result.Error);
        Assert.Equal("https://api.anthropic.com/v1", result.Value!.BaseUrl);
        Assert.False(result.Value.HasApiKey);
    }

    [Fact]
    public async Task Create_SecondConnectionSameProvider_BothStored()
    {
        // TZ §4.1: uniqueness moved from (user, provider) to the connection identity; two
        // OpenAI connections must coexist.
        var user = await AddUser("multi-conn");

        var first = await Save(user.Id, "openai", "gpt-4o", null, "sk-1", name: "OpenAI Personal");
        var second = await Save(user.Id, "openai", "gpt-4.1", null, "sk-2", name: "OpenAI Work");

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.NotEqual(first.Value!.Id, second.Value!.Id);
        Assert.Equal("OpenAI Personal", first.Value.Name);
        Assert.Equal("OpenAI Work", second.Value.Name);
    }

    [Fact]
    public async Task Create_DuplicateName_Fails()
    {
        var user = await AddUser("dup-name");

        await Save(user.Id, "openai", "gpt-4o", null, null, name: "Same");
        var second = await Save(user.Id, "xai", "grok-3", null, null, name: "Same");

        Assert.False(second.Success);
        Assert.Contains("already exists", second.Error);
    }

    [Fact]
    public async Task Create_BlankName_FallsBackToProviderId()
    {
        var user = await AddUser("blank-name");

        var result = await Save(user.Id, "xai", "grok-3", null, null);

        Assert.True(result.Success, result.Error);
        Assert.Equal("xai", result.Value!.Name);
    }

    [Fact]
    public async Task Create_NameTooLong_Fails()
    {
        var user = await AddUser("long-name");

        var result = await Save(user.Id, "xai", "grok-3", null, null, name: new string('n', 201));

        Assert.False(result.Success);
        Assert.Contains("200", result.Error);
    }

    [Fact]
    public async Task Update_RenameToExistingName_Fails()
    {
        var user = await AddUser("rename-clash");
        var first = await Save(user.Id, "openai", "gpt-4o", null, null, name: "A");
        var second = await Save(user.Id, "xai", "grok-3", null, null, name: "B");

        var renamed = await Save(user.Id, "xai", "grok-3", null, null, id: second.Value!.Id, name: "A");

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success);
        Assert.False(renamed.Success);
        Assert.Contains("already exists", renamed.Error);
    }

    [Theory]
    [InlineData("anthropic", ModelProtocol.AnthropicMessages)]
    [InlineData("xai", ModelProtocol.OpenAiCompatible)]
    [InlineData("openai", ModelProtocol.OpenAiCompatible)]
    public async Task Create_DefaultProtocol_ByProvider(string providerId, ModelProtocol expected)
    {
        var user = await AddUser("proto-" + providerId);

        var result = await Save(user.Id, providerId, "model-x", null, null);

        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, result.Value!.Protocol);
    }

    [Fact]
    public async Task Create_ExplicitProtocol_WinsOverDefault()
    {
        var user = await AddUser("explicit-proto");

        var result = await Save(user.Id, "xai", "grok-3", null, null, protocol: ModelProtocol.AnthropicMessages);

        Assert.True(result.Success, result.Error);
        Assert.Equal(ModelProtocol.AnthropicMessages, result.Value!.Protocol);
    }

    [Fact]
    public async Task Create_LocalLocation_WithoutWorkstation_Fails()
    {
        var user = await AddUser("local-no-ws");

        var result = await Save(user.Id, "my-server", "llama-3", "http://127.0.0.1:11434/v1", null,
            executionLocation: ExecutionLocation.AttachedLocal);

        Assert.False(result.Success);
        Assert.Contains("workstation", result.Error);
    }

    [Fact]
    public async Task Create_LocalLocation_WithOwnedWorkstation_StoresIt()
    {
        var user = await AddUser("local-ws");
        var device = await AddDevice(user.Id, "gpu-box");

        var result = await Save(user.Id, "my-server", "llama-3", "http://127.0.0.1:11434/v1", null,
            executionLocation: ExecutionLocation.AttachedLocal, workstationId: device.Id);

        Assert.True(result.Success, result.Error);
        Assert.Equal(device.Id, result.Value!.WorkstationId);
        Assert.Equal(ExecutionLocation.AttachedLocal, result.Value.ExecutionLocation);
    }

    [Fact]
    public async Task Create_LocalLocation_ForeignWorkstation_Fails()
    {
        var user = await AddUser("local-foreign");
        var other = await AddUser("local-foreign-other");
        var device = await AddDevice(other.Id, "other-box");

        var result = await Save(user.Id, "my-server", "llama-3", "http://127.0.0.1:11434/v1", null,
            executionLocation: ExecutionLocation.ManagedLocal, workstationId: device.Id);

        Assert.False(result.Success);
        Assert.Contains("Workstation", result.Error);
    }

    [Fact]
    public async Task Update_Disabled_StoresEnabledFalse()
    {
        var user = await AddUser("disable");
        var created = await Save(user.Id, "xai", "grok-3", null, "sk-test");

        var result = await Save(user.Id, "xai", "grok-3", null, null, id: created.Value!.Id, enabled: false);

        Assert.True(result.Success, result.Error);
        Assert.False(result.Value!.Enabled);
    }

    [Fact]
    public async Task Update_UnknownId_Fails()
    {
        var user = await AddUser("unknown-id");

        var result = await Save(user.Id, "xai", "grok-3", null, null, id: Guid.NewGuid());

        Assert.False(result.Success);
        Assert.Contains("not found", result.Error);
    }

    private async Task<Result<AgentProviderConnectionDto>> Save(
        Guid userId,
        string providerId,
        string modelId,
        string? baseUrl,
        string? apiKey,
        Guid? id = null,
        string? name = null,
        ModelProtocol? protocol = null,
        ExecutionLocation? executionLocation = null,
        Guid? workstationId = null,
        bool? enabled = null)
    {
        var handler = new SaveAgentProviderConnectionHandler(_dbFactory, TestProtectors.Dev());
        return await handler.HandleAsync(new SaveAgentProviderConnectionCommand(
            new SaveAgentProviderConnectionRequest(userId, providerId, modelId, baseUrl, apiKey,
                Id: id, Name: name, Protocol: protocol, ExecutionLocation: executionLocation,
                WorkstationId: workstationId, Enabled: enabled)),
            TestContext.Current.CancellationToken);
    }

    private async Task<User> AddUser(string login)
    {
        var user = User.Create(login, login + "@example.com", "hash");
        await AddRow(user);
        return user;
    }

    private async Task<DaemonDevice> AddDevice(Guid userId, string name)
    {
        var device = DaemonDevice.Create(name, userId, "fp-" + name, "th-" + name, "bcd_" + name);
        await AddRow(device);
        return device;
    }

    private async Task AddRow(Entity row)
    {
        var db = _dbFactory.CreateDbContext();
        switch (row)
        {
            case User u: db.Users.Add(u); break;
            case AgentProviderConnection c: db.AgentProviderConnections.Add(c); break;
            case DaemonDevice d: db.DaemonDevices.Add(d); break;
        }
        await db.SaveChangesAsync();
        await db.DisposeAsync();
    }
}