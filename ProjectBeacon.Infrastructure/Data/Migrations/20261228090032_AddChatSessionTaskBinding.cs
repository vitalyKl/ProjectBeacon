using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class _20261228090032_AddChatSessionTaskBinding : Migration
{
    /// <inheritdoc />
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
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ChatSessions_TaskId",
            table: "ChatSessions");

        migrationBuilder.DropColumn(
            name: "TaskId",
            table: "ChatSessions");
    }
}
