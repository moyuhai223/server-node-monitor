using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SNM.Master.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddP1Indexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_TrafficMonthly_PeriodStart",
                table: "TrafficMonthly",
                column: "PeriodStart");

            migrationBuilder.CreateIndex(
                name: "IX_TrafficDaily_Date",
                table: "TrafficDaily",
                column: "Date");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationOutbox_Status_CreatedAt",
                table: "NotificationOutbox",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AlertEvents_Status_StartedAt",
                table: "AlertEvents",
                columns: new[] { "Status", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrafficMonthly_PeriodStart",
                table: "TrafficMonthly");

            migrationBuilder.DropIndex(
                name: "IX_TrafficDaily_Date",
                table: "TrafficDaily");

            migrationBuilder.DropIndex(
                name: "IX_NotificationOutbox_Status_CreatedAt",
                table: "NotificationOutbox");

            migrationBuilder.DropIndex(
                name: "IX_AlertEvents_Status_StartedAt",
                table: "AlertEvents");
        }
    }
}
