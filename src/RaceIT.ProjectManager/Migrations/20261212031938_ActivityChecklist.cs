using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class ActivityChecklist : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ActivityChecklists",
                columns: table => new
                {
                    ActivityId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActivityChecklists", x => x.ActivityId);
                    table.ForeignKey(
                        name: "FK_ActivityChecklists_Activities_ActivityId",
                        column: x => x.ActivityId,
                        principalTable: "Activities",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "ActivityChecklistItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ActivityId = table.Column<int>(type: "int", nullable: false),
                    Text = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    IsCompleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActivityChecklistItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ActivityChecklistItems_ActivityChecklists_ActivityId",
                        column: x => x.ActivityId,
                        principalTable: "ActivityChecklists",
                        principalColumn: "ActivityId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ActivityChecklistItems_ActivityId_Id",
                table: "ActivityChecklistItems",
                columns: new[] { "ActivityId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [ActivityChecklists]) OR EXISTS (SELECT 1 FROM [ActivityChecklistItems])
                    THROW 50000, 'Cannot roll back activity checklists with existing checklist data.', 1;
                """);

            migrationBuilder.DropTable(
                name: "ActivityChecklistItems");

            migrationBuilder.DropTable(
                name: "ActivityChecklists");
        }
    }
}
