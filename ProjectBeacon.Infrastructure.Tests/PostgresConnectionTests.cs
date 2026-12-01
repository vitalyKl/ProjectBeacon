namespace ProjectBeacon.Infrastructure.Tests;

using Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Npgsql;

public sealed class PostgresConnectionTests
{
    [Fact]
    public void Resolve_Development_UsesDistinctAppRoleFallback()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Development"),
            ("POSTGRES_PASSWORD", "migration-secret"),
            ("POSTGRES_APP_PASSWORD", null));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=localhost;Port=5432;Database=beacon;Username=beacon_app;"));

        var builder = new NpgsqlConnectionStringBuilder(PostgresConnection.Resolve(configuration));

        Assert.Equal("beacon_app", builder.Username);
        Assert.Equal("beacon_app", builder.Password);
    }

    [Fact]
    public void Resolve_UsesDedicatedAppPassword_NotMigrationPassword()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Production"),
            ("POSTGRES_PASSWORD", "superuser-secret"),
            ("POSTGRES_APP_PASSWORD", "runtime-secret"));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=postgres;Port=5432;Database=beacon;Username=beacon_app;"));

        var builder = new NpgsqlConnectionStringBuilder(PostgresConnection.Resolve(configuration));

        Assert.Equal("beacon_app", builder.Username);
        Assert.Equal("runtime-secret", builder.Password);
    }

    [Fact]
    public void Resolve_PreservesExplicitRuntimeRoleConnectionString()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Production"),
            ("POSTGRES_PASSWORD", "superuser-secret"),
            ("POSTGRES_APP_PASSWORD", null));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=postgres;Port=5432;Database=beacon;Username=beacon_runtime;Password=runtime-secret;"));

        var builder = new NpgsqlConnectionStringBuilder(PostgresConnection.Resolve(configuration));

        Assert.Equal("beacon_runtime", builder.Username);
        Assert.Equal("runtime-secret", builder.Password);
    }

    [Fact]
    public void Resolve_DoesNotUseMigrationPasswordAsAppPassword()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Production"),
            ("POSTGRES_PASSWORD", "superuser-secret"),
            ("POSTGRES_APP_PASSWORD", null));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=postgres;Port=5432;Database=beacon;Username=beacon_app;"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => PostgresConnection.Resolve(configuration));

        Assert.Contains("POSTGRES_APP_PASSWORD", exception.Message);
        Assert.DoesNotContain("superuser-secret", exception.Message);
    }

    [Fact]
    public void ResolveMigration_UsesMigrationPassword_NotPasswordFromDefault()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Production"),
            ("POSTGRES_PASSWORD", "superuser-secret"),
            ("POSTGRES_APP_PASSWORD", "runtime-secret"));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=postgres;Port=5432;Database=beacon;Username=beacon_app;Password=runtime-secret;"));

        var builder = new NpgsqlConnectionStringBuilder(PostgresConnection.ResolveMigration(configuration));

        Assert.Equal("beacon", builder.Username);
        Assert.Equal("superuser-secret", builder.Password);
    }

    [Fact]
    public void ResolveMigration_FailsWhenOnlyAppPasswordIsConfigured()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Production"),
            ("POSTGRES_PASSWORD", null),
            ("POSTGRES_APP_PASSWORD", "runtime-secret"));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=postgres;Port=5432;Database=beacon;Username=beacon_app;Password=runtime-secret;"));

        var exception = Assert.Throws<InvalidOperationException>(
            () => PostgresConnection.ResolveMigration(configuration));

        Assert.Contains("POSTGRES_PASSWORD", exception.Message);
        Assert.DoesNotContain("runtime-secret", exception.Message);
    }

    [Fact]
    public void ResolveMigration_UsesExplicitMigrationConnectionString()
    {
        using var env = SetEnvironment(
            ("ASPNETCORE_ENVIRONMENT", "Production"),
            ("POSTGRES_PASSWORD", null),
            ("POSTGRES_APP_PASSWORD", "runtime-secret"));

        var configuration = Configuration(
            ("ConnectionStrings:Default", "Host=postgres;Port=5432;Database=beacon;Username=beacon_app;Password=runtime-secret;"),
            ("ConnectionStrings:Migration", "Host=postgres;Port=5432;Database=beacon;Username=beacon;Password=migration-secret;"));

        var builder = new NpgsqlConnectionStringBuilder(PostgresConnection.ResolveMigration(configuration));

        Assert.Equal("beacon", builder.Username);
        Assert.Equal("migration-secret", builder.Password);
    }

    [Fact]
    public async Task EnsureAppRoleAsync_RejectsSharedPasswordBeforeConnecting()
    {
        const string app = "Host=localhost;Port=5432;Database=beacon;Username=beacon_app;Password=shared-secret";
        const string migration = "Host=localhost;Port=5432;Database=beacon;Username=beacon;Password=shared-secret";

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PostgresConnection.EnsureAppRoleAsync(app, migration));

        Assert.Contains("different passwords", exception.Message);
        Assert.DoesNotContain("shared-secret", exception.Message);
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.ToDictionary(entry => entry.Key, entry => entry.Value))
            .Build();

    private static IDisposable SetEnvironment(params (string Name, string? Value)[] updates) =>
        new EnvironmentVariableScope(updates);

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly Dictionary<string, string?> _previous;

        public EnvironmentVariableScope(IEnumerable<(string Name, string? Value)> updates)
        {
            var values = updates.ToArray();
            _previous = values.ToDictionary(
                update => update.Name,
                update => Environment.GetEnvironmentVariable(update.Name));
            foreach (var update in values)
                Environment.SetEnvironmentVariable(update.Name, update.Value);
        }

        public void Dispose()
        {
            foreach (var entry in _previous)
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }
    }
}
