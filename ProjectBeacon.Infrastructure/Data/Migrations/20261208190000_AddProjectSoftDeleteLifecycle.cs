using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261208190000_AddProjectSoftDeleteLifecycle")]
public sealed class AddProjectSoftDeleteLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "DeletedAt",
            table: "Projects",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "PurgeAfter",
            table: "Projects",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Projects_PurgeAfter",
            table: "Projects",
            column: "PurgeAfter",
            filter: "\"PurgeAfter\" IS NOT NULL");

        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS tenant_org_isolation ON "Projects";
            CREATE POLICY tenant_org_isolation ON "Projects"
                USING (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR (
                        "OrgId"::text = current_setting('app.tenant_org_id', true)
                        AND "DeletedAt" IS NULL
                    )
                )
                WITH CHECK (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR "OrgId"::text = current_setting('app.tenant_org_id', true)
                );

            DO $$
            DECLARE
                target_table text;
            BEGIN
                FOR target_table IN
                    SELECT tablename
                    FROM pg_policies
                    WHERE schemaname = current_schema()
                      AND policyname = 'tenant_project_isolation'
                      AND EXISTS (
                          SELECT 1
                          FROM information_schema.columns column_info
                          WHERE column_info.table_schema = pg_policies.schemaname
                            AND column_info.table_name = pg_policies.tablename
                            AND column_info.column_name = 'ProjectId'
                      )
                LOOP
                    EXECUTE format('DROP POLICY IF EXISTS tenant_project_isolation ON %I', target_table);
                    EXECUTE format(
                        'CREATE POLICY tenant_project_isolation ON %I
                         USING (
                             current_setting(''app.tenant_unscoped'', true) = ''true''
                             OR (
                                 "ProjectId"::text = current_setting(''app.tenant_project_id'', true)
                                 AND EXISTS (
                                     SELECT 1 FROM "Projects" p
                                     WHERE p."Id" = "ProjectId"
                                       AND p."DeletedAt" IS NULL
                                 )
                             )
                         )
                         WITH CHECK (
                             current_setting(''app.tenant_unscoped'', true) = ''true''
                             OR (
                                 "ProjectId"::text = current_setting(''app.tenant_project_id'', true)
                                 AND EXISTS (
                                     SELECT 1 FROM "Projects" p
                                     WHERE p."Id" = "ProjectId"
                                       AND p."DeletedAt" IS NULL
                                 )
                             )
                         )',
                        target_table);
                END LOOP;
            END $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$
            DECLARE
                target_table text;
            BEGIN
                FOR target_table IN
                    SELECT tablename
                    FROM pg_policies
                    WHERE schemaname = current_schema()
                      AND policyname = 'tenant_project_isolation'
                      AND EXISTS (
                          SELECT 1
                          FROM information_schema.columns column_info
                          WHERE column_info.table_schema = pg_policies.schemaname
                            AND column_info.table_name = pg_policies.tablename
                            AND column_info.column_name = 'ProjectId'
                      )
                LOOP
                    EXECUTE format('DROP POLICY IF EXISTS tenant_project_isolation ON %I', target_table);
                    EXECUTE format(
                        'CREATE POLICY tenant_project_isolation ON %I
                         USING (
                             current_setting(''app.tenant_unscoped'', true) = ''true''
                             OR "ProjectId"::text = current_setting(''app.tenant_project_id'', true)
                         )',
                        target_table);
                END LOOP;
            END $$;

            DROP POLICY IF EXISTS tenant_org_isolation ON "Projects";
            CREATE POLICY tenant_org_isolation ON "Projects"
                USING (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR "OrgId"::text = current_setting('app.tenant_org_id', true)
                );
            """);

        migrationBuilder.DropIndex(
            name: "IX_Projects_PurgeAfter",
            table: "Projects");

        migrationBuilder.DropColumn(name: "DeletedAt", table: "Projects");
        migrationBuilder.DropColumn(name: "PurgeAfter", table: "Projects");
    }
}
