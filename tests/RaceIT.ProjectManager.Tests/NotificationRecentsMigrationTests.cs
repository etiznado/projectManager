using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class NotificationRecentsMigrationTests
{
    [Fact]
    public void Hiding_adds_one_nullable_timestamp_and_guards_rollback_without_backfill()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat049OfflineOnly;Integrated Security=True;Encrypt=True").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations["20261219205753_NotificationRecents"], db.Database.ProviderName!);
        var add = Assert.IsType<AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal(("Notifications", "HiddenAtUtc", "datetime2"), (add.Table, add.Name, add.ColumnType));
        Assert.True(add.IsNullable);
        Assert.Null(add.DefaultValue);
        Assert.Null(add.DefaultValueSql);
        Assert.Contains("[HiddenAtUtc] IS NOT NULL", Assert.IsType<SqlOperation>(migration.DownOperations[0]).Sql);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
