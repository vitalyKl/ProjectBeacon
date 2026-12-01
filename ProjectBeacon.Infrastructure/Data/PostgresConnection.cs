namespace ProjectBeacon.Infrastructure.Data;

using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
/// <summary>
/// Resolves connection strings for the two Postgres roles. Production supplies its runtime
/// role through ConnectionStrings:Default (the deployment uses beacon_runtime); local fallback
/// uses beacon_app. The runtime role is non-superuser and RLS-bound; migration role (beacon) is a superuser that
/// applies EF migrations and bootstraps the runtime role. Also hosts the fail-closed role guard:
/// hosts refuse to serve in Production when the application role bypasses RLS or cannot be verified.
/// </summary>
public static class PostgresConnection
{
    public const string SuperuserName = "beacon";
    public const string AppRoleName = "beacon_app";
    public const string PostgresProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private static readonly Regex RoleNamePattern = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public static string Resolve(IConfiguration configuration)
    {
        var fromConfig = configuration.GetConnectionString("Default");
        var appPassword = ResolveAppPassword(configuration);

        if (!string.IsNullOrWhiteSpace(fromConfig))
        {
            var builder = new NpgsqlConnectionStringBuilder(fromConfig);
            if (string.IsNullOrWhiteSpace(builder.Password) && !string.IsNullOrWhiteSpace(appPassword))
                builder.Password = appPassword;
            if (!string.IsNullOrWhiteSpace(builder.Password))
                return builder.ConnectionString;
        }

        if (!string.IsNullOrWhiteSpace(appPassword))
        {
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = "localhost",
                Port = 5432,
                Database = "beacon",
                Username = AppRoleName,
                Password = appPassword
            };
            return builder.ConnectionString;
        }

        throw new InvalidOperationException(
            "Set ConnectionStrings:Default with an app-role password or POSTGRES_APP_PASSWORD. " +
            "POSTGRES_PASSWORD is reserved for the migration role.");
    }

    public static string ResolveMigration(IConfiguration configuration)
    {
        var fromMigration = configuration.GetConnectionString("Migration");
        var fromDefault = configuration.GetConnectionString("Default");
        var migrationPassword = ResolveMigrationPassword(configuration);

        NpgsqlConnectionStringBuilder builder;
        if (!string.IsNullOrWhiteSpace(fromMigration))
        {
            builder = new NpgsqlConnectionStringBuilder(fromMigration);
            if (string.IsNullOrWhiteSpace(builder.Password)
                && !string.IsNullOrWhiteSpace(migrationPassword))
                builder.Password = migrationPassword;
        }
        else if (!string.IsNullOrWhiteSpace(fromDefault))
        {
            // Reuse only the server/database settings. Never carry the runtime-role
            // password across when switching to the migration/superuser login.
            builder = new NpgsqlConnectionStringBuilder(fromDefault)
            {
                Username = SuperuserName,
                Password = migrationPassword ?? string.Empty
            };
        }
        else if (!string.IsNullOrWhiteSpace(migrationPassword))
        {
            builder = new NpgsqlConnectionStringBuilder
            {
                Host = "localhost",
                Port = 5432,
                Database = "beacon",
                Username = SuperuserName,
                Password = migrationPassword
            };
        }
        else
        {
            throw new InvalidOperationException(
                "Set ConnectionStrings:Migration with a password, or set POSTGRES_PASSWORD. " +
                "The app-role password is not a migration credential.");
        }

        return RequirePassword(builder.ConnectionString);
    }

    /// <summary>
    /// Resolves the migration connection string from the process environment only.
    /// Used by the design-time factory where no IConfiguration is available.
    /// </summary>
    public static string ResolveMigrationFromEnvironment()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        return ResolveMigration(configuration);
    }

    /// <summary>
    /// Derives a runtime role connection string from a superuser one: same server and database,
    /// runtime role login.
    /// </summary>
    public static string DeriveAppConnectionString(
        string migrationConnectionString,
        string? appPassword = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(migrationConnectionString)
        {
            Username = AppRoleName
        };
        if (appPassword is not null)
            builder.Password = appPassword;
        return builder.ConnectionString;
    }

    /// <summary>
    /// Idempotently creates the runtime role and grants it schema, table, and sequence privileges
    /// in the database the migration connection points at. Skipped when both roles are the same login.
    /// </summary>
    public static async Task EnsureAppRoleAsync(IConfiguration configuration)
    {
        await EnsureAppRoleAsync(Resolve(configuration), ResolveMigration(configuration));
    }

    public static async Task EnsureAppRoleAsync(string appConnectionString, string migrationConnectionString, ILogger? logger = null)
    {
        var app = new NpgsqlConnectionStringBuilder(appConnectionString);
        var migration = new NpgsqlConnectionStringBuilder(migrationConnectionString);

        if (string.Equals(app.Username, migration.Username, StringComparison.OrdinalIgnoreCase))
        {
            logger?.LogInformation(
                "Application and migration connections use the same login '{Username}'; role bootstrap skipped. The startup role guard verifies privileges.",
                app.Username);
            return;
        }

        var role = app.Username ?? AppRoleName;
        var password = app.Password ?? string.Empty;
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(migration.Password))
            throw new InvalidOperationException(
                "Both the application and migration roles require explicit passwords.");
        if (string.Equals(password, migration.Password, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The application and migration roles must use different passwords. " +
                "Set POSTGRES_APP_PASSWORD independently from POSTGRES_PASSWORD.");

        await using var connection = new NpgsqlConnection(migrationConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = BuildAppRoleBootstrap(role, password);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Reads the actual connected role's flags from pg_roles via current_user. Fail-closed:
    /// a connection error, a query failure, or a missing role record all report
    /// Verified=false with a diagnostic that never contains connection details.
    /// </summary>
    public static async Task<AppRoleStatus> GetAppRoleStatusAsync(string appConnectionString)
    {
        NpgsqlConnection connection;
        try
        {
            connection = new NpgsqlConnection(appConnectionString);
            await connection.OpenAsync();
        }
        catch (Exception)
        {
            return new AppRoleStatus(false, string.Empty, false, false,
                "could not open a connection to verify the database role");
        }

        await using (connection)
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT current_user, r.rolsuper, r.rolbypassrls" +
                    " FROM pg_roles r WHERE r.rolname = current_user";
                using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return new AppRoleStatus(false, string.Empty, false, false,
                        "no pg_roles record for the connected role");
                return new AppRoleStatus(
                    true,
                    reader.GetString(0),
                    reader.GetBoolean(1),
                    reader.GetBoolean(2),
                    null);
            }
            catch (Exception)
            {
                return new AppRoleStatus(false, string.Empty, false, false,
                    "could not query pg_roles for the connected role");
            }
        }
    }

    /// <summary>
    /// Unsafe means the role bypasses RLS (SUPERUSER, BYPASSRLS) or could not be verified.
    /// </summary>
    public static bool IsUnsafe(AppRoleStatus status) =>
        !status.Verified || status.Superuser || status.BypassRls;

    /// <summary>
    /// Safe diagnostic text for logging/abort: role name and flags only, never connection details.
    /// </summary>
    public static string DescribeAppRoleStatus(AppRoleStatus status)
    {
        if (!status.Verified)
            return $"The application database role could not be verified ({status.FailureReason}). " +
                   "Refusing to run without row-level security guarantees.";
        var flags = new List<string>();
        if (status.Superuser) flags.Add("SUPERUSER");
        if (status.BypassRls) flags.Add("BYPASSRLS");
        return $"The application database role '{status.RoleName}' has {string.Join(" and ", flags)} " +
               "privileges, which bypass row-level security. Point the application connection " +
               "(ConnectionStrings:Default) at a dedicated NOSUPERUSER NOBYPASSRLS runtime role.";
    }

    /// <summary>
    /// Host startup guard: throws in Production when the role is unsafe; logs a warning otherwise.
    /// </summary>
    public static async Task EnforceAppRoleAsync(string appConnectionString, bool production, ILogger? logger = null)
    {
        var status = await GetAppRoleStatusAsync(appConnectionString);
        if (!IsUnsafe(status))
            return;
        var message = DescribeAppRoleStatus(status);
        if (production)
            throw new InvalidOperationException(message);
        logger?.LogWarning("{Message}", message);
    }

    /// <summary>
    /// True when the host's BeaconDbContext is configured for Postgres. Integration test hosts
    /// replace the provider with an in-memory SQLite database, where there is no RLS boundary
    /// to verify.
    /// </summary>
    public static bool IsPostgresBacked(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        return string.Equals(db.Database.ProviderName, PostgresProviderName, StringComparison.Ordinal);
    }

    private static string BuildAppRoleBootstrap(string role, string password)
    {
        var quoted = QuoteIdentifier(role);
        var sqlPassword = password.Replace("'", "''");

        return $"""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}') THEN
                    CREATE ROLE {quoted} LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
                END IF;
            END
            $$;
            ALTER ROLE {quoted} WITH LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD '{sqlPassword}';
            GRANT USAGE ON SCHEMA public TO {quoted};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {quoted};
            GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO {quoted};
            ALTER DEFAULT PRIVILEGES FOR ROLE CURRENT_USER IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {quoted};
            ALTER DEFAULT PRIVILEGES FOR ROLE CURRENT_USER IN SCHEMA public GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO {quoted};
            """;
    }

    private static string QuoteIdentifier(string name)
    {
        if (!RoleNamePattern.IsMatch(name))
            throw new InvalidOperationException($"Unsafe Postgres role name: {name}");
        return "\"" + name + "\"";
    }

    private static string? ResolveAppPassword(IConfiguration configuration)
    {
        var password = FirstNonEmpty(
            Environment.GetEnvironmentVariable("POSTGRES_APP_PASSWORD"),
            configuration["POSTGRES_APP_PASSWORD"]);

        return !string.IsNullOrWhiteSpace(password)
            ? password
            : IsDevelopment() ? "beacon_app" : null;
    }

    private static string? ResolveMigrationPassword(IConfiguration configuration)
    {
        var password = FirstNonEmpty(
            Environment.GetEnvironmentVariable("POSTGRES_PASSWORD"),
            configuration["POSTGRES_PASSWORD"]);

        return !string.IsNullOrWhiteSpace(password)
            ? password
            : IsDevelopment() ? "beacon" : null;
    }

    private static string RequirePassword(string connectionString)
    {
        var password = new NpgsqlConnectionStringBuilder(connectionString).Password;
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException(
                "The migration connection string has no password and POSTGRES_PASSWORD is not set.");
        return connectionString;
    }

    private static bool IsDevelopment()
    {
        var env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                  ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        return string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static bool HasPassword(string connectionString)
    {
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("Password=", StringComparison.OrdinalIgnoreCase) &&
                part.Length > "Password=".Length)
                return true;
        }

        return false;
    }
}
