using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class _20261216202723_AddReadinessChecks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ReadinessChecks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CheckVersion = table.Column<int>(type: "integer", nullable: false),
                ConfigFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ConsentVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ConsentRecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                TestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReadinessChecks", x => x.Id);
                table.ForeignKey(
                    name: "FK_ReadinessChecks_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ReadinessChecks_ProjectId",
            table: "ReadinessChecks",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_ReadinessChecks_UserId_TargetKind_TargetId",
            table: "ReadinessChecks",
            columns: new[] { "UserId", "TargetKind", "TargetId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ReadinessChecks_UserId_TestedAt",
            table: "ReadinessChecks",
            columns: new[] { "UserId", "TestedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ReadinessChecks");
    }
}
