using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace ProjectBeacon.Infrastructure.Data;

/// <summary>
/// Copies the bound tenant into Postgres RLS GUCs on every opened connection.
/// The user GUC is a narrow OrgMembers self-read scope; it is not a general tenant.
/// </summary>
public sealed class TenantRlsConnectionInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is NpgsqlConnection)
            Apply(connection, eventData.Context as BeaconDbContext);
    }

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (connection is NpgsqlConnection)
            Apply(connection, eventData.Context as BeaconDbContext);
        return Task.CompletedTask;
    }

    private static void Apply(DbConnection connection, BeaconDbContext? context)
    {
        var unscoped = TenantScope.IsUnscoped;
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT set_config('app.tenant_project_id', @project, false), " +
            "set_config('app.tenant_org_id', @org, false), " +
            "set_config('app.tenant_user_id', @user, false), " +
            "set_config('app.tenant_unscoped', @unscoped, false)";

        var project = command.CreateParameter();
        project.ParameterName = "project";
        project.Value = unscoped ? "" : context?.FilterProjectId?.ToString() ?? TenantScope.CurrentProjectId?.ToString() ?? "";
        command.Parameters.Add(project);

        var org = command.CreateParameter();
        org.ParameterName = "org";
        org.Value = unscoped ? "" : context?.FilterOrgId?.ToString() ?? TenantScope.CurrentOrgId?.ToString() ?? "";
        command.Parameters.Add(org);

        var user = command.CreateParameter();
        user.ParameterName = "user";
        user.Value = unscoped ? "" : context?.FilterUserId?.ToString() ?? "";
        command.Parameters.Add(user);

        var unscopedParameter = command.CreateParameter();
        unscopedParameter.ParameterName = "unscoped";
        unscopedParameter.Value = unscoped ? "true" : "false";
        command.Parameters.Add(unscopedParameter);

        command.ExecuteNonQuery();
    }
}
