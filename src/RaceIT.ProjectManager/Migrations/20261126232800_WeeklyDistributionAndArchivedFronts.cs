using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class WeeklyDistributionAndArchivedFronts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_OpenFront_Status",
                table: "OpenFronts");

            migrationBuilder.AddColumn<DateOnly>(
                name: "ScheduledDate",
                table: "PlanBlocks",
                type: "date",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlanBlocks_WeeklyPlanId_ActivityId_ScheduledDate",
                table: "PlanBlocks",
                columns: new[] { "WeeklyPlanId", "ActivityId", "ScheduledDate" },
                unique: true,
                filter: "[ScheduledDate] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OpenFront_Status",
                table: "OpenFronts",
                sql: "[Status] >= 0 AND [Status] <= 3");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [PlanBlocks] WHERE [ScheduledDate] IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM [OpenFronts] WHERE [Status] = 3)
                    THROW 50000, 'Rollback requires an explicitly reviewed treatment of dated blocks and archived fronts.', 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_PlanBlocks_WeeklyPlanId_ActivityId_ScheduledDate",
                table: "PlanBlocks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OpenFront_Status",
                table: "OpenFronts");

            migrationBuilder.DropColumn(
                name: "ScheduledDate",
                table: "PlanBlocks");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OpenFront_Status",
                table: "OpenFronts",
                sql: "[Status] >= 0 AND [Status] <= 2");
        }
    }
}
