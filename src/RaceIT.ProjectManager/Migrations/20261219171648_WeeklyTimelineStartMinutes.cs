using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class WeeklyTimelineStartMinutes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ScheduledStartMinutes",
                table: "PlanBlocks",
                type: "int",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlanBlock_ScheduledStart",
                table: "PlanBlocks",
                sql: "[ScheduledStartMinutes] IS NULL OR ([ScheduledDate] IS NOT NULL AND [ScheduledStartMinutes] >= 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [PlanBlocks] WHERE [ScheduledStartMinutes] IS NOT NULL)
                    THROW 51000, 'Weekly timeline offsets cannot be removed while anchored blocks exist.', 1;
                """);
            migrationBuilder.DropCheckConstraint(
                name: "CK_PlanBlock_ScheduledStart",
                table: "PlanBlocks");

            migrationBuilder.DropColumn(
                name: "ScheduledStartMinutes",
                table: "PlanBlocks");
        }
    }
}
