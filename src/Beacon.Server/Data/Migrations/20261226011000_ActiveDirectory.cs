using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Beacon.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ActiveDirectory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DirectoryCheckedAt",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DirectoryId",
                table: "Users",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ApproveFromDirectory",
                table: "EnrollmentKeys",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ApproveFromDirectory",
                table: "Devices",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "DirectoryComputers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Domain = table.Column<string>(type: "text", nullable: false),
                    DnsName = table.Column<string>(type: "text", nullable: true),
                    Container = table.Column<string>(type: "text", nullable: false),
                    OsName = table.Column<string>(type: "text", nullable: true),
                    OsVersion = table.Column<string>(type: "text", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    DomainController = table.Column<bool>(type: "boolean", nullable: false),
                    LastLogonAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Groups = table.Column<List<string>>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DirectoryComputers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DirectorySettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Server = table.Column<string>(type: "text", nullable: false),
                    CertificateThumbprint = table.Column<string>(type: "text", nullable: false),
                    CertificateName = table.Column<string>(type: "text", nullable: false),
                    CertificateExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TrustedCaPem = table.Column<string>(type: "text", nullable: true),
                    Account = table.Column<string>(type: "text", nullable: false),
                    ProtectedPassword = table.Column<string>(type: "text", nullable: false),
                    Domain = table.Column<string>(type: "text", nullable: false),
                    NetbiosName = table.Column<string>(type: "text", nullable: false),
                    AdminGroup = table.Column<string>(type: "text", nullable: true),
                    AdminGroupSid = table.Column<string>(type: "text", nullable: true),
                    OperatorGroup = table.Column<string>(type: "text", nullable: true),
                    OperatorGroupSid = table.Column<string>(type: "text", nullable: true),
                    ViewerGroup = table.Column<string>(type: "text", nullable: true),
                    ViewerGroupSid = table.Column<string>(type: "text", nullable: true),
                    SyncMinutes = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSyncAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DirectorySettings", x => x.Id);
                    table.CheckConstraint("CK_DirectorySettings_OneRow", "\"Id\" = 1");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Users_DirectoryId",
                table: "Users",
                column: "DirectoryId",
                unique: true);

            // Domain computers and devices are matched by name, ignoring case. EF Core cannot describe this index itself.
            migrationBuilder.Sql("""CREATE INDEX "IX_Devices_LowerHostname" ON "Devices" (lower("Hostname"))""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP INDEX "IX_Devices_LowerHostname" """);

            migrationBuilder.DropTable(
                name: "DirectoryComputers");

            migrationBuilder.DropTable(
                name: "DirectorySettings");

            migrationBuilder.DropIndex(
                name: "IX_Users_DirectoryId",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "DirectoryCheckedAt",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "DirectoryId",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ApproveFromDirectory",
                table: "EnrollmentKeys");

            migrationBuilder.DropColumn(
                name: "ApproveFromDirectory",
                table: "Devices");
        }
    }
}
