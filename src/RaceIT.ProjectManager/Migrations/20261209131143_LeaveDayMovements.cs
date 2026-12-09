using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class LeaveDayMovements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LeaveDayMovements",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PersonId = table.Column<int>(type: "int", nullable: false),
                    Type = table.Column<int>(type: "int", nullable: false),
                    Direction = table.Column<int>(type: "int", nullable: false),
                    Days = table.Column<decimal>(type: "decimal(10,2)", precision: 10, scale: 2, nullable: false),
                    RecordedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RaceReference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    RaceReferenceKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true, collation: "Latin1_General_100_BIN2"),
                    RaceWorkDate = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveDayMovements", x => x.Id);
                    table.CheckConstraint("CK_LeaveDayMovement_Days", "[Days] > 0");
                    table.CheckConstraint("CK_LeaveDayMovement_Direction", "[Direction] IN (1, 2)");
                    table.CheckConstraint("CK_LeaveDayMovement_Race", "([RaceReference] IS NULL AND [RaceReferenceKey] IS NULL AND [RaceWorkDate] IS NULL) OR ([RaceReference] IS NOT NULL AND [RaceReference] <> '' AND [RaceReferenceKey] IS NOT NULL AND [RaceReferenceKey] <> '' AND [RaceWorkDate] IS NOT NULL AND [Type] = 3 AND [Direction] = 1 AND CAST([Days] AS decimal(10,2)) = 1.50)");
                    table.CheckConstraint("CK_LeaveDayMovement_RaceWeekend", "[RaceWorkDate] IS NULL OR DATEDIFF(day, CONVERT(date, '00010101', 112), [RaceWorkDate]) % 7 IN (5, 6)");
                    table.CheckConstraint("CK_LeaveDayMovement_Type", "[Type] IN (1, 2, 3)");
                    table.ForeignKey(
                        name: "FK_LeaveDayMovements_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveDayMovements_PersonId_RaceReferenceKey",
                table: "LeaveDayMovements",
                columns: new[] { "PersonId", "RaceReferenceKey" },
                unique: true,
                filter: "[RaceReferenceKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LeaveDayMovements_PersonId_RecordedAtUtc_Id",
                table: "LeaveDayMovements",
                columns: new[] { "PersonId", "RecordedAtUtc", "Id" },
                descending: new[] { false, true, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [LeaveDayMovements])
                    THROW 50000, 'Rollback requires an explicitly reviewed treatment of leave day movements.', 1;
                """);

            migrationBuilder.DropTable(
                name: "LeaveDayMovements");
        }
    }
}
