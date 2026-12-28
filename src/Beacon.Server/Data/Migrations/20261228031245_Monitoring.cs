using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Monitoring : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AlertRulesJson",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BackupError",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Backups",
                table: "Settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "MailError",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MailJson",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Alerts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Subjects = table.Column<List<string>>(type: "text[]", nullable: false),
                    Unsent = table.Column<List<string>>(type: "text[]", nullable: false),
                    MailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Alerts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DailyStats",
                columns: table => new
                {
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Devices = table.Column<int>(type: "integer", nullable: false),
                    Seen = table.Column<int>(type: "integer", nullable: false),
                    Scanned = table.Column<int>(type: "integer", nullable: false),
                    Unpatched = table.Column<int>(type: "integer", nullable: false),
                    LowDisk = table.Column<int>(type: "integer", nullable: false),
                    RestartPending = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DailyStats", x => x.Day);
                });

            migrationBuilder.UpdateData(
                table: "Settings",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "AlertRulesJson", "BackupError", "Backups", "MailError", "MailJson" },
                values: new object[] { null, null, true, null, null });

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_Kind",
                table: "Alerts",
                column: "Kind",
                unique: true,
                filter: "\"ClosedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Alerts");

            migrationBuilder.DropTable(
                name: "DailyStats");

            migrationBuilder.DropColumn(
                name: "AlertRulesJson",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "BackupError",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "Backups",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailError",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailJson",
                table: "Settings");
        }
    }
}
