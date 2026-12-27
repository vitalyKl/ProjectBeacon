using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class _20261227133853_AddModelConnectionIdentity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AgentProviderConnections_UserId_ProviderId",
            table: "AgentProviderConnections");

        migrationBuilder.AddColumn<Guid>(
            name: "ConnectionId",
            table: "LocalModelBackends",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Enabled",
            table: "AgentProviderConnections",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<string>(
            name: "ExecutionLocation",
            table: "AgentProviderConnections",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "Remote");

        migrationBuilder.AddColumn<string>(
            name: "Name",
            table: "AgentProviderConnections",
            type: "character varying(200)",
            maxLength: 200,
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "Protocol",
            table: "AgentProviderConnections",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "OpenAiCompatible");

        migrationBuilder.AddColumn<Guid>(
            name: "WorkstationId",
            table: "AgentProviderConnections",
            type: "uuid",
            nullable: true);

        // Legacy rows carried no display name; the old (UserId, ProviderId) unique index makes
        // ProviderId a safe per-user name. Runs before the new unique index is created.
        migrationBuilder.Sql(
            """
            UPDATE "AgentProviderConnections" SET "Name" = "ProviderId" WHERE "Name" = '';
            """);

        migrationBuilder.CreateIndex(
            name: "IX_LocalModelBackends_ConnectionId",
            table: "LocalModelBackends",
            column: "ConnectionId");

        migrationBuilder.CreateIndex(
            name: "IX_AgentProviderConnections_UserId_Name",
            table: "AgentProviderConnections",
            columns: new[] { "UserId", "Name" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AgentProviderConnections_UserId_ProviderId",
            table: "AgentProviderConnections",
            columns: new[] { "UserId", "ProviderId" });

        migrationBuilder.AddForeignKey(
            name: "FK_LocalModelBackends_AgentProviderConnections_ConnectionId",
            table: "LocalModelBackends",
            column: "ConnectionId",
            principalTable: "AgentProviderConnections",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        // Backfill the model-to-connection link for remote rows. The pre-migration schema had at
        // most one connection per (user, provider), so the match is deterministic; rows whose
        // provider/model string cannot be parsed keep a null link for manual resolution instead
        // of a guess (TZ §4.3). LlamaCpp backends stay unlinked until the runtime-manager stage.
        migrationBuilder.Sql(
            """
            UPDATE "LocalModelBackends" AS b
            SET "ConnectionId" = c."Id"
            FROM "AgentProviderConnections" AS c
            WHERE b."BackendType" <> 'LlamaCpp'
              AND b."ConnectionId" IS NULL
              AND c."UserId" = b."UserId"
              AND c."ProviderId" = lower(split_part(b."ProviderModelId", '/', 1))
              AND strpos(b."ProviderModelId", '/') > 1
              AND split_part(b."ProviderModelId", '/', 2) <> '';
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_LocalModelBackends_AgentProviderConnections_ConnectionId",
            table: "LocalModelBackends");

        migrationBuilder.DropIndex(
            name: "IX_LocalModelBackends_ConnectionId",
            table: "LocalModelBackends");

        migrationBuilder.DropIndex(
            name: "IX_AgentProviderConnections_UserId_Name",
            table: "AgentProviderConnections");

        migrationBuilder.DropIndex(
            name: "IX_AgentProviderConnections_UserId_ProviderId",
            table: "AgentProviderConnections");

        migrationBuilder.DropColumn(
            name: "ConnectionId",
            table: "LocalModelBackends");

        migrationBuilder.DropColumn(
            name: "Enabled",
            table: "AgentProviderConnections");

        migrationBuilder.DropColumn(
            name: "ExecutionLocation",
            table: "AgentProviderConnections");

        migrationBuilder.DropColumn(
            name: "Name",
            table: "AgentProviderConnections");

        migrationBuilder.DropColumn(
            name: "Protocol",
            table: "AgentProviderConnections");

        migrationBuilder.DropColumn(
            name: "WorkstationId",
            table: "AgentProviderConnections");

        // Fails by design when a user accumulated several connections for one provider after
        // the upgrade; collapsing them is a data decision, not a schema rollback.
        migrationBuilder.CreateIndex(
            name: "IX_AgentProviderConnections_UserId_ProviderId",
            table: "AgentProviderConnections",
            columns: new[] { "UserId", "ProviderId" },
            unique: true);
    }
}