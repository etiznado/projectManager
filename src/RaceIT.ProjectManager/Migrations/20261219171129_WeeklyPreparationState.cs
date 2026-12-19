using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class WeeklyPreparationState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "State",
                table: "WeeklyDistributionDrafts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "CK_WeeklyDistributionDraft_State",
                table: "WeeklyDistributionDrafts",
                sql: "[State] IN (0, 1, 2)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [WeeklyDistributionDrafts] WHERE [State] <> 0)
                    THROW 51000, 'Weekly preparation provenance cannot be removed while retained or Dot-derived rows exist.', 1;
                """);
            migrationBuilder.DropCheckConstraint(
                name: "CK_WeeklyDistributionDraft_State",
                table: "WeeklyDistributionDrafts");

            migrationBuilder.DropColumn(
                name: "State",
                table: "WeeklyDistributionDrafts");
        }
    }
}
