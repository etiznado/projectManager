using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Tests;

public sealed class OpenFrontCollaborationMigrationTests
{
    [Fact]
    public void Collaboration_migration_adds_only_its_tables_and_indexes_and_model_is_aligned()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineModelOnly;Integrated Security=True;Encrypt=True").Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var revision = Assert.Single(assembly.Migrations, entry => entry.Key.EndsWith("_OpenFrontCollaboration", StringComparison.Ordinal));
        var migration = assembly.CreateMigration(revision.Value, "Microsoft.EntityFrameworkCore.SqlServer");

        Assert.All(migration.UpOperations, operation => Assert.True(operation is CreateTableOperation or CreateIndexOperation));
        var tables = migration.UpOperations.OfType<CreateTableOperation>().ToDictionary(table => table.Name);
        Assert.Equal(new[] { "OpenFrontCollaborators", "OpenFrontComments" }, tables.Keys.Order());
        Assert.Equal(new[] { "OpenFrontId", "PersonId" }, tables["OpenFrontCollaborators"].PrimaryKey!.Columns);
        Assert.Equal(OpenFrontComment.MaxBodyLength, tables["OpenFrontComments"].Columns.Single(column => column.Name == "Body").MaxLength);
        Assert.All(tables.Values, table => Assert.Equal(new[] { "OpenFronts", "People" }, table.ForeignKeys.Select(key => key.PrincipalTable).Order()));
        Assert.Equal(tables.Keys.Order(), migration.DownOperations.Select(operation => Assert.IsType<DropTableOperation>(operation).Name).Order());
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
