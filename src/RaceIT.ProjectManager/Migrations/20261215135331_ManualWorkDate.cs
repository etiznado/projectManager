using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class ManualWorkDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "ManualWorkDate",
                table: "WorkRecords",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [WorkRecords] WHERE [ManualWorkDate] IS NOT NULL)
                    THROW 50000, 'Cannot roll back manual work dates while dated records exist.', 1;
                """);

            migrationBuilder.DropColumn(
                name: "ManualWorkDate",
                table: "WorkRecords");
        }
    }
}
