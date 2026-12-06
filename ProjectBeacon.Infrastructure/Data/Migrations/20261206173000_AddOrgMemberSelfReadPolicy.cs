using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261206173000_AddOrgMemberSelfReadPolicy")]
public sealed partial class AddOrgMemberSelfReadPolicy : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // This is an additional SELECT-only permissive policy. The existing
        // tenant_org_isolation FOR ALL policy remains the sole write policy.
        migrationBuilder.Sql("""
            CREATE POLICY tenant_org_membership_self_read ON "OrgMembers"
            FOR SELECT
            USING (
                NULLIF(current_setting('app.tenant_membership_user_id', true), '') IS NOT NULL
                AND "UserId"::text = NULLIF(current_setting('app.tenant_membership_user_id', true), '')
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS tenant_org_membership_self_read ON "OrgMembers";
            """);
    }
}
