namespace ProjectBeacon.API.Tests;

using Application;
using Application.Authorization;
using Application.Auth;
using Application.Devices;
using Application.Persistence;
using Application.Projects;
using Application.Tasks;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

/// <summary>
/// The production Npgsql options register EnableRetryOnFailure (AddInfrastructure), whose
/// retrying execution strategy does not support user-initiated transactions unless the whole
/// transaction is wrapped in an execution strategy (the ClaimTaskHandler pattern). These tests
/// run the two transaction paths — finish-work and SaveWorkstation — through handlers resolved
/// from real DI with those real options, so a missing strategy wrapper fails instead of being
/// silently bypassed.
/// </summary>
[Collection("postgres-serial")]
public sealed class ExecutionStrategyPostgresTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public ExecutionStrategyPostgresTests(PostgresFixture postgres) => _postgres = postgres;

    private static ActorContext WorkActor(Guid userId) => new(
        ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(_postgres.AppConnectionString);
        services.AddApplicationHandlers();
        return services.BuildServiceProvider();
    }

    private static async Task<BeaconDbContext> NewAdminAsync(PostgresFixture postgres)
    {
        var admin = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .Options);
        await admin.Database.OpenConnectionAsync();
        return admin;
    }

    // finish-work opens a short transaction (state write + "Work finished" comment commit
    // together). Under the retry-enabled production options that path must complete instead of
    // throwing "does not support user-initiated transactions".
    [Fact]
    public async Task FinishWork_TransactionPath_Succeeds_UnderRetryOptions()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid userId, projectId, orgId, taskId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var user = User.Create($"es-user-{suffix}", $"es-{suffix}@example.test", "hash");
                admin.Users.Add(user);
                var org = Org.Create($"ES Org {suffix}");
                admin.Orgs.Add(org);
                var project = Project.Create($"ES Proj {suffix}", null, org.Id);
                admin.Projects.Add(project);
                var task = TaskItem.Create("ES finish task", project.Id, TaskPriority.Medium, TaskType.Task);
                admin.Tasks.Add(task);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                admin.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                userId = user.Id;
                orgId = org.Id;
                projectId = project.Id;
                taskId = task.Id;
            }
        }

        using var provider = BuildProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>()
            .Assign(projectId, orgId, unscoped: false);
        var handler = scope.ServiceProvider.GetRequiredService<FinishWorkHandler>();

        var result = await handler.HandleAsync(
            new FinishWorkCommand(new FinishWorkRequest(taskId.ToString(), "skipped", "verification output"), WorkActor(userId)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            Assert.True(await verify.TaskComments.IgnoreQueryFilters()
                .AnyAsync(c => c.TaskId == taskId && c.Content.StartsWith("Work finished: skipped"),
                    TestContext.Current.CancellationToken));
        }
    }

    // SaveWorkstation commits the guarded revision UPDATE and the command INSERT in one
    // transaction. Under the retry-enabled production options that path must complete.
    [Fact]
    public async Task EnqueueCommand_SaveWorkstation_TransactionPath_Succeeds_UnderRetryOptions()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid userId, deviceId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var user = User.Create($"es-dev-user-{suffix}", $"es-dev-{suffix}@example.test", "hash");
                admin.Users.Add(user);
                var device = DaemonDevice.Create($"es-device-{suffix}", user.Id, $"fp-{suffix}",
                    OpaqueToken.Hash($"device-token-{suffix}"), "bcd_es");
                device.Heartbeat();
                admin.DaemonDevices.Add(device);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                userId = user.Id;
                deviceId = device.Id;
            }
        }

        using var provider = BuildProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<EnqueueCommandHandler>();

        var result = await handler.HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, userId, WorkstationCommandKind.SaveWorkstation,
                "{\"revision\":0,\"theme\":\"dark\"}", null)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            var stored = await verify.DaemonDevices.IgnoreQueryFilters()
                .FirstAsync(d => d.Id == deviceId, TestContext.Current.CancellationToken);
            Assert.Equal(1, stored.DesiredRevision);
            Assert.Contains("\"dark\"", stored.DesiredWorkstationJson);
        }
    }

    // A transient save failure must be retried by the production strategy on the same
    // context. The handler detaches the failed attempt's tracked command before re-entering
    // the lambda, so exactly one command row lands.
    [Fact]
    public async Task EnqueueCommand_SaveWorkstation_TransientSaveFailure_Retries_WithoutDuplicateCommand()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid userId, deviceId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var user = User.Create($"es-flaky-user-{suffix}", $"es-flaky-{suffix}@example.test", "hash");
                admin.Users.Add(user);
                var device = DaemonDevice.Create($"es-flaky-device-{suffix}", user.Id, $"fp-flaky-{suffix}",
                    OpaqueToken.Hash($"device-token-{suffix}"), "bcd_es");
                device.Heartbeat();
                admin.DaemonDevices.Add(device);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                userId = user.Id;
                deviceId = device.Id;
            }
        }

        using var provider = BuildProviderWithTransientFirstSave();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<EnqueueCommandHandler>();

        var result = await handler.HandleAsync(
            new EnqueueCommandCommand(new EnqueueCommandRequest(
                deviceId, userId, WorkstationCommandKind.SaveWorkstation,
                "{\"revision\":0,\"theme\":\"dark\"}", null)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            var stored = await verify.DaemonDevices.IgnoreQueryFilters()
                .FirstAsync(d => d.Id == deviceId, TestContext.Current.CancellationToken);
            Assert.Equal(1, stored.DesiredRevision);
            // The retried save must not land a second command row for the same save.
            Assert.Equal(1, await verify.WorkstationCommands.IgnoreQueryFilters()
                .CountAsync(c => c.DeviceId == deviceId, TestContext.Current.CancellationToken));
        }
    }

    // A transient save failure on the "Work finished" comment insert must be retried
    // without duplicating the comment: the handler detaches the failed attempt's tracked
    // comment and re-reads the task before re-entering the lambda.
    [Fact]
    public async Task FinishWork_TransientSaveFailure_Retries_WithoutDuplicateComment()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid userId, projectId, orgId, taskId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var user = User.Create($"es-flaky-user-{suffix}", $"es-flaky-{suffix}@example.test", "hash");
                admin.Users.Add(user);
                var org = Org.Create($"ES Flaky Org {suffix}");
                admin.Orgs.Add(org);
                var project = Project.Create($"ES Flaky Proj {suffix}", null, org.Id);
                admin.Projects.Add(project);
                var task = TaskItem.Create("ES flaky finish task", project.Id, TaskPriority.Medium, TaskType.Task);
                admin.Tasks.Add(task);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                admin.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                userId = user.Id;
                orgId = org.Id;
                projectId = project.Id;
                taskId = task.Id;
            }
        }

        using var provider = BuildProviderWithTransientFirstSave();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>()
            .Assign(projectId, orgId, unscoped: false);
        var handler = scope.ServiceProvider.GetRequiredService<FinishWorkHandler>();

        var result = await handler.HandleAsync(
            new FinishWorkCommand(new FinishWorkRequest(taskId.ToString(), "skipped", "verification output"), WorkActor(userId)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(1, await verify.TaskComments.IgnoreQueryFilters()
                .CountAsync(c => c.TaskId == taskId, TestContext.Current.CancellationToken));
            var current = await verify.Tasks.IgnoreQueryFilters()
                .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
            Assert.Equal(1, current.Description!.Split("\n\n").Count(p => p == "Note: verification output"));
        }
    }

    // CreateProject opens an entitlement-capacity transaction with the organization
    // advisory lock under the production Npgsql options. That transaction must run
    // inside the execution strategy; otherwise project creation on PostgreSQL fails
    // with "does not support user-initiated transactions" (found by the 2026-12-17
    // operations drill on the Web project-creation wizard).
    [Fact]
    public async Task CreateProject_CapacityTransactionPath_Succeeds_UnderRetryOptions()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid userId, orgId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var user = User.Create($"es-proj-user-{suffix}", $"es-proj-{suffix}@example.test", "hash");
                admin.Users.Add(user);
                var org = Org.Create($"ES Proj Org {suffix}");
                admin.Orgs.Add(org);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                admin.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                userId = user.Id;
                orgId = org.Id;
            }
        }

        using var provider = BuildProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>()
            .Assign(null, orgId, unscoped: false);
        await PrepareEntitlementTableAndGrantAsync(_postgres, orgId);
        var handler = scope.ServiceProvider.GetRequiredService<CreateProjectHandler>();

        var result = await handler.HandleAsync(
            new CreateProjectCommand(
                new CreateProjectRequest($"ES Drill Proj {suffix}", null, orgId),
                WorkActor(userId)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.Value);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            Assert.True(await verify.Projects.IgnoreQueryFilters()
                .AnyAsync(p => p.Id == result.Value!.Id && p.OrgId == orgId,
                    TestContext.Current.CancellationToken));
        }
    }

    // A transient save failure before the commit must not duplicate the project: the
    // production retry options re-enter the delegate, and the fresh per-attempt capacity
    // and write contexts plus the rolled-back first attempt leave exactly one project row.
    // Note: the injected failure lands before anything reaches the server, so this test
    // verifies the pre-commit retry path; the savedProject at-most-once guard covers the
    // post-save-commit window and stays inspection-verified (journal, 2026-12-17) until a
    // DB-level idempotency key can exercise it from a test.
    [Fact]
    public async Task CreateProject_TransientSaveFailureBeforeCommit_Retries_WithoutDuplicateProject()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid userId, orgId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var user = User.Create($"es-retry-user-{suffix}", $"es-retry-{suffix}@example.test", "hash");
                admin.Users.Add(user);
                var org = Org.Create($"ES Retry Org {suffix}");
                admin.Orgs.Add(org);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                admin.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                userId = user.Id;
                orgId = org.Id;
            }
        }

        await PrepareEntitlementTableAndGrantAsync(_postgres, orgId);

        using var provider = BuildProviderWithTransientFirstSave();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>()
            .Assign(null, orgId, unscoped: false);
        var handler = scope.ServiceProvider.GetRequiredService<CreateProjectHandler>();

        var result = await handler.HandleAsync(
            new CreateProjectCommand(
                new CreateProjectRequest($"ES Retry Proj {suffix}", null, orgId),
                WorkActor(userId)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            var rows = await verify.Projects.IgnoreQueryFilters()
                .Where(p => p.OrgId == orgId)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Single(rows);
            Assert.Equal(result.Value!.Id, rows[0].Id);
        }
    }

    // RemoveProjectMember commits the membership delete and the runtime-access revocation
    // in one transaction under the production Npgsql options. That transaction must run
    // inside the execution strategy; otherwise revocation on PostgreSQL fails with
    // "does not support user-initiated transactions" (found by the P1.5 tenant-rebind E2E).
    [Fact]
    public async Task RemoveProjectMember_TransactionPath_Succeeds_UnderRetryOptions()
    {
        _postgres.RequirePostgres();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid actorId, targetId, projectId, orgId;
        await using (var admin = await NewAdminAsync(_postgres))
        {
            using (TenantScope.EnterUnscoped())
            {
                var actor = User.Create($"es-rm-actor-{suffix}", $"es-rm-actor-{suffix}@example.test", "hash");
                var target = User.Create($"es-rm-target-{suffix}", $"es-rm-target-{suffix}@example.test", "hash");
                admin.Users.Add(actor);
                admin.Users.Add(target);
                var org = Org.Create($"ES Rm Org {suffix}");
                admin.Orgs.Add(org);
                var project = Project.Create($"ES Rm Proj {suffix}", null, org.Id);
                admin.Projects.Add(project);
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                admin.ProjectMembers.Add(ProjectMember.Create(project.Id, actor.Id, MemberRole.Owner));
                admin.ProjectMembers.Add(ProjectMember.Create(project.Id, target.Id, MemberRole.Member));
                await admin.SaveChangesAsync(TestContext.Current.CancellationToken);
                actorId = actor.Id;
                targetId = target.Id;
                projectId = project.Id;
                orgId = org.Id;
            }
        }

        using var provider = BuildProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>()
            .Assign(projectId, orgId, unscoped: false);
        var handler = scope.ServiceProvider.GetRequiredService<RemoveProjectMemberHandler>();

        var result = await handler.HandleAsync(
            new RemoveProjectMemberCommand(
                new RemoveProjectMemberRequest(projectId, targetId),
                WorkActor(actorId)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);

        await using var verify = await NewAdminAsync(_postgres);
        using (TenantScope.EnterUnscoped())
        {
            Assert.False(await verify.ProjectMembers.IgnoreQueryFilters()
                .AnyAsync(m => m.ProjectId == projectId && m.UserId == targetId,
                    TestContext.Current.CancellationToken));
            Assert.True(await verify.ProjectMembers.IgnoreQueryFilters()
                .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId,
                    TestContext.Current.CancellationToken));
        }
    }

    // The fixture schema comes from EnsureCreated (model-only). OrganizationEntitlements
    // is unmapped in the model and exists only via migration, so this creates it with the
    // migration's DDL (RLS omitted: the fixture schema carries no policies at all), grants
    // it to the runtime role, and seeds one active core grant — project creation requires
    // an effective entitlement (EvaluateAsync reports entitlement_missing otherwise).
    private static async Task PrepareEntitlementTableAndGrantAsync(PostgresFixture postgres, Guid orgId)
    {
        var appRole = new NpgsqlConnectionStringBuilder(postgres.AppConnectionString).Username;
        await using var db = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .Options);
        await db.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var ddl = new NpgsqlCommand
        {
            Connection = connection,
            CommandText = """
            CREATE TABLE IF NOT EXISTS "OrganizationEntitlements" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "OrgId" uuid NOT NULL,
                "Source" smallint NOT NULL,
                "Status" smallint NOT NULL,
                "StartsAtUtc" timestamp with time zone NOT NULL,
                "EndsAtUtc" timestamp with time zone NULL,
                "LimitsJson" jsonb NOT NULL DEFAULT '{}'::jsonb,
                "FeaturesJson" jsonb NOT NULL DEFAULT '[]'::jsonb,
                "SourceReference" character varying(200) NULL,
                "GrantedByUserId" uuid NULL,
                "Reason" character varying(500) NOT NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL,
                "UpdatedAtUtc" timestamp with time zone NOT NULL,
                CONSTRAINT "FK_OrganizationEntitlements_Orgs_OrgId"
                    FOREIGN KEY ("OrgId") REFERENCES "Orgs" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_OrganizationEntitlements_Users_GrantedByUserId"
                    FOREIGN KEY ("GrantedByUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL,
                CONSTRAINT "CK_OrganizationEntitlements_Status" CHECK ("Status" BETWEEN 0 AND 4),
                CONSTRAINT "CK_OrganizationEntitlements_Source" CHECK ("Source" BETWEEN 0 AND 3),
                CONSTRAINT "CK_OrganizationEntitlements_Window"
                    CHECK ("EndsAtUtc" IS NULL OR "EndsAtUtc" > "StartsAtUtc")
            );
            CREATE INDEX IF NOT EXISTS "IX_OrganizationEntitlements_OrgId_CreatedAtUtc"
                ON "OrganizationEntitlements" ("OrgId", "CreatedAtUtc" DESC);
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_OrganizationEntitlements_OneCurrentGrantPerOrg"
                ON "OrganizationEntitlements" ("OrgId") WHERE "Status" IN (0, 1);
            CREATE INDEX IF NOT EXISTS "IX_OrganizationEntitlements_Source_Status"
                ON "OrganizationEntitlements" ("Source", "Status");
            GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE "OrganizationEntitlements" TO @app_role;
            """.Replace("@app_role", appRole)
        };
        await ddl.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        await using var insert = new NpgsqlCommand
        {
            Connection = connection,
            CommandText = """
            INSERT INTO "OrganizationEntitlements"
                ("Id", "OrgId", "Source", "Status", "StartsAtUtc", "EndsAtUtc",
                 "LimitsJson", "FeaturesJson", "SourceReference", "GrantedByUserId",
                 "Reason", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES
                (@id, @org_id, 0, 1, @now, NULL, '{}'::jsonb, '["core"]'::jsonb,
                 NULL, NULL, 'execution_strategy_test', @now, @now);
            """
        };
        var now = DateTimeOffset.UtcNow;
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("org_id", orgId);
        insert.Parameters.AddWithValue("now", now);
        await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private ServiceProvider BuildProviderWithTransientFirstSave()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(_postgres.AppConnectionString);
        services.AddApplicationHandlers();
        services.AddScoped<IBeaconDbFactory>(sp => new TransientFirstSaveFactory(
            sp.GetRequiredService<DbContextOptions<BeaconDbContext>>(),
            sp.GetRequiredService<ITenantContext>()));
        return services.BuildServiceProvider();
    }

    // First SaveChangesAsync on each context throws a TimeoutException, which the
    // production Npgsql retrying strategy (EnableRetryOnFailure) classifies as transient
    // and retries on the same context — the state a real transient write failure leaves
    // behind for the retry.
    private sealed class TransientFirstSaveFactory : IBeaconDbFactory
    {
        private readonly DbContextOptions<BeaconDbContext> _options;
        private readonly ITenantContext _tenant;
        private bool _failNextSave = true;

        public TransientFirstSaveFactory(DbContextOptions<BeaconDbContext> options, ITenantContext tenant)
        {
            _options = options;
            _tenant = tenant;
        }

        public IBeaconDb CreateDbContext() => Create(_tenant);

        public IBeaconDb CreateDbContext(ITenantContext tenant) => Create(tenant);

        private IBeaconDb Create(ITenantContext tenant)
        {
            var db = new TransientFirstSaveContext(_options, tenant, TakeFailNextSave);
            // Mirror BeaconDbFactory.ReconcileTenantRls: apply the tenant GUCs only when
            // the bound tenant differs from the AsyncLocal scope the interceptor saw.
            if (!TenantScope.IsUnscoped
                && (tenant.Unscoped
                    || tenant.ProjectId != TenantScope.CurrentProjectId
                    || tenant.OrgId != TenantScope.CurrentOrgId))
            {
                TenantRlsSession.Apply(db, tenant.ProjectId, tenant.OrgId, tenant.Unscoped);
            }
            return db;
        }

        // The flag lives on the factory, not on the context: handlers that open a fresh
        // write context per strategy attempt (CreateProject) would otherwise fail every
        // attempt instead of exactly the first save.
        private bool TakeFailNextSave()
        {
            if (!_failNextSave)
                return false;
            _failNextSave = false;
            return true;
        }
    }

    private sealed class TransientFirstSaveContext : BeaconDbContext
    {
        private readonly Func<bool> _takeFailNextSave;

        public TransientFirstSaveContext(
            DbContextOptions<BeaconDbContext> options,
            ITenantContext tenant,
            Func<bool> takeFailNextSave)
            : base(options, tenant)
        {
            _takeFailNextSave = takeFailNextSave;
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (_takeFailNextSave())
            {
                // Nothing reached the server, but the added entities stay in the change
                // tracker — the exact state a real transient failure leaves for the retry.
                return Task.FromException<int>(new TimeoutException("simulated transient save failure"));
            }
            return base.SaveChangesAsync(cancellationToken);
        }
    }
}
