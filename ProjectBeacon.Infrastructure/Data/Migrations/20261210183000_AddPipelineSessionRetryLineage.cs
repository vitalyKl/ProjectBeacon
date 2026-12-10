using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261210183000_AddPipelineSessionRetryLineage")]
public sealed class AddPipelineSessionRetryLineage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "AttemptNumber",
            table: "PipelineSessions",
            type: "integer",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.AddColumn<Guid>(
            name: "RetryOfSessionId",
            table: "PipelineSessions",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_PipelineSessions_RetryOfSessionId",
            table: "PipelineSessions",
            column: "RetryOfSessionId");

        migrationBuilder.CreateIndex(
            name: "IX_PipelineSessions_TaskId_SubtaskId_Role_AttemptNumber",
            table: "PipelineSessions",
            columns: new[] { "TaskId", "SubtaskId", "Role", "AttemptNumber" });

        migrationBuilder.AddForeignKey(
            name: "FK_PipelineSessions_PipelineSessions_RetryOfSessionId",
            table: "PipelineSessions",
            column: "RetryOfSessionId",
            principalTable: "PipelineSessions",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_PipelineSessions_PipelineSessions_RetryOfSessionId",
            table: "PipelineSessions");

        migrationBuilder.DropIndex(
            name: "IX_PipelineSessions_RetryOfSessionId",
            table: "PipelineSessions");

        migrationBuilder.DropIndex(
            name: "IX_PipelineSessions_TaskId_SubtaskId_Role_AttemptNumber",
            table: "PipelineSessions");

        migrationBuilder.DropColumn(
            name: "AttemptNumber",
            table: "PipelineSessions");

        migrationBuilder.DropColumn(
            name: "RetryOfSessionId",
            table: "PipelineSessions");
    }
}
