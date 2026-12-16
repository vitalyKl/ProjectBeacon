using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class _20261216153613_AddCustomerAttentionItems : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CustomerAttentionItems",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceKind = table.Column<string>(type: "text", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                EventKind = table.Column<string>(type: "text", nullable: false),
                SourceRevision = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                RecipientUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                DismissedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                HiddenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CustomerAttentionItems", x => x.Id);
                table.ForeignKey(
                    name: "FK_CustomerAttentionItems_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CustomerAttentionItems_HiddenAt_DismissedAt",
            table: "CustomerAttentionItems",
            columns: new[] { "HiddenAt", "DismissedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_CustomerAttentionItems_ProjectId",
            table: "CustomerAttentionItems",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_CustomerAttentionItems_RecipientUserId_ProjectId_CreatedAt_~",
            table: "CustomerAttentionItems",
            columns: new[] { "RecipientUserId", "ProjectId", "CreatedAt", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_CustomerAttentionItems_SourceKind_SourceId_EventKind_Source~",
            table: "CustomerAttentionItems",
            columns: new[] { "SourceKind", "SourceId", "EventKind", "SourceRevision", "RecipientUserId" },
            unique: true);

        // Project-scoped row level security, same policy shape as EnableRls: the attention
        // feed must never be listed or opened across Orgs or Projects at the database level.
        migrationBuilder.Sql("ALTER TABLE \"CustomerAttentionItems\" ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE \"CustomerAttentionItems\" FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql(@"CREATE POLICY tenant_project_isolation ON ""CustomerAttentionItems""
            USING (current_setting('app.tenant_unscoped', true) = 'true'
                   OR ""ProjectId""::text = current_setting('app.tenant_project_id', true));");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_project_isolation ON \"CustomerAttentionItems\";");
        migrationBuilder.Sql("ALTER TABLE \"CustomerAttentionItems\" NO FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE \"CustomerAttentionItems\" DISABLE ROW LEVEL SECURITY;");

        migrationBuilder.DropTable(
            name: "CustomerAttentionItems");
    }
}
