using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class OpenFrontCollaboration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OpenFrontCollaborators",
                columns: table => new
                {
                    OpenFrontId = table.Column<int>(type: "int", nullable: false),
                    PersonId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenFrontCollaborators", x => new { x.OpenFrontId, x.PersonId });
                    table.ForeignKey(
                        name: "FK_OpenFrontCollaborators_OpenFronts_OpenFrontId",
                        column: x => x.OpenFrontId,
                        principalTable: "OpenFronts",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_OpenFrontCollaborators_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "OpenFrontComments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OpenFrontId = table.Column<int>(type: "int", nullable: false),
                    AuthorId = table.Column<int>(type: "int", nullable: false),
                    Body = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenFrontComments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OpenFrontComments_OpenFronts_OpenFrontId",
                        column: x => x.OpenFrontId,
                        principalTable: "OpenFronts",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_OpenFrontComments_People_AuthorId",
                        column: x => x.AuthorId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_OpenFrontCollaborators_PersonId_OpenFrontId",
                table: "OpenFrontCollaborators",
                columns: new[] { "PersonId", "OpenFrontId" });

            migrationBuilder.CreateIndex(
                name: "IX_OpenFrontComments_AuthorId",
                table: "OpenFrontComments",
                column: "AuthorId");

            migrationBuilder.CreateIndex(
                name: "IX_OpenFrontComments_OpenFrontId_Id",
                table: "OpenFrontComments",
                columns: new[] { "OpenFrontId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OpenFrontCollaborators");

            migrationBuilder.DropTable(
                name: "OpenFrontComments");
        }
    }
}
