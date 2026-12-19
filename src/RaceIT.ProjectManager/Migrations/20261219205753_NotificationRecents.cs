using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class NotificationRecents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HiddenAtUtc",
                table: "Notifications",
                type: "datetime2",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [Notifications] WHERE [HiddenAtUtc] IS NOT NULL)
                    THROW 51000, 'La reversión eliminaría las marcas de ocultación de los avisos.', 1;
                """);

            migrationBuilder.DropColumn(
                name: "HiddenAtUtc",
                table: "Notifications");
        }
    }
}
