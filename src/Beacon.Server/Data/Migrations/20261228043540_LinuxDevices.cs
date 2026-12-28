using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class LinuxDevices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Platform",
                table: "Scripts",
                type: "text",
                nullable: false,
                defaultValue: "Windows");

            migrationBuilder.AddColumn<string>(
                name: "Platform",
                table: "Jobs",
                type: "text",
                nullable: false,
                defaultValue: "Windows");

            migrationBuilder.AddColumn<string>(
                name: "Platform",
                table: "Devices",
                type: "text",
                nullable: false,
                defaultValue: "Windows");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Platform",
                table: "Scripts");

            migrationBuilder.DropColumn(
                name: "Platform",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Platform",
                table: "Devices");
        }
    }
}
