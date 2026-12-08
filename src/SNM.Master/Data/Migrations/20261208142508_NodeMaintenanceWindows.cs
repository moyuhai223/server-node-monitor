using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SNM.Master.Data.Migrations
{
    /// <inheritdoc />
    public partial class NodeMaintenanceWindows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MaintenanceReason",
                table: "Nodes",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MaintenanceStartedAtUtc",
                table: "Nodes",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MaintenanceUntilUtc",
                table: "Nodes",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaintenanceReason",
                table: "Nodes");

            migrationBuilder.DropColumn(
                name: "MaintenanceStartedAtUtc",
                table: "Nodes");

            migrationBuilder.DropColumn(
                name: "MaintenanceUntilUtc",
                table: "Nodes");
        }
    }
}
