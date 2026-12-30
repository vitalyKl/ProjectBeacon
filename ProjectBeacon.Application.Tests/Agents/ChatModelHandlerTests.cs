namespace ProjectBeacon.Application.Tests;

using Application.Agents;
using Application.Chat;
using Application.Common;
using Domain.Entities.Identity;
using Domain.Entities.Agents;
using Domain.Enums;
using Infrastructure.Data;

public sealed class ChatModelHandlerTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public ChatModelHandlerTests()
    {
        (_connection, _db, var unscoped) = HandlerSqlite.Open();
        unscoped.Dispose();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task EmptyPrompt_UsesTheAccountChatModel()
    {
        Guid userId;
        Guid backendId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("chat-user", "chat-model@beacon.local", "hash");
            _db.Users.Add(user);
            var backend = LocalModelBackend.Create("qwen", ModelBackendType.LlamaCpp, "llama-server -m q.gguf", 4096, 30, user.Id);
            _db.LocalModelBackends.Add(backend);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            userId = user.Id;
            backendId = backend.Id;
        }

        var factory = HandlerSqlite.Factory(_connection);
        var saved = await new SetChatModelHandler(factory).HandleAsync(new SetChatModelCommand(new SetChatModelRequest(userId, backendId)), TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);
        Assert.Equal(backendId, saved.Value);

        await using var db = factory.CreateDbContext();
        var resolved = await ChatModelSelection.ResolveAsync(db, userId, null, TestContext.Current.CancellationToken);
        Assert.Equal("beacon-local/llama.cpp/qwen", resolved);
        Assert.Equal(4096, await ChatModelSelection.ResolveContextLimitAsync(
            db, userId, resolved, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(ModelBackendType.Basalt)]
    [InlineData(ModelBackendType.Strata)]
    public async Task LocalEngineChatModel_ResolvesToBeaconLocalRef(ModelBackendType backendType)
    {
        Guid userId;
        Guid backendId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("chat-user", "chat-model@beacon.local", "hash");
            _db.Users.Add(user);
            var backend = LocalModelBackend.Create("engine-model", backendType, "engine serve", 8192, 30, user.Id);
            _db.LocalModelBackends.Add(backend);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            userId = user.Id;
            backendId = backend.Id;
        }

        var factory = HandlerSqlite.Factory(_connection);
        var saved = await new SetChatModelHandler(factory).HandleAsync(new SetChatModelCommand(new SetChatModelRequest(userId, backendId)), TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);
        Assert.Equal(backendId, saved.Value);

        await using var db = factory.CreateDbContext();
        var resolved = await ChatModelSelection.ResolveAsync(db, userId, null, TestContext.Current.CancellationToken);
        Assert.Equal($"beacon-local/{backendType.EngineKey()}/engine-model", resolved);
    }

    [Fact]
    public async Task LocalEngineModelIds_AreUniqueAcrossEnginesWithTheSameName()
    {
        Guid userId;
        Guid basaltId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("same-name-user", "same-name@beacon.local", "hash");
            _db.Users.Add(user);
            _db.LocalModelBackends.Add(LocalModelBackend.Create(
                "Muse", ModelBackendType.LlamaCpp, "llama-server -m muse.gguf", 4096, 30, user.Id));
            var basalt = LocalModelBackend.Create(
                "Muse", ModelBackendType.Basalt, "basalt serve --model muse.basalt", 8192, 30, user.Id);
            _db.LocalModelBackends.Add(basalt);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            userId = user.Id;
            basaltId = basalt.Id;
        }

        Assert.Equal("beacon-local/llama.cpp/Muse",
            ChatModelSelection.ResolveBackendModelId(ModelBackendType.LlamaCpp, "Muse", ""));
        var basaltModel = ChatModelSelection.ResolveBackendModelId(ModelBackendType.Basalt, "Muse", "");
        Assert.Equal("beacon-local/basalt/Muse", basaltModel);

        var factory = HandlerSqlite.Factory(_connection);
        await using var db = factory.CreateDbContext();
        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, basaltModel, null, TestContext.Current.CancellationToken);

        Assert.True(resolution.Success, resolution.Error);
        Assert.Equal(basaltId, resolution.Value!.BackendId);
        Assert.Equal(8192, await ChatModelSelection.ResolveContextLimitAsync(
            db, userId, resolution.Value.Model, TestContext.Current.CancellationToken));
    }

    private (Guid UserId, Guid BackendId) SeedBackend(string name = "qwen")
    {
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("chat-user", $"{name}-user@beacon.local", "hash");
            _db.Users.Add(user);
            var backend = LocalModelBackend.Create(name, ModelBackendType.LlamaCpp, "llama-server -m q.gguf", 4096, 30, user.Id);
            _db.LocalModelBackends.Add(backend);
            _db.SaveChanges();
            return (user.Id, backend.Id);
        }
    }

    [Fact]
    public async Task ResolveForSession_RequestedModelMatchingBackend_PersistsSelection()
    {
        var (userId, backendId) = SeedBackend();
        var factory = HandlerSqlite.Factory(_connection);
        await using var db = factory.CreateDbContext();

        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, "beacon-local/llama.cpp/qwen", null, TestContext.Current.CancellationToken);

        Assert.True(resolution.Success, resolution.Error);
        Assert.Equal("beacon-local/llama.cpp/qwen", resolution.Value!.Model);
        Assert.Equal(backendId, resolution.Value.BackendId);
    }

    [Fact]
    public async Task ResolveForSession_UnknownRequestedModel_StaysTransient()
    {
        var (userId, _) = SeedBackend();
        var factory = HandlerSqlite.Factory(_connection);
        await using var db = factory.CreateDbContext();

        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, "gpt-5-mini", null, TestContext.Current.CancellationToken);

        Assert.True(resolution.Success, resolution.Error);
        Assert.Equal("gpt-5-mini", resolution.Value!.Model);
        Assert.Null(resolution.Value.BackendId);
    }

    [Fact]
    public async Task ResolveForSession_SavedSelection_WinsOverUserDefault()
    {
        var (userId, savedId) = SeedBackend("qwen");
        Guid defaultId;
        using (TenantScope.EnterUnscoped())
        {
            var other = LocalModelBackend.Create("muse", ModelBackendType.LlamaCpp, "llama-server -m m.gguf", 8192, 30, userId);
            _db.LocalModelBackends.Add(other);
            _db.SaveChanges();
            defaultId = other.Id;
        }
        var factory = HandlerSqlite.Factory(_connection);
        var saved = await new SetChatModelHandler(factory)
            .HandleAsync(new SetChatModelCommand(new SetChatModelRequest(userId, defaultId)), TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);

        await using var db = factory.CreateDbContext();
        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, null, savedId, TestContext.Current.CancellationToken);

        Assert.True(resolution.Success, resolution.Error);
        Assert.Equal("beacon-local/llama.cpp/qwen", resolution.Value!.Model);
        Assert.Equal(savedId, resolution.Value.BackendId);
    }

    [Fact]
    public async Task ResolveForSession_SavedSelectionDeleted_FailsExplicitly()
    {
        var (userId, _) = SeedBackend();
        var factory = HandlerSqlite.Factory(_connection);
        await using var db = factory.CreateDbContext();

        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, null, Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.False(resolution.Success);
        Assert.Equal(ErrorKind.NotFound, resolution.Kind);
        Assert.Equal("Selected model is no longer available; choose a model.", resolution.Error);
    }

    [Fact]
    public async Task ResolveForSession_NoSelection_UsesUserDefaultWithoutPersisting()
    {
        var (userId, backendId) = SeedBackend();
        var factory = HandlerSqlite.Factory(_connection);
        var saved = await new SetChatModelHandler(factory)
            .HandleAsync(new SetChatModelCommand(new SetChatModelRequest(userId, backendId)), TestContext.Current.CancellationToken);
        Assert.True(saved.Success, saved.Error);

        await using var db = factory.CreateDbContext();
        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, null, null, TestContext.Current.CancellationToken);

        Assert.True(resolution.Success, resolution.Error);
        Assert.Equal("beacon-local/llama.cpp/qwen", resolution.Value!.Model);
        Assert.Null(resolution.Value.BackendId);
    }

    [Fact]
    public async Task ResolveForSession_NothingConfigured_ReturnsNullModel()
    {
        var (userId, _) = SeedBackend();
        var factory = HandlerSqlite.Factory(_connection);
        await using var db = factory.CreateDbContext();

        var resolution = await ChatModelSelection.ResolveForSessionAsync(
            db, userId, null, null, TestContext.Current.CancellationToken);

        Assert.True(resolution.Success, resolution.Error);
        Assert.Null(resolution.Value!.Model);
        Assert.Null(resolution.Value.BackendId);
    }
}
