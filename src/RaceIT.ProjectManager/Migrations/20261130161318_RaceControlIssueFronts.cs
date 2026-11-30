using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RaceIT.ProjectManager.Migrations
{
    /// <inheritdoc />
    public partial class RaceControlIssueFronts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GitHubIssueNumber",
                table: "OpenFronts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GitHubRepository",
                table: "OpenFronts",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RaceControlPhase",
                table: "OpenFronts",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpenFronts_PersonId_GitHubRepository_GitHubIssueNumber",
                table: "OpenFronts",
                columns: new[] { "PersonId", "GitHubRepository", "GitHubIssueNumber" },
                unique: true,
                filter: "[GitHubRepository] IS NOT NULL AND [GitHubIssueNumber] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OpenFront_RaceControlIssue",
                table: "OpenFronts",
                sql: "([GitHubRepository] IS NULL AND [GitHubIssueNumber] IS NULL AND [RaceControlPhase] IS NULL) OR ([GitHubRepository] IS NOT NULL AND [GitHubIssueNumber] IS NOT NULL AND [GitHubIssueNumber] > 0 AND [RaceControlPhase] IS NOT NULL AND [RaceControlPhase] BETWEEN 0 AND 2)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [OpenFronts] WHERE [GitHubIssueNumber] IS NOT NULL)
                    THROW 50000, 'Rollback requires an explicitly reviewed treatment of tracked Race Control issues.', 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_OpenFronts_PersonId_GitHubRepository_GitHubIssueNumber",
                table: "OpenFronts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OpenFront_RaceControlIssue",
                table: "OpenFronts");

            migrationBuilder.DropColumn(
                name: "GitHubIssueNumber",
                table: "OpenFronts");

            migrationBuilder.DropColumn(
                name: "GitHubRepository",
                table: "OpenFronts");

            migrationBuilder.DropColumn(
                name: "RaceControlPhase",
                table: "OpenFronts");
        }
    }
}
