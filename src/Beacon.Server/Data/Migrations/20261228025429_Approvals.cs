using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Approvals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApprovedAt",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApprovedBy",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AwaitingApproval",
                table: "Jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "OpenMinutes",
                table: "Jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StopRequestedAt",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StopSentAt",
                table: "JobDevices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    JobHistoryDays = table.Column<int>(type: "integer", nullable: true),
                    AuditDays = table.Column<int>(type: "integer", nullable: true),
                    ApprovalDevices = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Settings", x => x.Id);
                    table.CheckConstraint("CK_Settings_OneRow", "\"Id\" = 1");
                });

            migrationBuilder.InsertData(
                table: "Settings",
                columns: new[] { "Id", "ApprovalDevices", "AuditDays", "JobHistoryDays" },
                values: new object[] { 1, null, null, 180 });

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_AwaitingApproval",
                table: "Jobs",
                column: "AwaitingApproval",
                filter: "\"AwaitingApproval\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Settings");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_AwaitingApproval",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ApprovedAt",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ApprovedBy",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "AwaitingApproval",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "OpenMinutes",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "StopRequestedAt",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "StopSentAt",
                table: "JobDevices");
        }
    }
}
