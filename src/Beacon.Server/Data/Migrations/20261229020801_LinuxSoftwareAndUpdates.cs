using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class LinuxSoftwareAndUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Scripts_Kind_Name",
                table: "Scripts");

            migrationBuilder.DropIndex(
                name: "IX_Packages_Name_Version",
                table: "Packages");

            migrationBuilder.AddColumn<string>(
                name: "Platform",
                table: "Updates",
                type: "text",
                nullable: false,
                defaultValue: "Windows");

            migrationBuilder.AddColumn<bool>(
                name: "AutoApproveLinux",
                table: "Rings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Platform",
                table: "Packages",
                type: "text",
                nullable: false,
                defaultValue: "Windows");

            migrationBuilder.CreateIndex(
                name: "IX_Scripts_Kind_Platform_Name",
                table: "Scripts",
                columns: new[] { "Kind", "Platform", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Packages_Platform_Name_Version",
                table: "Packages",
                columns: new[] { "Platform", "Name", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Scripts_Kind_Platform_Name",
                table: "Scripts");

            migrationBuilder.DropIndex(
                name: "IX_Packages_Platform_Name_Version",
                table: "Packages");

            migrationBuilder.DropColumn(
                name: "Platform",
                table: "Updates");

            migrationBuilder.DropColumn(
                name: "AutoApproveLinux",
                table: "Rings");

            migrationBuilder.DropColumn(
                name: "Platform",
                table: "Packages");

            migrationBuilder.CreateIndex(
                name: "IX_Scripts_Kind_Name",
                table: "Scripts",
                columns: new[] { "Kind", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Packages_Name_Version",
                table: "Packages",
                columns: new[] { "Name", "Version" },
                unique: true);
        }
    }
}
