using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class PersonalActivities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PersonalActivities",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PersonId = table.Column<int>(type: "int", nullable: false),
                    Start = table.Column<DateTime>(type: "datetime2(0)", precision: 0, nullable: false),
                    End = table.Column<DateTime>(type: "datetime2(0)", precision: 0, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonalActivities", x => x.Id);
                    table.CheckConstraint("CK_PersonalActivity_Period", "[End] > [Start]");
                    table.ForeignKey(
                        name: "FK_PersonalActivities_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PersonalActivities_PersonId_Start",
                table: "PersonalActivities",
                columns: new[] { "PersonId", "Start" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [PersonalActivities])
                    THROW 50000, 'El esquema previo no conserva las actividades personales.', 1;
                """);
            migrationBuilder.DropTable(
                name: "PersonalActivities");
        }
    }
}
