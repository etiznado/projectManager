using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class WeeklyAbsenceStartMinutes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ScheduledStartMinutes",
                table: "WeekAbsences",
                type: "int",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_WeekAbsence_ScheduledStartMinutes",
                table: "WeekAbsences",
                sql: "[ScheduledStartMinutes] IS NULL OR ([ScheduledStartMinutes] >= 0 AND [ScheduledStartMinutes] % 15 = 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [WeekAbsences] WHERE [ScheduledStartMinutes] IS NOT NULL)
                    THROW 51000, 'La reversión eliminaría posiciones guardadas de ausencias.', 1;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_WeekAbsence_ScheduledStartMinutes",
                table: "WeekAbsences");

            migrationBuilder.DropColumn(
                name: "ScheduledStartMinutes",
                table: "WeekAbsences");
        }
    }
}
