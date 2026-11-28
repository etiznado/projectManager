using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class TemplateItemDistribution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DistributionDaysMask",
                table: "TemplateItems",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DistributionHoursPerDay",
                table: "TemplateItems",
                type: "decimal(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_TemplateItem_Distribution",
                table: "TemplateItems",
                sql: "([DistributionDaysMask] IS NULL AND [DistributionHoursPerDay] IS NULL) OR ([DistributionDaysMask] IS NOT NULL AND [DistributionHoursPerDay] IS NOT NULL AND [DistributionDaysMask] >= 1 AND [DistributionDaysMask] <= 127 AND [DistributionHoursPerDay] > 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [TemplateItems] WHERE [DistributionDaysMask] IS NOT NULL OR [DistributionHoursPerDay] IS NOT NULL)
                    THROW 50000, 'Rollback requires an explicitly reviewed treatment of template distributions.', 1;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_TemplateItem_Distribution",
                table: "TemplateItems");

            migrationBuilder.DropColumn(
                name: "DistributionDaysMask",
                table: "TemplateItems");

            migrationBuilder.DropColumn(
                name: "DistributionHoursPerDay",
                table: "TemplateItems");
        }
    }
}
