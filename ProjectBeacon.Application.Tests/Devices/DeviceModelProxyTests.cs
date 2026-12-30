namespace ProjectBeacon.Application.Tests;

using Application.Persistence;
using Application.Common;
using Application.Devices;
using Application.Authorization;
using Domain.Entities.Identity;
using Domain.Entities.Agents;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.ModelRuntime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public sealed class DeviceModelProxyTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public DeviceModelProxyTests()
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
    public void ParseProbe_ReadsStatus()
    {
        var status = DeviceModelProxy.ParseProbe("""{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"qwen","memory":"1 GB","error":null}}""");
        Assert.NotNull(status);
        Assert.True(status!.Available);
        Assert.True(status.Healthy);
        Assert.Equal("qwen", status.LoadedModel);
        Assert.Equal("1 GB", status.Memory);
    }

    [Fact]
    public void ParseProbe_ReadsLoadedModelsAndHostLoad()
    {
        var status = DeviceModelProxy.ParseProbe(
            """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"Muse","loadedModels":[{"name":"Muse","state":"ready","runtimeKey":"basalt/Muse"},{"name":"Muse","state":"starting","runtimeKey":"llama.cpp/Muse"}]},"hostLoad":{"cpuPercent":12.5,"ramUsedBytes":1024,"ramTotalBytes":4096,"gpu":{"name":"RTX","utilizationPercent":40,"memoryUsedBytes":100,"memoryTotalBytes":200},"sampledAt":"2026-09-18T12:00:00Z"}}""");
        Assert.NotNull(status);
        Assert.Equal(2, status!.LoadedModels!.Count);
        Assert.Equal("Muse", status.LoadedModels[0].Name);
        Assert.Equal("basalt/Muse", status.LoadedModels[0].RuntimeKey);
        Assert.Equal("llama.cpp/Muse", status.LoadedModels[1].RuntimeKey);
        Assert.Equal("starting", status.LoadedModels[1].State);
        Assert.Equal(12.5, status.Host!.CpuPercent);
        Assert.Equal(1024, status.Host.RamUsedBytes);
        Assert.Equal("RTX", status.Host.Gpu!.Name);
        Assert.Equal(40, status.Host.Gpu.UtilizationPercent);
    }

    [Fact]
    public void ParseProbe_HostLoadWithNullFields_DoesNotThrow()
    {
        var status = DeviceModelProxy.ParseProbe(
            """{"hostLoad":{"cpuPercent":null,"ramUsedBytes":null,"ramTotalBytes":null,"gpu":null,"sampledAt":null}}""");
        Assert.Null(status);

        var partial = DeviceModelProxy.ParseProbe(
            """{"hostLoad":{"cpuPercent":null,"ramUsedBytes":1024,"ramTotalBytes":4096,"gpu":{"name":"RTX","utilizationPercent":null,"memoryUsedBytes":null,"memoryTotalBytes":null},"sampledAt":"2026-09-18T12:00:00Z"}}""");
        Assert.NotNull(partial);
        Assert.Null(partial!.Host!.CpuPercent);
        Assert.Equal(1024, partial.Host.RamUsedBytes);
        Assert.Equal("RTX", partial.Host.Gpu!.Name);
        Assert.Null(partial.Host.Gpu.UtilizationPercent);
    }

    [Fact]
    public async Task GetStatus_UsesOnlineDeviceProbe()
    {
        Guid projectId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev", "dev@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            projectId = project.Id;
            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp", user.Id)), TestContext.Current.CancellationToken);
            await new HeartbeatDeviceHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
                new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(created.Value!.Id,
                    """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"qwen"}}""", "{}")), TestContext.Current.CancellationToken);
            await new AttachRuntimeHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
                new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, created.Value.Id, user.Id, @"A:\work", TestActorFactory.MemberFor(project.Id, user.Id))), TestContext.Current.CancellationToken);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var services = new ServiceCollection();
        services.AddSingleton<IBeaconDbFactory>(factory);
        services.AddTransient<EnqueueCommandHandler>();
        services.AddTransient<GetCommandHandler>();
        services.AddSingleton<ICommandDispatcher, ApplicationDispatcher>();
        using var provider = services.BuildServiceProvider();
        var proxy = new DeviceModelProxy(factory, provider.GetRequiredService<ICommandDispatcher>());
        var status = await proxy.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.True(status.Available);
        Assert.Equal("qwen", status.LoadedModel);
    }

    [Fact]
    public async Task GetStatus_WithMultipleOnlineProjectRuntimesRequiresExplicitSelection()
    {
        Guid projectId;
        Guid firstDeviceId;
        Guid secondDeviceId;
        using (TenantScope.EnterUnscoped())
        {
            var owner = User.Create("multi-runtime-owner", "multi-runtime-owner@beacon.local", "hash");
            var org = Org.Create("Multi runtime org");
            _db.Users.Add(owner);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Multi runtime project", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            projectId = project.Id;

            var devices = new CreateDeviceHandler(HandlerSqlite.Factory(_connection));
            var first = await devices.HandleAsync(
                new CreateDeviceCommand(new CreateDeviceRequest("runtime-one", "fp-runtime-one", owner.Id)),
                TestContext.Current.CancellationToken);
            var second = await devices.HandleAsync(
                new CreateDeviceCommand(new CreateDeviceRequest("runtime-two", "fp-runtime-two", owner.Id)),
                TestContext.Current.CancellationToken);
            Assert.True(first.Success, first.Error);
            Assert.True(second.Success, second.Error);
            firstDeviceId = first.Value!.Id;
            secondDeviceId = second.Value!.Id;

            var heartbeat = new HeartbeatDeviceHandler(HandlerSqlite.Factory(_connection));
            var firstHeartbeat = await heartbeat.HandleAsync(
                new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                    firstDeviceId,
                    """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"model-one"}}""",
                    "{}")),
                TestContext.Current.CancellationToken);
            var secondHeartbeat = await heartbeat.HandleAsync(
                new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(
                    secondDeviceId,
                    """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"model-two"}}""",
                    "{}")),
                TestContext.Current.CancellationToken);
            Assert.True(firstHeartbeat.Success, firstHeartbeat.Error);
            Assert.True(secondHeartbeat.Success, secondHeartbeat.Error);

            var attach = new AttachRuntimeHandler(HandlerSqlite.Factory(_connection));
            var actor = TestActorFactory.MemberFor(project.Id, owner.Id);
            var firstAttached = await attach.HandleAsync(
                new AttachRuntimeCommand(new AttachRuntimeRequest(
                    project.Id, firstDeviceId, owner.Id, @"A:\runtime-one", actor)),
                TestContext.Current.CancellationToken);
            var secondAttached = await attach.HandleAsync(
                new AttachRuntimeCommand(new AttachRuntimeRequest(
                    project.Id, secondDeviceId, owner.Id, @"A:\runtime-two", actor)),
                TestContext.Current.CancellationToken);
            Assert.True(firstAttached.Success, firstAttached.Error);
            Assert.True(secondAttached.Success, secondAttached.Error);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var services = new ServiceCollection();
        services.AddSingleton<IBeaconDbFactory>(factory);
        services.AddTransient<EnqueueCommandHandler>();
        services.AddTransient<GetCommandHandler>();
        services.AddSingleton<ICommandDispatcher, ApplicationDispatcher>();
        using var provider = services.BuildServiceProvider();
        var proxy = new DeviceModelProxy(factory, provider.GetRequiredService<ICommandDispatcher>());

        var noSelection = await proxy.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.False(noSelection.Available);
        Assert.Null(noSelection.DeviceName);
        Assert.Null(noSelection.LoadedModel);
        Assert.Contains("Multiple project workstations are online", noSelection.Error);

        var firstStatus = await proxy.GetStatusAsync(firstDeviceId, TestContext.Current.CancellationToken);
        Assert.True(firstStatus.Available);
        Assert.Equal("runtime-one", firstStatus.DeviceName);
        Assert.Equal("model-one", firstStatus.LoadedModel);

        var secondStatus = await proxy.GetStatusAsync(secondDeviceId, TestContext.Current.CancellationToken);
        Assert.True(secondStatus.Available);
        Assert.Equal("runtime-two", secondStatus.DeviceName);
        Assert.Equal("model-two", secondStatus.LoadedModel);

        var unattachedStatus = await proxy.GetStatusAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.False(unattachedStatus.Available);
        Assert.Null(unattachedStatus.DeviceName);
        Assert.Null(unattachedStatus.LoadedModel);

        Assert.False(await proxy.ReloadAsync(TestContext.Current.CancellationToken));
        Assert.False(await proxy.UnloadAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters()
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetStatus_DoesNotReadOrControlMemberDeviceWithoutRuntimeBinding()
    {
        Guid projectId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev", "dev@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            projectId = project.Id;
            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("private-laptop", "fp", user.Id)), TestContext.Current.CancellationToken);
            await new HeartbeatDeviceHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
                new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(created.Value!.Id,
                    """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"private-model"},"hostLoad":{"cpuPercent":22,"ramUsedBytes":100,"ramTotalBytes":200,"sampledAt":"2026-09-20T12:00:00Z"}}""", "{}")), TestContext.Current.CancellationToken);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var services = new ServiceCollection();
        services.AddSingleton<IBeaconDbFactory>(factory);
        services.AddTransient<EnqueueCommandHandler>();
        services.AddTransient<GetCommandHandler>();
        services.AddSingleton<ICommandDispatcher, ApplicationDispatcher>();
        using var provider = services.BuildServiceProvider();
        var proxy = new DeviceModelProxy(factory, provider.GetRequiredService<ICommandDispatcher>());

        var status = await proxy.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.False(status.Available);
        Assert.Null(status.DeviceName);
        Assert.Null(status.LoadedModel);
        Assert.Null(status.Host);
        Assert.False(await proxy.ReloadAsync(TestContext.Current.CancellationToken));
        Assert.False(await proxy.UnloadAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters()
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetStatus_DoesNotFallbackToOnlineMemberDeviceWhenAttachedRuntimeIsOffline()
    {
        Guid projectId;
        using (TenantScope.EnterUnscoped())
        {
            var owner = User.Create("owner", "owner@beacon.local", "hash");
            var member = User.Create("member", "member@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.AddRange(owner, member);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.AddRange(
                ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
                ProjectMember.Create(project.Id, member.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            projectId = project.Id;

            var attachedDevice = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("attached-offline", "fp-owner", owner.Id)), TestContext.Current.CancellationToken);
            var unattachedDevice = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("member-private-online", "fp-member", member.Id)), TestContext.Current.CancellationToken);
            await new HeartbeatDeviceHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
                new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(unattachedDevice.Value!.Id,
                    """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"private-model"},"hostLoad":{"cpuPercent":88,"ramUsedBytes":180,"ramTotalBytes":200,"sampledAt":"2026-09-20T12:00:00Z"}}""", "{}")), TestContext.Current.CancellationToken);

            var attached = await new AttachRuntimeHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new AttachRuntimeCommand(new AttachRuntimeRequest(
                    project.Id, attachedDevice.Value!.Id, owner.Id, @"A:\work",
                    TestActorFactory.MemberFor(project.Id, owner.Id))), TestContext.Current.CancellationToken);
            Assert.True(attached.Success, attached.Error);
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, null, false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var services = new ServiceCollection();
        services.AddSingleton<IBeaconDbFactory>(factory);
        services.AddTransient<EnqueueCommandHandler>();
        services.AddTransient<GetCommandHandler>();
        services.AddSingleton<ICommandDispatcher, ApplicationDispatcher>();
        using var provider = services.BuildServiceProvider();
        var proxy = new DeviceModelProxy(factory, provider.GetRequiredService<ICommandDispatcher>());

        var status = await proxy.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.False(status.Available);
        Assert.Null(status.DeviceName);
        Assert.Null(status.LoadedModel);
        Assert.Null(status.Host);
        Assert.False(await proxy.ReloadAsync(TestContext.Current.CancellationToken));
        Assert.False(await proxy.UnloadAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await _db.WorkstationCommands.IgnoreQueryFilters()
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReloadProxyCommand_UsesProjectScopeForInheritedOrgAdminRuntimeOwner()
    {
        Guid projectId;
        Guid orgId;
        Guid userId;
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var owner = User.Create("org-runtime-owner", "org-runtime-owner@beacon.local", "hash");
            var org = Org.Create("Org runtime owner");
            _db.Users.Add(owner);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Shared project", null, org.Id);
            _db.Projects.Add(project);
            _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Admin));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            projectId = project.Id;
            orgId = org.Id;
            userId = owner.Id;

            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("org-admin-runtime", "fp-org-admin", owner.Id)), TestContext.Current.CancellationToken);
            deviceId = created.Value!.Id;
            await new HeartbeatDeviceHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
                new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId,
                    """{"llamaSwapStatus":{"available":true,"healthy":true,"loadedModel":"shared-model"}}""", "{}")), TestContext.Current.CancellationToken);

            var attached = await new AttachRuntimeHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new AttachRuntimeCommand(new AttachRuntimeRequest(
                    project.Id, deviceId, owner.Id, @"A:\work",
                    new ActorContext(
                        ActorType.Human, owner.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None))), TestContext.Current.CancellationToken);
            Assert.True(attached.Success, attached.Error);

            Assert.False(await _db.ProjectMembers.IgnoreQueryFilters()
                .AnyAsync(member => member.ProjectId == project.Id && member.UserId == owner.Id,
                    TestContext.Current.CancellationToken));
        }

        var tenant = new TenantContext();
        tenant.Assign(projectId, orgId, unscoped: false);
        var factory = HandlerSqlite.Factory(_connection, tenant);
        var handler = new EnqueueCommandHandler(factory);
        var queued = await handler.HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, userId, WorkstationCommandKind.ReloadProxy, "{}", projectId)),
            TestContext.Current.CancellationToken);

        Assert.True(queued.Success, queued.Error);
        Assert.Equal(WorkstationCommandKind.ReloadProxy, queued.Value!.Kind);
        Assert.Equal(projectId, queued.Value.ProjectId);
        Assert.Equal(deviceId, queued.Value.DeviceId);
    }

    [Fact]
    public async Task ModelRuntimeConfig_FromAttachedBackends()
    {
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev", "dev@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var project = Project.Create("P", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
            _db.LocalModelBackends.Add(LocalModelBackend.Create("qwen", ModelBackendType.LlamaCpp, "llama-server -m q.gguf", 4096, 30, user.Id, concurrent: true));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("laptop", "fp", user.Id)), TestContext.Current.CancellationToken);
            deviceId = created.Value!.Id;
            await new AttachRuntimeHandler(HandlerSqlite.Factory(_connection)).HandleAsync(
                new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, deviceId, user.Id, @"A:\work", TestActorFactory.MemberFor(project.Id, user.Id))), TestContext.Current.CancellationToken);
        }

        var result = await new GetModelRuntimeConfigHandler(HandlerSqlite.Factory(_connection), new ModelCatalog())
            .HandleAsync(new GetModelRuntimeConfigCommand(new GetModelRuntimeConfigRequest(deviceId)), TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        Assert.Equal(8080, result.Value!.Port);
        var models = result.Value.Models;
        Assert.NotNull(models);
        var model = Assert.Single(models);
        Assert.Equal("qwen", model.Name);
        Assert.Equal("llama-server --jinja -m q.gguf --ctx-size 4096", model.LaunchCommand);
        Assert.Equal(4096, model.ContextSize);
        Assert.Equal(30, model.Ttl);
        Assert.True(model.Concurrent);
        Assert.Equal("llama.cpp", model.Engine);
    }

    [Fact]
    public async Task ModelRuntimeConfig_StructuredModels_CarryProcessedCommands()
    {
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev2", "dev2@beacon.local", "hash");
            var org = Org.Create("Org2");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            _db.LocalModelBackends.Add(LocalModelBackend.Create("auto", ModelBackendType.LlamaCpp, "llama-server -m a.gguf", 2048, 60, user.Id));
            _db.LocalModelBackends.Add(LocalModelBackend.Create("manual", ModelBackendType.LlamaCpp, "llama-server --no-jinja -m b.gguf", 0, 0, user.Id, concurrent: true));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("laptop2", "fp", user.Id)), TestContext.Current.CancellationToken);
            deviceId = created.Value!.Id;
        }

        var result = await new GetModelRuntimeConfigHandler(HandlerSqlite.Factory(_connection), new ModelCatalog())
            .HandleAsync(new GetModelRuntimeConfigCommand(new GetModelRuntimeConfigRequest(deviceId)), TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        var models = result.Value!.Models;
        Assert.NotNull(models);
        Assert.Equal(2, models.Count);
        Assert.Equal("auto", models[0].Name);
        Assert.Equal("llama-server --jinja -m a.gguf --ctx-size 2048", models[0].LaunchCommand);
        Assert.Equal(2048, models[0].ContextSize);
        Assert.Equal(60, models[0].Ttl);
        Assert.False(models[0].Concurrent);
        Assert.Equal("manual", models[1].Name);
        Assert.Equal("llama-server --no-jinja -m b.gguf", models[1].LaunchCommand);
        Assert.Equal(0, models[1].ContextSize);
        Assert.True(models[1].Concurrent);
    }

    [Fact]
    public async Task ModelRuntimeConfig_LocalEngines_CarryEngineKey()
    {
        Guid deviceId;
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev3", "dev3@beacon.local", "hash");
            var org = Org.Create("Org3");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            _db.LocalModelBackends.Add(LocalModelBackend.Create("llama", ModelBackendType.LlamaCpp, "llama-server -m a.gguf", 2048, 0, user.Id));
            _db.LocalModelBackends.Add(LocalModelBackend.Create("rock", ModelBackendType.Basalt, "basalt serve --config b.json", 8192, 0, user.Id, concurrent: true));
            _db.LocalModelBackends.Add(LocalModelBackend.Create("strat", ModelBackendType.Strata, "strata launch --family qwen --model q2_0", 4096, 0, user.Id));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var created = await new CreateDeviceHandler(HandlerSqlite.Factory(_connection))
                .HandleAsync(new CreateDeviceCommand(new CreateDeviceRequest("laptop3", "fp", user.Id)), TestContext.Current.CancellationToken);
            deviceId = created.Value!.Id;
        }

        var result = await new GetModelRuntimeConfigHandler(HandlerSqlite.Factory(_connection), new ModelCatalog())
            .HandleAsync(new GetModelRuntimeConfigCommand(new GetModelRuntimeConfigRequest(deviceId)), TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Error);
        var models = result.Value!.Models;
        Assert.NotNull(models);
        Assert.Equal(3, models.Count);
        Assert.Equal("llama.cpp", models[0].Engine);
        Assert.Equal("basalt", models[1].Engine);
        Assert.Equal("strata", models[2].Engine);
        Assert.Equal("llama.cpp/llama", models[0].RuntimeKey);
        Assert.Equal("basalt/rock", models[1].RuntimeKey);
        Assert.Equal("strata/strat", models[2].RuntimeKey);
        // Basalt/Strata commands pass through untouched; the llama.cpp row keeps its normalization.
        Assert.Equal("llama-server --jinja -m a.gguf --ctx-size 2048", models[0].LaunchCommand);
        Assert.Equal("basalt serve --config b.json", models[1].LaunchCommand);
        Assert.Equal("strata launch --family qwen --model q2_0", models[2].LaunchCommand);
    }
}
