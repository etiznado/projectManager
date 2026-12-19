using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class InAppNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MentionData",
                table: "OpenFrontComments",
                type: "nvarchar(max)",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReplyToId",
                table: "OpenFrontComments",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MentionData",
                table: "ActivityComments",
                type: "nvarchar(max)",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReplyToId",
                table: "ActivityComments",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Notifications",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RecipientId = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    TargetId = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ReadAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Notifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Notifications_People_RecipientId",
                        column: x => x.RecipientId,
                        principalTable: "People",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_RecipientId_Id",
                table: "Notifications",
                columns: new[] { "RecipientId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_RecipientId_ReadAtUtc",
                table: "Notifications",
                columns: new[] { "RecipientId", "ReadAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [Notifications])
                   OR EXISTS (SELECT 1 FROM [OpenFrontComments] WHERE [MentionData] IS NOT NULL OR [ReplyToId] IS NOT NULL)
                   OR EXISTS (SELECT 1 FROM [ActivityComments] WHERE [MentionData] IS NOT NULL OR [ReplyToId] IS NOT NULL)
                    THROW 50000, 'La reversión eliminaría datos de notificaciones o hilos de comentarios.', 1;
                """);

            migrationBuilder.DropTable(
                name: "Notifications");

            migrationBuilder.DropColumn(
                name: "MentionData",
                table: "OpenFrontComments");

            migrationBuilder.DropColumn(
                name: "ReplyToId",
                table: "OpenFrontComments");

            migrationBuilder.DropColumn(
                name: "MentionData",
                table: "ActivityComments");

            migrationBuilder.DropColumn(
                name: "ReplyToId",
                table: "ActivityComments");
        }
    }
}
