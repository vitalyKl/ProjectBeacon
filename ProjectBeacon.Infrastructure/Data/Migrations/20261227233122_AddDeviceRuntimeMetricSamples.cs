using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectBeacon.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class _20261227233122_AddDeviceRuntimeMetricSamples : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DeviceRuntimeMetricSamples",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                SampledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ModelSwitchDurationMs = table.Column<double>(type: "double precision", nullable: true),
                RuntimeStartDurationMs = table.Column<double>(type: "double precision", nullable: true),
                RuntimeStopDurationMs = table.Column<double>(type: "double precision", nullable: true),
                RuntimeModelReadyDurationMs = table.Column<double>(type: "double precision", nullable: true),
                SchedulerQueueWaitMs = table.Column<double>(type: "double precision", nullable: true),
                ActiveRequests = table.Column<long>(type: "bigint", nullable: true),
                ResidentModels = table.Column<long>(type: "bigint", nullable: true),
                VramUsedBytes = table.Column<long>(type: "bigint", nullable: true),
                AdmissionRejectedTotal = table.Column<long>(type: "bigint", nullable: true),
                StartFailuresTotal = table.Column<long>(type: "bigint", nullable: true),
                RecoveryTotal = table.Column<long>(type: "bigint", nullable: true),
                ProviderFirstTokenLatencyMs = table.Column<double>(type: "double precision", nullable: true),
                ProviderFailuresJson = table.Column<string>(type: "text", nullable: true),
                RecentSwitchesJson = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DeviceRuntimeMetricSamples", x => x.Id);
                table.ForeignKey(
                    name: "FK_DeviceRuntimeMetricSamples_DaemonDevices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "DaemonDevices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DeviceRuntimeMetricSamples_DeviceId_SampledAt",
            table: "DeviceRuntimeMetricSamples",
            columns: new[] { "DeviceId", "SampledAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DeviceRuntimeMetricSamples");
    }
}
