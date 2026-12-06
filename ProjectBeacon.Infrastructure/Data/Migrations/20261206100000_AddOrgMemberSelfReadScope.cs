using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <summary>
/// Allows a verified user-bound RLS context to read only their own OrgMember rows.
/// The pre-existing org-scoped policy remains the sole policy for membership writes.
/// </summary>
[DbContext(typeof(BeaconDbContext))]
[Migration("20261206100000_AddOrgMemberSelfReadScope")]
public sealed class AddOrgMemberSelfReadScope : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE POLICY org_members_self_read ON "OrgMembers"
                FOR SELECT
                USING (
                    NULLIF(current_setting('app.tenant_user_id', true), '') IS NOT NULL
                    AND "UserId"::text = NULLIF(current_setting('app.tenant_user_id', true), '')
                );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS org_members_self_read ON "OrgMembers";
            """);
    }
}
