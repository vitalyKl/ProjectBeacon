namespace ProjectBeacon.Application.Tests;

using Application.Agents;
using Application.Chat;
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
        Assert.Equal("beacon-local/qwen", resolved);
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
        Assert.Equal("beacon-local/engine-model", resolved);
    }
}
