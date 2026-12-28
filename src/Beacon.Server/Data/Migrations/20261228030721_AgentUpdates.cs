using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AgentUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AgentPilotAt",
                table: "Settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AgentPilotDays",
                table: "Settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "AgentPilotGroupId",
                table: "Settings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentPilotVersion",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AgentUpdates",
                table: "Settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AgentUpdateAt",
                table: "Devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentUpdateError",
                table: "Devices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentUpdateVersion",
                table: "Devices",
                type: "text",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "Settings",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "AgentPilotAt", "AgentPilotDays", "AgentPilotGroupId", "AgentPilotVersion", "AgentUpdates" },
                values: new object[] { null, 2, null, null, false });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AgentPilotAt",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AgentPilotDays",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AgentPilotGroupId",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AgentPilotVersion",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AgentUpdates",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AgentUpdateAt",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "AgentUpdateError",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "AgentUpdateVersion",
                table: "Devices");
        }
    }
}
