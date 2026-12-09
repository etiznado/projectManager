using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class DefaultWeekPreference : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DefaultWeekPersonId",
                table: "People",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_People_DefaultWeekPersonId",
                table: "People",
                column: "DefaultWeekPersonId");

            migrationBuilder.AddForeignKey(
                name: "FK_People_People_DefaultWeekPersonId",
                table: "People",
                column: "DefaultWeekPersonId",
                principalTable: "People",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_People_People_DefaultWeekPersonId",
                table: "People");

            migrationBuilder.DropIndex(
                name: "IX_People_DefaultWeekPersonId",
                table: "People");

            migrationBuilder.DropColumn(
                name: "DefaultWeekPersonId",
                table: "People");
        }
    }
}
