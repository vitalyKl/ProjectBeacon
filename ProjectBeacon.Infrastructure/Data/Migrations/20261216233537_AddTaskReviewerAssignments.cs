using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class _20261216233537_AddTaskReviewerAssignments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "TaskReviewerAssignments",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                ReviewerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                AssignedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                AssignedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TaskReviewerAssignments", x => x.Id);
                table.ForeignKey(
                    name: "FK_TaskReviewerAssignments_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_TaskReviewerAssignments_Tasks_TaskId",
                    column: x => x.TaskId,
                    principalTable: "Tasks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_TaskReviewerAssignments_ProjectId",
            table: "TaskReviewerAssignments",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_TaskReviewerAssignments_TaskId_ReviewerUserId",
            table: "TaskReviewerAssignments",
            columns: new[] { "TaskId", "ReviewerUserId" },
            unique: true,
            filter: "\"RevokedAt\" IS NULL");

        // Project-scoped row level security, same policy shape as EnableRls: reviewer
        // assignments must never be listed or opened across Orgs or Projects at the database
        // level (notifications/readiness contract 2026-12-16 §10.8).
        migrationBuilder.Sql("ALTER TABLE \"TaskReviewerAssignments\" ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE \"TaskReviewerAssignments\" FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql(@"CREATE POLICY tenant_project_isolation ON ""TaskReviewerAssignments""
            USING (current_setting('app.tenant_unscoped', true) = 'true'
                   OR ""ProjectId""::text = current_setting('app.tenant_project_id', true));");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_project_isolation ON \"TaskReviewerAssignments\";");
        migrationBuilder.Sql("ALTER TABLE \"TaskReviewerAssignments\" NO FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE \"TaskReviewerAssignments\" DISABLE ROW LEVEL SECURITY;");

        migrationBuilder.DropTable(
            name: "TaskReviewerAssignments");
    }
}
