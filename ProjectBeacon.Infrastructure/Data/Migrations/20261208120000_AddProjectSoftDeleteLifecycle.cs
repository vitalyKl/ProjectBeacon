using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261208120000_AddProjectSoftDeleteLifecycle")]
public sealed class AddProjectSoftDeleteLifecycle : Migration
{
    private static readonly string[] ProjectScopedTables =
    [
        "Tasks", "Labels", "LabelPaths", "Reports", "Milestones", "Constraints",
        "Decisions", "ApiTokens", "PipelineSessions", "ProjectRuntimes",
        "ProjectMembers", "ProjectInvites", "ReviewVerdicts", "Subtasks",
        "RoleBindings", "TaskPhases", "TaskSteps", "ChatSessions", "ChatParts",
        "EvalRuns", "ReviewRuns", "ContextSections", "ContextRevisions",
        "TaskAttachments", "TaskAttachmentContents", "TaskWorkspaceSections",
        "Releases", "ReleaseCandidateSnapshots", "ContentVersions"
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "DeletedAtUtc",
            table: "Projects",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "PurgeAtUtc",
            table: "Projects",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Projects_PurgeAtUtc",
            table: "Projects",
            column: "PurgeAtUtc",
            filter: "\"PurgeAtUtc\" IS NOT NULL");

        // A deleted Project remains physically retained during the recovery window,
        // but the ordinary tenant role must no longer see or mutate its parent row.
        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS tenant_org_isolation ON "Projects";
            CREATE POLICY tenant_org_isolation ON "Projects"
                FOR ALL
                USING (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR (
                        (
                            "OrgId"::text = NULLIF(current_setting('app.tenant_org_id', true), '')
                            OR "Id"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                        )
                        AND "DeletedAtUtc" IS NULL
                    )
                )
                WITH CHECK (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR (
                        (
                            "OrgId"::text = NULLIF(current_setting('app.tenant_org_id', true), '')
                            OR "Id"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                        )
                        AND "DeletedAtUtc" IS NULL
                    )
                );
            """);

        foreach (var table in ProjectScopedTables)
        {
            migrationBuilder.Sql($"""
                DROP POLICY IF EXISTS tenant_project_isolation ON "{table}";
                CREATE POLICY tenant_project_active_isolation ON "{table}"
                    FOR ALL
                    USING (
                        current_setting('app.tenant_unscoped', true) = 'true'
                        OR (
                            "ProjectId"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                            AND EXISTS (
                                SELECT 1
                                FROM "Projects" AS project
                                WHERE project."Id" = "ProjectId"
                                  AND project."DeletedAtUtc" IS NULL
                            )
                        )
                    )
                    WITH CHECK (
                        current_setting('app.tenant_unscoped', true) = 'true'
                        OR (
                            "ProjectId"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                            AND EXISTS (
                                SELECT 1
                                FROM "Projects" AS project
                                WHERE project."Id" = "ProjectId"
                                  AND project."DeletedAtUtc" IS NULL
                            )
                        )
                    );
                """);
        }

        ReplaceCustomProjectPolicy(migrationBuilder, "Proposals", "tenant_project_isolation_proposals");
        ReplaceCustomProjectPolicy(migrationBuilder, "LandingAttempts", "tenant_project_isolation_landing_attempts");
        ReplaceCustomProjectPolicy(migrationBuilder, "RemoteLandingProofs", "tenant_project_isolation_remote_landing_proofs");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        RestoreCustomProjectPolicy(migrationBuilder, "Proposals", "tenant_project_isolation_proposals");
        RestoreCustomProjectPolicy(migrationBuilder, "LandingAttempts", "tenant_project_isolation_landing_attempts");
        RestoreCustomProjectPolicy(migrationBuilder, "RemoteLandingProofs", "tenant_project_isolation_remote_landing_proofs");

        foreach (var table in ProjectScopedTables)
        {
            migrationBuilder.Sql($"""
                DROP POLICY IF EXISTS tenant_project_active_isolation ON "{table}";
                CREATE POLICY tenant_project_isolation ON "{table}"
                    USING (
                        current_setting('app.tenant_unscoped', true) = 'true'
                        OR "ProjectId"::text = current_setting('app.tenant_project_id', true)
                    );
                """);
        }

        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS tenant_org_isolation ON "Projects";
            CREATE POLICY tenant_org_isolation ON "Projects"
                USING (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR "OrgId"::text = current_setting('app.tenant_org_id', true)
                );
            """);

        migrationBuilder.DropIndex(name: "IX_Projects_PurgeAtUtc", table: "Projects");
        migrationBuilder.DropColumn(name: "PurgeAtUtc", table: "Projects");
        migrationBuilder.DropColumn(name: "DeletedAtUtc", table: "Projects");
    }

    private static void ReplaceCustomProjectPolicy(
        MigrationBuilder migrationBuilder,
        string table,
        string previousPolicyName)
    {
        migrationBuilder.Sql($"""
            DROP POLICY IF EXISTS {previousPolicyName} ON "{table}";
            CREATE POLICY tenant_project_active_isolation ON "{table}"
                FOR ALL
                USING (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR (
                        "ProjectId"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                        AND EXISTS (
                            SELECT 1 FROM "Projects" AS project
                            WHERE project."Id" = "ProjectId"
                              AND project."DeletedAtUtc" IS NULL
                        )
                    )
                )
                WITH CHECK (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR (
                        "ProjectId"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                        AND EXISTS (
                            SELECT 1 FROM "Projects" AS project
                            WHERE project."Id" = "ProjectId"
                              AND project."DeletedAtUtc" IS NULL
                        )
                    )
                );
            """);
    }

    private static void RestoreCustomProjectPolicy(
        MigrationBuilder migrationBuilder,
        string table,
        string policyName)
    {
        migrationBuilder.Sql($"""
            DROP POLICY IF EXISTS tenant_project_active_isolation ON "{table}";
            CREATE POLICY {policyName} ON "{table}"
                FOR ALL
                USING (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR "ProjectId"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                )
                WITH CHECK (
                    current_setting('app.tenant_unscoped', true) = 'true'
                    OR "ProjectId"::text = NULLIF(current_setting('app.tenant_project_id', true), '')
                );
            """);
    }
}
