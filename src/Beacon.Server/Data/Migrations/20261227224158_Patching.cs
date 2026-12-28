using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Patching : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Patches",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RingId",
                table: "Jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ManageUpdates",
                table: "Devices",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PatchError",
                table: "Devices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PatchManager",
                table: "Devices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PatchScanAt",
                table: "Devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestartPending",
                table: "Devices",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "RingId",
                table: "Devices",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UpdateServer",
                table: "Devices",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Rings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    TargetJson = table.Column<string>(type: "jsonb", nullable: false),
                    Days = table.Column<List<int>>(type: "integer[]", nullable: false),
                    StartMinute = table.Column<int>(type: "integer", nullable: false),
                    DurationMinutes = table.Column<int>(type: "integer", nullable: false),
                    TimeZone = table.Column<string>(type: "text", nullable: false),
                    Restart = table.Column<string>(type: "text", nullable: false),
                    NoticeMinutes = table.Column<int>(type: "integer", nullable: false),
                    TurnOffAutomatic = table.Column<bool>(type: "boolean", nullable: false),
                    AutoApprove = table.Column<bool>(type: "boolean", nullable: false),
                    PromoteAfterDays = table.Column<int>(type: "integer", nullable: true),
                    CatchUpDays = table.Column<int>(type: "integer", nullable: true),
                    MaxConcurrent = table.Column<int>(type: "integer", nullable: true),
                    StopAfterFailures = table.Column<int>(type: "integer", nullable: true),
                    LastWindowAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastCatchUpAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Rings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Updates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Kb = table.Column<string>(type: "text", nullable: true),
                    Category = table.Column<string>(type: "text", nullable: false),
                    Severity = table.Column<string>(type: "text", nullable: true),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Optional = table.Column<bool>(type: "boolean", nullable: false),
                    Declined = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Updates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Approvals",
                columns: table => new
                {
                    UpdateId = table.Column<Guid>(type: "uuid", nullable: false),
                    RingId = table.Column<Guid>(type: "uuid", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    By = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Approvals", x => new { x.UpdateId, x.RingId });
                    table.ForeignKey(
                        name: "FK_Approvals_Rings_RingId",
                        column: x => x.RingId,
                        principalTable: "Rings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Approvals_Updates_UpdateId",
                        column: x => x.UpdateId,
                        principalTable: "Updates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DevicePatches",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdateId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    InstalledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevicePatches", x => new { x.DeviceId, x.UpdateId });
                    table.ForeignKey(
                        name: "FK_DevicePatches_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DevicePatches_Updates_UpdateId",
                        column: x => x.UpdateId,
                        principalTable: "Updates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Devices_RingId",
                table: "Devices",
                column: "RingId");

            migrationBuilder.CreateIndex(
                name: "IX_Approvals_RingId",
                table: "Approvals",
                column: "RingId");

            migrationBuilder.CreateIndex(
                name: "IX_DevicePatches_UpdateId",
                table: "DevicePatches",
                column: "UpdateId");

            migrationBuilder.CreateIndex(
                name: "IX_Rings_Name",
                table: "Rings",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Approvals");

            migrationBuilder.DropTable(
                name: "DevicePatches");

            migrationBuilder.DropTable(
                name: "Rings");

            migrationBuilder.DropTable(
                name: "Updates");

            migrationBuilder.DropIndex(
                name: "IX_Devices_RingId",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "Patches",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "RingId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ManageUpdates",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "PatchError",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "PatchManager",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "PatchScanAt",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "RestartPending",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "RingId",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "UpdateServer",
                table: "Devices");
        }
    }
}
