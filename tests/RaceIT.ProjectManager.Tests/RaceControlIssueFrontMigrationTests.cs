using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class RaceControlIssueFrontMigrationTests
{
    [Fact]
    public void Downgrade_guards_linked_cards_before_removing_their_issue_identity()
    {
        const string provider = "Microsoft.EntityFrameworkCore.SqlServer";
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineOnly;Integrated Security=True;Encrypt=True").Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations["20261130161318_RaceControlIssueFronts"], provider);

        var guard = Assert.IsType<SqlOperation>(migration.DownOperations[0]);
        Assert.Contains("IF EXISTS (SELECT 1 FROM [OpenFronts] WHERE [GitHubIssueNumber] IS NOT NULL)", guard.Sql);
        Assert.Contains("THROW 50000", guard.Sql);
        Assert.Contains(migration.DownOperations.OfType<DropColumnOperation>(), column => column.Name == "GitHubIssueNumber");
    }
}
