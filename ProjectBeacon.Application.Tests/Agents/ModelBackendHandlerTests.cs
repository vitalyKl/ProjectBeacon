namespace ProjectBeacon.Application.Tests;

using Application.Persistence;
using Application.Common;
using Application.Agents;
using Application.Tasks;
using Application.Authorization;
using Domain.Entities.Identity;
using Domain.Entities.Agents;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Application.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ModelBackendHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public ModelBackendHandlerTests()
    {
        // Dispose the unscoped token right away: the handlers' contexts must see the
        // fail-closed tenant filter, so the AsyncLocal flag must not leak into test bodies.
        (_connection, _db, var unscoped) = HandlerSqlite.Open();
        unscoped.Dispose();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static readonly Guid AccountA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1");
    private static readonly Guid AccountB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb2");

    private sealed class RecordingLlamaSwapProxy : ILlamaSwapProxy
    {
        public int ReloadCalls { get; private set; }
        public int UnloadCalls { get; private set; }
        public List<Guid?> StatusTargets { get; } = [];
        public List<Guid?> ReloadTargets { get; } = [];
        public List<Guid?> UnloadTargets { get; } = [];

        public Task<LlamaSwapStatusDto> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new LlamaSwapStatusDto(true, true, null, null, null, null));

        public Task<LlamaSwapStatusDto> GetStatusAsync(Guid? deviceId, CancellationToken ct = default)
        {
            StatusTargets.Add(deviceId);
            return Task.FromResult(new LlamaSwapStatusDto(true, true, null, null, null, null));
        }

        public Task<bool> ReloadAsync(CancellationToken ct = default)
        {
            ReloadCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> ReloadAsync(Guid? deviceId, CancellationToken ct = default)
        {
            ReloadCalls++;
            ReloadTargets.Add(deviceId);
            return Task.FromResult(true);
        }

        public Task<bool> UnloadAsync(CancellationToken ct = default)
        {
            UnloadCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> UnloadAsync(Guid? deviceId, CancellationToken ct = default)
        {
            UnloadCalls++;
            UnloadTargets.Add(deviceId);
            return Task.FromResult(true);
        }
    }

    private async Task<Guid> SeedMemberAsync(Guid projectId)
    {
        using (TenantScope.EnterUnscoped())
        {
            var id = Guid.NewGuid();
            var user = User.Create(
                "member-" + id.ToString("N"),
                id.ToString("N") + "@beacon.local",
                "hash");
            _db.Users.Add(user);
            await _db.SaveChangesAsync();
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, user.Id, MemberRole.Member));
            await _db.SaveChangesAsync();
            return user.Id;
        }
    }

    private static ActorContext ProjectActor(Guid userId, Guid projectId) =>
        new(ActorType.Human, userId, false, null, null, projectId, null, ApiTokenCapability.None);

    private static async Task<(Guid OrgId, Guid ProjectId)> SeedProjectAsync(BeaconDbContext db, string orgName, string projectName)
    {
        using (TenantScope.EnterUnscoped())
        {
            var org = Org.Create(orgName, null);
            db.Orgs.Add(org);
            await db.SaveChangesAsync();
            var project = Project.Create(projectName, null, org.Id);
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            return (org.Id, project.Id);
        }
    }

    private async Task<Guid> SeedOwnerAsync(Guid projectId)
    {
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("owner-" + projectId.ToString("N"), projectId.ToString("N") + "@beacon.local", "hash");
            _db.Users.Add(user);
            await _db.SaveChangesAsync();
            _db.ProjectMembers.Add(ProjectMember.Create(projectId, user.Id, MemberRole.Owner));
            await _db.SaveChangesAsync();
            return user.Id;
        }
    }

    private static TenantContext Scope(Guid projectId)
    {
        var tenant = new TenantContext();
        tenant.Assign(projectId, null, unscoped: false);
        return tenant;
    }

    private static TenantContext EmptyGuidScope()
    {
        var tenant = new TenantContext();
        tenant.Assign(Guid.Empty, null, unscoped: false);
        return tenant;
    }

    private async Task<int> CountBackendsAsync()
    {
        using (TenantScope.EnterUnscoped())
            return await _db.LocalModelBackends.CountAsync();
    }

    private async Task<Guid> SeedConnectionAsync(
        Guid userId,
        string providerId,
        string name,
        string modelId = "model-x",
        bool enabled = true)
    {
        var connection = AgentProviderConnection.Create(
            userId, providerId, modelId, "https://conn.local/v1", "sealed-cipher",
            name: name, enabled: enabled);
        using (TenantScope.EnterUnscoped())
        {
            _db.AgentProviderConnections.Add(connection);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        return connection.Id;
    }

    private async Task<int> CountBindingsAsync()
    {
        using (TenantScope.EnterUnscoped())
            return await _db.RoleBindings.CountAsync();
    }

    [Fact]
    public async Task Upsert_CreatesBackend_InScope()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "llama-small", ModelBackendType.LlamaCpp, "llama-server -m small.gguf", 8192, 300, AccountA, new[] { "--no-mmap" })), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var dto = result.Value!;
        Assert.Equal("llama-small", dto.Name);
        Assert.Equal(ModelBackendType.LlamaCpp, dto.BackendType);
        Assert.Equal("llama-server -m small.gguf", dto.LaunchCommand);
        Assert.Equal(8192, dto.ContextSize);
        Assert.Equal(300, dto.Ttl);
        Assert.Equal(new[] { "--no-mmap" }, dto.ExtraFlags);
        Assert.False(dto.Concurrent);
        Assert.Equal(AccountA, dto.UserId);
        Assert.NotNull(dto.UpdatedAt);
        Assert.Equal(1, await CountBackendsAsync());
    }

    [Fact]
    public async Task Upsert_UpdateById_PreservesRow()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "old", ModelBackendType.LlamaCpp, "old-cmd", 1024, 0, AccountA)), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var updated = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(created.Value!.Id, "new", ModelBackendType.OpenAiCompatible, "new-cmd", 2048, 60, AccountA, null, false, null, "xai/grok-3")), TestContext.Current.CancellationToken);

        Assert.True(updated.Success, updated.Error);
        Assert.Equal(created.Value.Id, updated.Value!.Id);
        Assert.Equal("new", updated.Value.Name);
        Assert.Equal(ModelBackendType.OpenAiCompatible, updated.Value.BackendType);
        Assert.Equal(string.Empty, updated.Value.LaunchCommand);
        Assert.Equal(2048, updated.Value.ContextSize);
        Assert.False(updated.Value.Concurrent);
        Assert.Equal(1, await CountBackendsAsync());
    }

    [Fact]
    public async Task Upsert_PersistsConcurrentFlag()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "embed", ModelBackendType.LlamaCpp, "llama-server -m e.gguf --port ${PORT}", 512, 0, AccountA, null, true)), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.True(created.Value!.Concurrent);

        var updated = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(created.Value.Id, "embed", ModelBackendType.LlamaCpp, "llama-server -m e.gguf --port ${PORT}", 512, 0, AccountA, null, false)), TestContext.Current.CancellationToken);
        Assert.True(updated.Success, updated.Error);
        Assert.False(updated.Value!.Concurrent);
    }

    [Fact]
    public async Task Upsert_UpdateForeignProject_NotFound()
    {
        var (_, projectA) = await SeedProjectAsync(_db, "OrgA", "A");
        var (_, projectB) = await SeedProjectAsync(_db, "OrgB", "B");

        var foreign = LocalModelBackend.Create("foreign", ModelBackendType.LlamaCpp, "cmd", 1024, 0, AccountB);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(foreign);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectA)), TestProtectors.Dev());
        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(foreign.Id, "foreign", ModelBackendType.LlamaCpp, "cmd", 1024, 0, AccountA)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Model backend not found.", result.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upsert_NoScope_FailClosed(bool emptyGuidScope)
    {
        var request = new UpsertLocalModelBackendRequest(null, "x", ModelBackendType.LlamaCpp, "cmd", 1024, 0, Guid.Empty);
        var handler = emptyGuidScope
            ? new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, EmptyGuidScope()), TestProtectors.Dev())
            : new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(request), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Account is not resolved.", result.Error);
    }

    [Fact]
    public async Task Upsert_InvalidInput_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var noName = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "  ", ModelBackendType.LlamaCpp, "cmd", 1024, 0, AccountA)), TestContext.Current.CancellationToken);
        Assert.False(noName.Success);
        Assert.Equal("Name is required (max 200 characters).", noName.Error);

        var noLaunch = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "name", ModelBackendType.LlamaCpp, "  ", 1024, 0, AccountA)), TestContext.Current.CancellationToken);
        Assert.False(noLaunch.Success);
        Assert.Equal("LaunchCommand is required (max 1000 characters).", noLaunch.Error);

        var negative = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "name", ModelBackendType.LlamaCpp, "cmd", 1024, -1, AccountA)), TestContext.Current.CancellationToken);
        Assert.False(negative.Success);
        Assert.Equal("ContextSize and Ttl must be non-negative.", negative.Error);
    }

    [Fact]
    public async Task Upsert_RemoteBackend_KnownProvider_StoresDefaultUrlAndSealedKey()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-3", BaseUrl: null, ApiKey: "sk-test")), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        using (TenantScope.EnterUnscoped())
        {
            var connection = await _db.AgentProviderConnections.SingleAsync(c => c.UserId == AccountA && c.ProviderId == "xai", TestContext.Current.CancellationToken);
            Assert.Equal("grok-3", connection.ModelId);
            Assert.Equal("https://api.x.ai/v1", connection.BaseUrl);
            Assert.Equal("sk-test", TestProtectors.Dev().Open(connection.ApiKeyCipher));
        }
    }

    [Fact]
    public async Task Upsert_RemoteBackend_SecondUpsert_KeepsStoredConnectionModel()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-3", ApiKey: "sk-test")), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var updated = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(created.Value!.Id, "grok-4", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-4", BaseUrl: "", ApiKey: null)), TestContext.Current.CancellationToken);

        Assert.True(updated.Success, updated.Error);
        using (TenantScope.EnterUnscoped())
        {
            var connection = await _db.AgentProviderConnections.SingleAsync(c => c.UserId == AccountA && c.ProviderId == "xai", TestContext.Current.CancellationToken);
            // Editing the model must not rewrite the connection's default model (TZ §16.2),
            // and an empty URL field keeps the stored default.
            Assert.Equal("grok-3", connection.ModelId);
            Assert.Equal("https://api.x.ai/v1", connection.BaseUrl);
            Assert.True(connection.ApiKeyCipher.Length > 0);
        }
    }

    [Fact]
    public async Task Upsert_RemoteBackend_CustomProvider_EmptyUrl_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "local", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "my-server/llama-3", BaseUrl: null)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("my-server", result.Error);
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(0, await _db.AgentProviderConnections.CountAsync(c => c.UserId == AccountA, TestContext.Current.CancellationToken));
            Assert.Equal(0, await _db.LocalModelBackends.CountAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Upsert_RemoteBackend_KeepsStoredUrlWhenFieldEmpty()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "local", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "my-server/llama-3", BaseUrl: "https://proxy.local/v1", ApiKey: "sk-local")), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var updated = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(created.Value!.Id, "local2", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "my-server/llama-4", BaseUrl: "")), TestContext.Current.CancellationToken);

        Assert.True(updated.Success, updated.Error);
        using (TenantScope.EnterUnscoped())
        {
            var connection = await _db.AgentProviderConnections.SingleAsync(c => c.UserId == AccountA && c.ProviderId == "my-server", TestContext.Current.CancellationToken);
            Assert.Equal("https://proxy.local/v1", connection.BaseUrl);
        }
    }

    [Fact]
    public async Task Upsert_RemoteBackend_ClearApiKey_RemovesStoredKey()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-3", ApiKey: "sk-test")), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var updated = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(created.Value!.Id, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-3", ClearApiKey: true)), TestContext.Current.CancellationToken);

        Assert.True(updated.Success, updated.Error);
        using (TenantScope.EnterUnscoped())
        {
            var connection = await _db.AgentProviderConnections.SingleAsync(c => c.UserId == AccountA && c.ProviderId == "xai", TestContext.Current.CancellationToken);
            Assert.Equal(string.Empty, connection.ApiKeyCipher);
        }
    }

    [Fact]
    public async Task Upsert_RemoteBackend_ExplicitConnection_BindsAndNormalizesBareModelId()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var personal = await SeedConnectionAsync(AccountA, "xai", "xAI Personal");
        var work = await SeedConnectionAsync(AccountA, "xai", "xAI Work");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "grok-3", ConnectionId: work)), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(work, result.Value!.ConnectionId);
        Assert.Equal("xAI Work", result.Value.ConnectionName);
        // The connection determines the provider; the bare id becomes the model part.
        Assert.Equal("xai/grok-3", result.Value.ProviderModelId);
        using (TenantScope.EnterUnscoped())
        {
            var backend = await _db.LocalModelBackends.SingleAsync(b => b.Id == result.Value.Id, TestContext.Current.CancellationToken);
            Assert.Equal(work, backend.ConnectionId);
            // The bound connection keeps owning its URL and credential untouched.
            var untouched = await _db.AgentProviderConnections.SingleAsync(c => c.Id == personal, TestContext.Current.CancellationToken);
            Assert.Equal("xAI Personal", untouched.Name);
            Assert.Equal("https://conn.local/v1", untouched.BaseUrl);
            Assert.Equal("sealed-cipher", untouched.ApiKeyCipher);
        }
    }

    [Fact]
    public async Task Upsert_RemoteBackend_ExplicitConnection_LegacyStringMustMatchProvider()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var connection = await SeedConnectionAsync(AccountA, "xai", "xAI");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var matched = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-4", ConnectionId: connection)), TestContext.Current.CancellationToken);
        Assert.True(matched.Success, matched.Error);
        Assert.Equal("xai/grok-4", matched.Value!.ProviderModelId);

        var mismatched = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "gpt", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "openai/gpt-4o", ConnectionId: connection)), TestContext.Current.CancellationToken);
        Assert.False(mismatched.Success);
        Assert.Contains("does not match connection", mismatched.Error);
    }

    [Fact]
    public async Task Upsert_RemoteBackend_ExplicitConnection_DisabledOrForeign_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var disabled = await SeedConnectionAsync(AccountA, "xai", "xAI Off", enabled: false);
        var foreign = await SeedConnectionAsync(AccountB, "xai", "Other User's");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var off = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "grok-3", ConnectionId: disabled)), TestContext.Current.CancellationToken);
        Assert.False(off.Success);
        Assert.Contains("disabled", off.Error);

        var notMine = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "grok-3", ConnectionId: foreign)), TestContext.Current.CancellationToken);
        Assert.False(notMine.Success);
        Assert.Contains("Connection not found", notMine.Error);
    }

    [Fact]
    public async Task Upsert_RemoteBackend_AmbiguousProvider_WithoutSelection_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        await SeedConnectionAsync(AccountA, "xai", "xAI Personal");
        await SeedConnectionAsync(AccountA, "xai", "xAI Work");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "xai/grok-3")), TestContext.Current.CancellationToken);

        // TZ §4.3: never guess which connection of several serves the model.
        Assert.False(result.Success);
        Assert.Contains("Multiple connections", result.Error);
        Assert.Equal(0, await CountBackendsAsync());
    }

    [Fact]
    public async Task Upsert_RemoteBackend_BareModelId_WithoutConnection_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "grok-3")), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("provider/model", result.Error);
        Assert.Equal(0, await CountBackendsAsync());
    }

    [Fact]
    public async Task Upsert_LlamaCpp_WithConnection_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var connection = await SeedConnectionAsync(AccountA, "xai", "xAI");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var result = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "llama", ModelBackendType.LlamaCpp, "llama-server -m x.gguf", 8192, 0, AccountA,
                ConnectionId: connection)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("not bound", result.Error);
    }

    [Fact]
    public async Task DeleteConnection_DependentModel_FailsUntilModelIsGone()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var connection = await SeedConnectionAsync(AccountA, "xai", "xAI");
        var upsert = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await upsert.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "grok", ModelBackendType.OpenAiCompatible, "", 8192, 0, AccountA,
                ProviderModelId: "grok-3", ConnectionId: connection)), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var del = new DeleteAgentProviderConnectionHandler(HandlerSqlite.Factory(_connection, Scope(projectId)));
        var blocked = await del.HandleAsync(
            new DeleteAgentProviderConnectionCommand(new DeleteAgentProviderConnectionRequest(AccountA, connection)),
            TestContext.Current.CancellationToken);

        // TZ §15.1: dependent model definitions block connection deletion.
        Assert.False(blocked.Success);
        Assert.Contains("model definition", blocked.Error);

        var delBackend = new DeleteLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)));
        var removed = await delBackend.HandleAsync(
            new DeleteLocalModelBackendCommand(new DeleteLocalModelBackendRequest(created.Value!.Id, AccountA)),
            TestContext.Current.CancellationToken);
        Assert.True(removed.Success, removed.Error);

        var allowed = await del.HandleAsync(
            new DeleteAgentProviderConnectionCommand(new DeleteAgentProviderConnectionRequest(AccountA, connection)),
            TestContext.Current.CancellationToken);
        Assert.True(allowed.Success, allowed.Error);
    }

    [Fact]
    public async Task Delete_BoundBackend_FailsWithRoles()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var backend = LocalModelBackend.Create("bound", ModelBackendType.LlamaCpp, "cmd", 1024, 0, ownerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, backend.Id, projectId));
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Actor, backend.Id, projectId));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var handler = new DeleteLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)));
        var result = await handler.HandleAsync(new DeleteLocalModelBackendCommand(new DeleteLocalModelBackendRequest(backend.Id, ownerId)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("planner", result.Error);
        Assert.Contains("actor", result.Error);
        Assert.Contains("Unbind first", result.Error);
        Assert.Equal(1, await CountBackendsAsync());
    }

    [Fact]
    public async Task Delete_UnboundBackend_Ok()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var upsert = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());
        var created = await upsert.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "solo", ModelBackendType.FreeToken, "cmd", 1024, 0, AccountA, null, false, null, "xai/grok-3")), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var del = new DeleteLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)));
        var result = await del.HandleAsync(new DeleteLocalModelBackendCommand(new DeleteLocalModelBackendRequest(created.Value!.Id, AccountA)), TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.Equal(0, await CountBackendsAsync());
    }

    [Fact]
    public async Task Delete_Missing_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new DeleteLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)));

        var result = await handler.HandleAsync(new DeleteLocalModelBackendCommand(new DeleteLocalModelBackendRequest(Guid.NewGuid(), AccountA)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Model backend not found.", result.Error);
    }

    [Theory]
    [InlineData(ModelBackendType.FreeToken)]
    [InlineData(ModelBackendType.OpenAiCompatible)]
    public async Task SessionSpawner_DoesNotCreateLlamaSwapLaunchSpec_ForRemoteProviders(ModelBackendType backendType)
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var backend = LocalModelBackend.Create(
            "remote", backendType, "must-not-run-as-process", 8192, 0, ownerId,
            providerModelId: "provider/model");
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Actor, backend.Id, projectId));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var spawner = new ManualSessionSpawner(new Infrastructure.LlamaSwap.LlamaSwapCatalog());
        await using var scopedDb = HandlerSqlite.Factory(_connection, Scope(projectId)).CreateDbContext();
        var session = await spawner.SpawnAsync(
            scopedDb, projectId, PipelineRole.Actor, Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(backend.Id, session.ModelBackendId);
        // The daemon resolves the provider from the model string, so a remote session carries
        // the provider/model reference, never the display name (TZ §15.4).
        Assert.Equal("provider/model", session.ModelName);
        Assert.Null(session.LaunchSpec);
    }

    [Theory]
    [InlineData(ModelBackendType.Basalt)]
    [InlineData(ModelBackendType.Strata)]
    public async Task Upsert_LocalEngineBackend_RequiresLaunchCommandAndRejectsConnection(ModelBackendType backendType)
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var handler = new UpsertLocalModelBackendHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), TestProtectors.Dev());

        var missing = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "engine", backendType, "   ", 8192, 300, AccountA)), TestContext.Current.CancellationToken);
        Assert.False(missing.Success);
        Assert.Equal("LaunchCommand is required (max 1000 characters).", missing.Error);

        var created = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "engine", backendType, "engine serve --port ${PORT}", 8192, 300, AccountA, new[] { "--flag" }, true)), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal(backendType, created.Value!.BackendType);
        Assert.Equal("engine serve --port ${PORT}", created.Value.LaunchCommand);
        Assert.Equal(new[] { "--flag" }, created.Value.ExtraFlags);
        Assert.True(created.Value.Concurrent);
        Assert.Null(created.Value.ConnectionId);

        var bound = await handler.HandleAsync(new UpsertLocalModelBackendCommand(
            new UpsertLocalModelBackendRequest(null, "engine2", backendType, "engine serve", 1024, 0, AccountA, ConnectionId: Guid.NewGuid())), TestContext.Current.CancellationToken);
        Assert.False(bound.Success);
        Assert.Equal("Local engine models are not bound to provider connections.", bound.Error);
    }

    [Theory]
    [InlineData(ModelBackendType.Basalt)]
    [InlineData(ModelBackendType.Strata)]
    public async Task SessionSpawner_LocalEngineBackend_GettsProcessLaunchSpec(ModelBackendType backendType)
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var backend = LocalModelBackend.Create(
            "local-engine", backendType, "engine serve --port ${PORT}", 8192, 0, ownerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Actor, backend.Id, projectId));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var spawner = new ManualSessionSpawner(new Infrastructure.LlamaSwap.LlamaSwapCatalog());
        await using var scopedDb = HandlerSqlite.Factory(_connection, Scope(projectId)).CreateDbContext();
        var session = await spawner.SpawnAsync(
            scopedDb, projectId, PipelineRole.Actor, Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(backend.Id, session.ModelBackendId);
        Assert.Equal("local-engine", session.ModelName);
        Assert.NotNull(session.LaunchSpec);
        Assert.Contains("engine serve", session.LaunchSpec!, StringComparison.Ordinal);
        // The reasoning-preserve suffix is an llama.cpp server flag; other engines never get it.
        Assert.DoesNotContain("--no-reasoning-preserve", session.LaunchSpec!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetRoleBinding_CreatesThenRepoints()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var first = LocalModelBackend.Create("first", ModelBackendType.LlamaCpp, "c1", 1024, 0, ownerId);
        var second = LocalModelBackend.Create("second", ModelBackendType.LlamaCpp, "c2", 2048, 0, ownerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.AddRange(first, second);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actor = new ActorContext(ActorType.Human, ownerId, false, null, null, null, null, ApiTokenCapability.None);
        var handler = new SetRoleBindingHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), new AuthorizationService());
        var created = await handler.HandleAsync(new SetRoleBindingCommand(new SetRoleBindingRequest(PipelineRole.Actor, first.Id), actor), TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        Assert.Equal(projectId, created.Value!.ProjectId);

        var repointed = await handler.HandleAsync(new SetRoleBindingCommand(new SetRoleBindingRequest(PipelineRole.Actor, second.Id), actor), TestContext.Current.CancellationToken);
        Assert.True(repointed.Success, repointed.Error);
        Assert.Equal(created.Value.Id, repointed.Value!.Id);
        Assert.Equal(second.Id, repointed.Value.ModelBackendId);
        Assert.Equal(1, await CountBindingsAsync());
    }

    [Fact]
    public async Task SetRoleBinding_NonAdminActor_IsForbiddenAtApplicationBoundary()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var outsider = User.Create("model-outsider", "model-outsider@beacon.local", "hash");
        var backend = LocalModelBackend.Create("owner-model", ModelBackendType.LlamaCpp, "cmd", 1024, 0, ownerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(outsider);
            _db.LocalModelBackends.Add(backend);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actor = new ActorContext(ActorType.Human, outsider.Id, false, null, null, null, null, ApiTokenCapability.None);
        var handler = new SetRoleBindingHandler(
            HandlerSqlite.Factory(_connection, Scope(projectId)), new AuthorizationService());

        var result = await handler.HandleAsync(
            new SetRoleBindingCommand(new SetRoleBindingRequest(PipelineRole.Actor, backend.Id), actor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Equal(ErrorCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, await CountBindingsAsync());
    }

    [Fact]
    public async Task SetRoleBinding_UnauthorizedRequestedProjectWithFailClosedScope_IsForbidden()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var outsider = User.Create("scope-outsider", "scope-outsider@beacon.local", "hash");
        var backend = LocalModelBackend.Create("owner-model", ModelBackendType.LlamaCpp, "cmd", 1024, 0, ownerId);
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(outsider);
            _db.LocalModelBackends.Add(backend);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actor = new ActorContext(ActorType.Human, outsider.Id, false, null, null, null, null, ApiTokenCapability.None);
        var handler = new SetRoleBindingHandler(
            HandlerSqlite.Factory(_connection, EmptyGuidScope()), new AuthorizationService());

        var result = await handler.HandleAsync(
            new SetRoleBindingCommand(
                new SetRoleBindingRequest(PipelineRole.Actor, backend.Id), actor, projectId),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Equal(ErrorCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, await CountBindingsAsync());
    }

    [Fact]
    public async Task SetRoleBinding_UnknownBackend_Fails()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var ownerId = await SeedOwnerAsync(projectId);
        var actor = new ActorContext(ActorType.Human, ownerId, false, null, null, null, null, ApiTokenCapability.None);
        var handler = new SetRoleBindingHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), new AuthorizationService());

        var result = await handler.HandleAsync(new SetRoleBindingCommand(new SetRoleBindingRequest(PipelineRole.Review, Guid.NewGuid()), actor), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Model backend not found.", result.Error);
    }

    [Fact]
    public async Task RemoveRoleBinding_Toggles()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "OrgA", "A");
        var backend = LocalModelBackend.Create("solo", ModelBackendType.LlamaCpp, "cmd", 1024, 0, projectId);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.Add(backend);
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, backend.Id, projectId));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var ownerId = await SeedOwnerAsync(projectId);
        var actor = new ActorContext(ActorType.Human, ownerId, false, null, null, null, null, ApiTokenCapability.None);
        var handler = new RemoveRoleBindingHandler(HandlerSqlite.Factory(_connection, Scope(projectId)), new AuthorizationService());
        var removed = await handler.HandleAsync(new RemoveRoleBindingCommand(new RemoveRoleBindingRequest(PipelineRole.Planner), actor), TestContext.Current.CancellationToken);
        Assert.True(removed.Success, removed.Error);

        var again = await handler.HandleAsync(new RemoveRoleBindingCommand(new RemoveRoleBindingRequest(PipelineRole.Planner), actor), TestContext.Current.CancellationToken);
        Assert.False(again.Success);
        Assert.Equal("Role binding not found.", again.Error);
    }

    [Fact]
    public async Task Registry_ScopedAndSorted()
    {
        var (_, projectA) = await SeedProjectAsync(_db, "OrgA", "A");
        var (_, projectB) = await SeedProjectAsync(_db, "OrgB", "B");
        var ownerA = await SeedOwnerAsync(projectA);
        var ownerB = await SeedOwnerAsync(projectB);

        var beta = LocalModelBackend.Create("beta", ModelBackendType.LlamaCpp, "b", 1024, 0, ownerA);
        var alpha = LocalModelBackend.Create("alpha", ModelBackendType.LlamaCpp, "a", 2048, 0, ownerA);
        var other = LocalModelBackend.Create("other", ModelBackendType.FreeToken, "o", 512, 0, ownerB);
        using (TenantScope.EnterUnscoped())
        {
            _db.LocalModelBackends.AddRange(beta, alpha, other);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Review, alpha.Id, projectA));
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Actor, beta.Id, projectA));
            _db.RoleBindings.Add(RoleBinding.Create(PipelineRole.Planner, other.Id, projectB));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var handler = new GetModelRegistryHandler(HandlerSqlite.Factory(_connection, Scope(projectA)));
        var result = await handler.HandleAsync(new GetModelRegistryCommand(ownerA), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(ownerA, result.Value!.UserId);
        Assert.Equal(new[] { alpha.Id, beta.Id }, result.Value.Backends.Select(b => b.Id).ToList());
        Assert.Equal(new[] { "alpha", "beta" }, result.Value.Backends.Select(b => b.Name).ToList());
        Assert.Equal(new[] { PipelineRole.Actor, PipelineRole.Review }, result.Value.Bindings.Select(r => r.Role).ToList());
    }

    [Fact]
    public async Task Registry_NoScope_FailClosed()
    {
        var handler = new GetModelRegistryHandler(HandlerSqlite.Factory(_connection));

        var result = await handler.HandleAsync(new GetModelRegistryCommand(Guid.Empty), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Account is not resolved.", result.Error);
    }

    [Fact]
    public async Task Proxy_ReloadAndUnloadRequireProjectAdminister()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "ProxyOrg", "ProxyProject");
        var ownerId = await SeedOwnerAsync(projectId);
        var memberId = await SeedMemberAsync(projectId);
        var proxy = new RecordingLlamaSwapProxy();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var authorization = new AuthorizationService();
        var reload = new ReloadProxyHandler(factory, proxy, authorization);
        var unload = new UnloadProxyHandler(factory, proxy, authorization);

        var memberReload = await reload.HandleAsync(
            new ReloadProxyCommand(ProjectActor(memberId, projectId), projectId),
            TestContext.Current.CancellationToken);
        var memberUnload = await unload.HandleAsync(
            new UnloadProxyCommand(ProjectActor(memberId, projectId), projectId),
            TestContext.Current.CancellationToken);
        Assert.False(memberReload.Success);
        Assert.Equal(ErrorKind.Forbidden, memberReload.Kind);
        Assert.False(memberUnload.Success);
        Assert.Equal(ErrorKind.Forbidden, memberUnload.Kind);
        Assert.Equal(0, proxy.ReloadCalls);
        Assert.Equal(0, proxy.UnloadCalls);

        var mismatchedScope = await reload.HandleAsync(
            new ReloadProxyCommand(ProjectActor(ownerId, projectId), Guid.NewGuid()),
            TestContext.Current.CancellationToken);
        Assert.False(mismatchedScope.Success);
        Assert.Equal(ErrorKind.Forbidden, mismatchedScope.Kind);
        Assert.Equal(0, proxy.ReloadCalls);

        var ownerReload = await reload.HandleAsync(
            new ReloadProxyCommand(ProjectActor(ownerId, projectId), projectId),
            TestContext.Current.CancellationToken);
        var ownerUnload = await unload.HandleAsync(
            new UnloadProxyCommand(ProjectActor(ownerId, projectId), projectId),
            TestContext.Current.CancellationToken);
        Assert.True(ownerReload.Success, ownerReload.Error);
        Assert.True(ownerUnload.Success, ownerUnload.Error);
        Assert.Equal(1, proxy.ReloadCalls);
        Assert.Equal(1, proxy.UnloadCalls);
    }

    [Fact]
    public async Task Proxy_ReadReloadAndUnloadForwardTheExplicitDeviceTarget()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "ProxyTargetOrg", "ProxyTargetProject");
        var ownerId = await SeedOwnerAsync(projectId);
        var proxy = new RecordingLlamaSwapProxy();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var authorization = new AuthorizationService();
        var status = new GetProxyStatusHandler(proxy);
        var reload = new ReloadProxyHandler(factory, proxy, authorization);
        var unload = new UnloadProxyHandler(factory, proxy, authorization);
        var selectedDeviceId = Guid.NewGuid();

        var read = await status.HandleAsync(
            new GetProxyStatusCommand(selectedDeviceId), TestContext.Current.CancellationToken);
        var reloaded = await reload.HandleAsync(
            new ReloadProxyCommand(ProjectActor(ownerId, projectId), projectId, selectedDeviceId),
            TestContext.Current.CancellationToken);
        var unloaded = await unload.HandleAsync(
            new UnloadProxyCommand(ProjectActor(ownerId, projectId), projectId, selectedDeviceId),
            TestContext.Current.CancellationToken);

        Assert.True(read.Success, read.Error);
        Assert.True(reloaded.Success, reloaded.Error);
        Assert.True(unloaded.Success, unloaded.Error);
        Assert.Equal(new Guid?[] { selectedDeviceId, selectedDeviceId, selectedDeviceId }, proxy.StatusTargets);
        Assert.Equal(new Guid?[] { selectedDeviceId }, proxy.ReloadTargets);
        Assert.Equal(new Guid?[] { selectedDeviceId }, proxy.UnloadTargets);
    }

    [Fact]
    public async Task Proxy_Unavailable_DegradesWithoutException()
    {
        var (_, projectId) = await SeedProjectAsync(_db, "ProxyOfflineOrg", "ProxyOfflineProject");
        var ownerId = await SeedOwnerAsync(projectId);
        var proxy = new UnavailableLlamaSwapProxy();
        var factory = HandlerSqlite.Factory(_connection, Scope(projectId));
        var actor = ProjectActor(ownerId, projectId);

        var status = await new GetProxyStatusHandler(proxy).HandleAsync(new GetProxyStatusCommand(), TestContext.Current.CancellationToken);
        Assert.True(status.Success, status.Error);
        Assert.False(status.Value!.Available);
        Assert.False(status.Value.Healthy);
        Assert.Equal("The local model runtime is not available.", status.Value.Error);

        var reload = await new ReloadProxyHandler(factory, proxy, new AuthorizationService())
            .HandleAsync(new ReloadProxyCommand(actor, projectId), TestContext.Current.CancellationToken);
        Assert.False(reload.Success);
        Assert.Equal("The local model runtime is not available.", reload.Error);

        var unload = await new UnloadProxyHandler(factory, proxy, new AuthorizationService())
            .HandleAsync(new UnloadProxyCommand(actor, projectId), TestContext.Current.CancellationToken);
        Assert.False(unload.Success);
        Assert.Equal("The local model runtime is not available.", unload.Error);
    }
}
