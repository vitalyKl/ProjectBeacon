namespace ProjectBeacon.Application.Tests;

using Application.Persistence;
using Application.Audit;
using Application.Identity;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

internal static class HandlerSqlite
{
    public static CreateOrgHandler CreateOrgHandler(
        IBeaconDbFactory dbFactory,
        ITenantContext tenant,
        IAuditWriter? auditWriter = null,
        string environmentName = "Testing",
        bool inviteOnly = false) =>
        new(
            dbFactory,
            tenant,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AUTH_LOCAL_INVITE_ONLY"] = inviteOnly ? "true" : "false"
            }).Build(),
            new TestHostEnvironment(environmentName),
            auditWriter);

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "ProjectBeacon.Application.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    public static (SqliteConnection Connection, BeaconDbContext Db, IDisposable Unscoped) Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var db = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(connection).Options);
        var unscoped = TenantScope.EnterUnscoped();
        db.Database.EnsureCreated();
        return (connection, db, unscoped);
    }

    public static BeaconDbFactory Factory(SqliteConnection connection, ITenantContext? tenant = null)
        => new BeaconDbFactory(new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(connection).Options, tenant);
}
