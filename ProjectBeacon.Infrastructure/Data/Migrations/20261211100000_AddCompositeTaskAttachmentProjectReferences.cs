using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectBeacon.Infrastructure.Data;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

[DbContext(typeof(BeaconDbContext))]
[Migration("20261211100000_AddCompositeTaskAttachmentProjectReferences")]
public sealed class AddCompositeTaskAttachmentProjectReferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // RLS is FORCE-enabled on both attachment tables. Elevate only this migration
        // transaction's tenant context so the preflight sees every row before adding
        // cross-table tenant constraints.
        migrationBuilder.Sql("""
            DO $$
            DECLARE
                metadata_mismatch_count bigint;
                payload_mismatch_count bigint;
            BEGIN
                PERFORM set_config('app.tenant_unscoped', 'true', true);

                SELECT COUNT(*) INTO metadata_mismatch_count
                FROM "TaskAttachments" AS attachment
                LEFT JOIN "Tasks" AS task
                    ON task."ProjectId" = attachment."ProjectId"
                   AND task."Id" = attachment."TaskId"
                WHERE task."Id" IS NULL;

                IF metadata_mismatch_count > 0 THEN
                    RAISE EXCEPTION
                        'Cannot add TaskAttachments(ProjectId, TaskId) foreign key: % rows reference a task in another project or a missing task. Repair these rows and rerun the migration.',
                        metadata_mismatch_count;
                END IF;

                SELECT COUNT(*) INTO payload_mismatch_count
                FROM "TaskAttachmentContents" AS payload
                LEFT JOIN "TaskAttachments" AS attachment
                    ON attachment."ProjectId" = payload."ProjectId"
                   AND attachment."Id" = payload."TaskAttachmentId"
                WHERE attachment."Id" IS NULL;

                IF payload_mismatch_count > 0 THEN
                    RAISE EXCEPTION
                        'Cannot add TaskAttachmentContents(ProjectId, TaskAttachmentId) foreign key: % rows reference attachment metadata in another project or missing metadata. Repair these rows and rerun the migration.',
                        payload_mismatch_count;
                END IF;
            END $$;
            """);

        migrationBuilder.DropForeignKey(
            name: "FK_TaskAttachments_Tasks_TaskId",
            table: "TaskAttachments");

        migrationBuilder.DropForeignKey(
            name: "FK_TaskAttachmentContents_TaskAttachments_TaskAttachmentId",
            table: "TaskAttachmentContents");

        migrationBuilder.DropIndex(
            name: "IX_TaskAttachmentContents_TaskAttachmentId",
            table: "TaskAttachmentContents");

        migrationBuilder.AddUniqueConstraint(
            name: "AK_TaskAttachments_ProjectId_Id",
            table: "TaskAttachments",
            columns: new[] { "ProjectId", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_TaskAttachments_ProjectId_TaskId",
            table: "TaskAttachments",
            columns: new[] { "ProjectId", "TaskId" });

        migrationBuilder.CreateIndex(
            name: "IX_TaskAttachmentContents_ProjectId_TaskAttachmentId",
            table: "TaskAttachmentContents",
            columns: new[] { "ProjectId", "TaskAttachmentId" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_TaskAttachments_Tasks_ProjectId_TaskId",
            table: "TaskAttachments",
            columns: new[] { "ProjectId", "TaskId" },
            principalTable: "Tasks",
            principalColumns: new[] { "ProjectId", "Id" },
            onDelete: ReferentialAction.Cascade);

        migrationBuilder.AddForeignKey(
            name: "FK_TaskAttachmentContents_TaskAttachments_ProjectId_TaskAttachmentId",
            table: "TaskAttachmentContents",
            columns: new[] { "ProjectId", "TaskAttachmentId" },
            principalTable: "TaskAttachments",
            principalColumns: new[] { "ProjectId", "Id" },
            onDelete: ReferentialAction.Cascade);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_TaskAttachmentContents_TaskAttachments_ProjectId_TaskAttachmentId",
            table: "TaskAttachmentContents");

        migrationBuilder.DropForeignKey(
            name: "FK_TaskAttachments_Tasks_ProjectId_TaskId",
            table: "TaskAttachments");

        migrationBuilder.DropIndex(
            name: "IX_TaskAttachmentContents_ProjectId_TaskAttachmentId",
            table: "TaskAttachmentContents");

        migrationBuilder.DropIndex(
            name: "IX_TaskAttachments_ProjectId_TaskId",
            table: "TaskAttachments");

        migrationBuilder.DropUniqueConstraint(
            name: "AK_TaskAttachments_ProjectId_Id",
            table: "TaskAttachments");

        migrationBuilder.CreateIndex(
            name: "IX_TaskAttachmentContents_TaskAttachmentId",
            table: "TaskAttachmentContents",
            column: "TaskAttachmentId",
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_TaskAttachments_Tasks_TaskId",
            table: "TaskAttachments",
            column: "TaskId",
            principalTable: "Tasks",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);

        migrationBuilder.AddForeignKey(
            name: "FK_TaskAttachmentContents_TaskAttachments_TaskAttachmentId",
            table: "TaskAttachmentContents",
            column: "TaskAttachmentId",
            principalTable: "TaskAttachments",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }
}
