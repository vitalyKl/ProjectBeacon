using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261201090000_AllowControlPlaneHeartbeatServiceName")]
public sealed class AllowControlPlaneHeartbeatServiceName : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE "PlatformServiceHeartbeats"
                DROP CONSTRAINT "CK_PlatformServiceHeartbeats_ServiceName";

            ALTER TABLE "PlatformServiceHeartbeats"
                ADD CONSTRAINT "CK_PlatformServiceHeartbeats_ServiceName"
                CHECK ("ServiceName" IN ('Web', 'Api', 'Worker', 'ControlPlane'));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE FROM "PlatformServiceHeartbeats"
            WHERE "ServiceName" = 'ControlPlane';

            ALTER TABLE "PlatformServiceHeartbeats"
                DROP CONSTRAINT "CK_PlatformServiceHeartbeats_ServiceName";

            ALTER TABLE "PlatformServiceHeartbeats"
                ADD CONSTRAINT "CK_PlatformServiceHeartbeats_ServiceName"
                CHECK ("ServiceName" IN ('Web', 'Api', 'Worker'));
            """);
    }
}
