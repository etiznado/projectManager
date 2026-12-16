using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class GroupWeeklyAbsenceRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WeekAbsences_PersonId_Date",
                table: "WeekAbsences");

            migrationBuilder.AddColumn<Guid>(
                name: "RequestGroupId",
                table: "WeekAbsences",
                type: "uniqueidentifier",
                nullable: false,
                defaultValueSql: "NEWID()");

            migrationBuilder.CreateIndex(
                name: "IX_WeekAbsences_PersonId_Date",
                table: "WeekAbsences",
                columns: new[] { "PersonId", "Date" },
                filter: "[Status] IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_WeekAbsences_RequestGroupId_Date",
                table: "WeekAbsences",
                columns: new[] { "RequestGroupId", "Date" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [WeekAbsences] GROUP BY [RequestGroupId] HAVING COUNT(*) > 1)
                    OR EXISTS (SELECT 1 FROM [WeekAbsences] WHERE [Status] IN (0,1)
                        GROUP BY [PersonId], [Date] HAVING COUNT(*) > 1)
                    THROW 50000, 'El esquema previo no conserva estas solicitudes o sus reservas diarias.', 1;
                """);
            migrationBuilder.DropIndex(
                name: "IX_WeekAbsences_PersonId_Date",
                table: "WeekAbsences");

            migrationBuilder.DropIndex(
                name: "IX_WeekAbsences_RequestGroupId_Date",
                table: "WeekAbsences");

            migrationBuilder.DropColumn(
                name: "RequestGroupId",
                table: "WeekAbsences");

            migrationBuilder.CreateIndex(
                name: "IX_WeekAbsences_PersonId_Date",
                table: "WeekAbsences",
                columns: new[] { "PersonId", "Date" },
                unique: true,
                filter: "[Status] IN (0, 1)");
        }
    }
}
