using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Software : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PackageId",
                table: "Jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Retries",
                table: "Jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RetryMinutes",
                table: "Jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Seal",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Software",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StartsAt",
                table: "Jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TargetJson",
                table: "Jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ActiveAt",
                table: "JobDevices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Attempt",
                table: "JobDevices",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NotBefore",
                table: "JobDevices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Note",
                table: "JobDevices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestartNeeded",
                table: "JobDevices",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SignerPem",
                table: "JobDevices",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Packages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    FileName = table.Column<string>(type: "text", nullable: true),
                    FileSize = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "text", nullable: true),
                    InstallCommand = table.Column<string>(type: "text", nullable: false),
                    UninstallCommand = table.Column<string>(type: "text", nullable: true),
                    DetectionJson = table.Column<string>(type: "text", nullable: true),
                    SuccessCodes = table.Column<List<int>>(type: "integer[]", nullable: false),
                    TimeoutSeconds = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Packages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_PackageId",
                table: "Jobs",
                column: "PackageId");

            migrationBuilder.CreateIndex(
                name: "IX_Packages_Name_Version",
                table: "Packages",
                columns: new[] { "Name", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Packages");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_PackageId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "PackageId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Retries",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "RetryMinutes",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Seal",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Software",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "StartsAt",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "TargetJson",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "ActiveAt",
                table: "JobDevices");

            migrationBuilder.DropColumn(
                name: "Attempt",
                table: "JobDevices");

            migrationBuilder.DropColumn(
                name: "NotBefore",
                table: "JobDevices");

            migrationBuilder.DropColumn(
                name: "Note",
                table: "JobDevices");

            migrationBuilder.DropColumn(
                name: "RestartNeeded",
                table: "JobDevices");

            migrationBuilder.DropColumn(
                name: "SignerPem",
                table: "JobDevices");
        }
    }
}
