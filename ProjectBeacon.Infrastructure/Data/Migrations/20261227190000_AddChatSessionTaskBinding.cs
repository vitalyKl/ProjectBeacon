using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261227190000_AddChatSessionTaskBinding")]
public partial class AddChatSessionTaskBinding : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "TaskId",
            table: "ChatSessions",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_ChatSessions_TaskId",
            table: "ChatSessions",
            column: "TaskId");

        migrationBuilder.AddForeignKey(
            name: "FK_ChatSessions_Tasks_TaskId",
            table: "ChatSessions",
            column: "TaskId",
            principalTable: "Tasks",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_ChatSessions_Tasks_TaskId",
            table: "ChatSessions");

        migrationBuilder.DropIndex(
            name: "IX_ChatSessions_TaskId",
            table: "ChatSessions");

        migrationBuilder.DropColumn(
            name: "TaskId",
            table: "ChatSessions");
    }
}
