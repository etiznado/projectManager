using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class WeeklyDistributionDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WeeklyDistributionDrafts",
                columns: table => new
                {
                    PersonId = table.Column<int>(type: "int", nullable: false),
                    ActivityId = table.Column<int>(type: "int", nullable: false),
                    WeekStart = table.Column<DateOnly>(type: "date", nullable: false),
                    DaysMask = table.Column<int>(type: "int", nullable: false),
                    HoursPerDay = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WeeklyDistributionDrafts", x => new { x.PersonId, x.ActivityId, x.WeekStart });
                    table.CheckConstraint("CK_WeeklyDistributionDraft_Days", "[DaysMask] >= 1 AND [DaysMask] <= 127");
                    table.CheckConstraint("CK_WeeklyDistributionDraft_Hours", "[HoursPerDay] > 0");
                    table.CheckConstraint("CK_WeeklyDistributionDraft_Revision", "[Revision] > 0");
                    table.ForeignKey(
                        name: "FK_WeeklyDistributionDrafts_Activities_ActivityId",
                        column: x => x.ActivityId,
                        principalTable: "Activities",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_WeeklyDistributionDrafts_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_WeeklyDistributionDrafts_ActivityId",
                table: "WeeklyDistributionDrafts",
                column: "ActivityId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [WeeklyDistributionDrafts])
                    THROW 50000, 'Rollback requires an explicitly reviewed treatment of prepared weekly distributions.', 1;
                """);

            migrationBuilder.DropTable(
                name: "WeeklyDistributionDrafts");
        }
    }
}
