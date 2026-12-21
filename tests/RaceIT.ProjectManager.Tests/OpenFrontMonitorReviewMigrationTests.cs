using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class OpenFrontMonitorReviewMigrationTests
{
    [Fact]
    public void Monitor_review_migration_adds_one_optional_column_without_changing_existing_rows()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineModelOnly;Integrated Security=True;Encrypt=True").Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var revision = Assert.Single(assembly.Migrations, entry => entry.Key.EndsWith("_OpenFrontMonitorReview", StringComparison.Ordinal));
        var migration = assembly.CreateMigration(revision.Value, "Microsoft.EntityFrameworkCore.SqlServer");
        var column = Assert.IsType<AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal("OpenFronts", column.Table);
        Assert.Equal("LastMonitorReviewAtUtc", column.Name);
        Assert.Equal("datetimeoffset", column.ColumnType);
        Assert.True(column.IsNullable);
        Assert.Null(column.DefaultValue);
        Assert.Null(column.DefaultValueSql);
        Assert.Null(column.ComputedColumnSql);

        var rollback = Assert.IsType<DropColumnOperation>(Assert.Single(migration.DownOperations));
        Assert.Equal(column.Name, rollback.Name);
        Assert.Equal(column.Table, rollback.Table);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
