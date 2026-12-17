using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class WeeklyPlanningAndAbsences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PlanBlocks_WeeklyPlanId_ActivityId_ScheduledDate",
                table: "PlanBlocks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_LeaveDayMovement_Days",
                table: "LeaveDayMovements");

            migrationBuilder.AddColumn<string>(
                name: "DailyHoursJson",
                table: "WeeklyDistributionDrafts",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "KeepsAutomaticSlot",
                table: "PlanBlocks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "AbsenceReturnId",
                table: "LeaveDayMovements",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "FractionDenominator",
                table: "LeaveDayMovements",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "FractionNumerator",
                table: "LeaveDayMovements",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WeekAbsenceId",
                table: "LeaveDayMovements",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "WeekAbsences",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PersonId = table.Column<int>(type: "int", nullable: false),
                    Type = table.Column<int>(type: "int", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    Hours = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    RemainingHours = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    DayDivisorHundredths = table.Column<long>(type: "bigint", nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResolvedById = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WeekAbsences", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WeekAbsences_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "AbsenceReturns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    WeekAbsenceId = table.Column<int>(type: "int", nullable: false),
                    Hours = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResolvedById = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AbsenceReturns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AbsenceReturns_WeekAbsences_WeekAbsenceId",
                        column: x => x.WeekAbsenceId,
                        principalTable: "WeekAbsences",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlanBlocks_WeeklyPlanId_ActivityId_ScheduledDate",
                table: "PlanBlocks",
                columns: new[] { "WeeklyPlanId", "ActivityId", "ScheduledDate" },
                filter: "[ScheduledDate] IS NOT NULL");

            // Defer binding of new columns until the ALTER TABLE statements in this batch have run.
            migrationBuilder.Sql("EXEC(N'CREATE UNIQUE INDEX [IX_LeaveDayMovements_AbsenceReturnId] ON [LeaveDayMovements] ([AbsenceReturnId]) WHERE [AbsenceReturnId] IS NOT NULL')");

            migrationBuilder.Sql("EXEC(N'CREATE UNIQUE INDEX [IX_LeaveDayMovements_WeekAbsenceId] ON [LeaveDayMovements] ([WeekAbsenceId]) WHERE [WeekAbsenceId] IS NOT NULL')");

            migrationBuilder.Sql("""
                EXEC(N'ALTER TABLE [LeaveDayMovements] ADD CONSTRAINT [CK_LeaveDayMovement_Days] CHECK (
                    ([Days] > 0 AND [FractionNumerator] IS NULL AND [FractionDenominator] IS NULL) OR
                    ([Days] = 0 AND [FractionNumerator] IS NOT NULL AND [FractionNumerator] > 0 AND
                    [FractionDenominator] IS NOT NULL AND [FractionDenominator] > 0))')
                """);

            migrationBuilder.CreateIndex(
                name: "IX_AbsenceReturns_WeekAbsenceId",
                table: "AbsenceReturns",
                column: "WeekAbsenceId",
                unique: true,
                filter: "[Status] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_WeekAbsences_PersonId_Date",
                table: "WeekAbsences",
                columns: new[] { "PersonId", "Date" },
                unique: true,
                filter: "[Status] IN (0, 1)");

            migrationBuilder.AddForeignKey(
                name: "FK_LeaveDayMovements_AbsenceReturns_AbsenceReturnId",
                table: "LeaveDayMovements",
                column: "AbsenceReturnId",
                principalTable: "AbsenceReturns",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_LeaveDayMovements_WeekAbsences_WeekAbsenceId",
                table: "LeaveDayMovements",
                column: "WeekAbsenceId",
                principalTable: "WeekAbsences",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [WeekAbsences])
                    OR EXISTS (SELECT 1 FROM [WeeklyDistributionDrafts] WHERE [DailyHoursJson] IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM [PlanBlocks] WHERE [KeepsAutomaticSlot] = 1)
                    OR EXISTS (SELECT 1 FROM [PlanBlocks] WHERE [ScheduledDate] IS NOT NULL
                        GROUP BY [WeeklyPlanId], [ActivityId], [ScheduledDate] HAVING COUNT(*) > 1)
                THROW 50000, 'El esquema previo no conserva los datos del plan o de las ausencias.', 1;
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_LeaveDayMovements_AbsenceReturns_AbsenceReturnId",
                table: "LeaveDayMovements");

            migrationBuilder.DropForeignKey(
                name: "FK_LeaveDayMovements_WeekAbsences_WeekAbsenceId",
                table: "LeaveDayMovements");

            migrationBuilder.DropTable(
                name: "AbsenceReturns");

            migrationBuilder.DropTable(
                name: "WeekAbsences");

            migrationBuilder.DropIndex(
                name: "IX_PlanBlocks_WeeklyPlanId_ActivityId_ScheduledDate",
                table: "PlanBlocks");

            migrationBuilder.DropIndex(
                name: "IX_LeaveDayMovements_AbsenceReturnId",
                table: "LeaveDayMovements");

            migrationBuilder.DropIndex(
                name: "IX_LeaveDayMovements_WeekAbsenceId",
                table: "LeaveDayMovements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_LeaveDayMovement_Days",
                table: "LeaveDayMovements");

            migrationBuilder.DropColumn(
                name: "DailyHoursJson",
                table: "WeeklyDistributionDrafts");

            migrationBuilder.DropColumn(
                name: "KeepsAutomaticSlot",
                table: "PlanBlocks");

            migrationBuilder.DropColumn(
                name: "AbsenceReturnId",
                table: "LeaveDayMovements");

            migrationBuilder.DropColumn(
                name: "FractionDenominator",
                table: "LeaveDayMovements");

            migrationBuilder.DropColumn(
                name: "FractionNumerator",
                table: "LeaveDayMovements");

            migrationBuilder.DropColumn(
                name: "WeekAbsenceId",
                table: "LeaveDayMovements");

            migrationBuilder.CreateIndex(
                name: "IX_PlanBlocks_WeeklyPlanId_ActivityId_ScheduledDate",
                table: "PlanBlocks",
                columns: new[] { "WeeklyPlanId", "ActivityId", "ScheduledDate" },
                unique: true,
                filter: "[ScheduledDate] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_LeaveDayMovement_Days",
                table: "LeaveDayMovements",
                sql: "[Days] > 0");
        }
    }
}
