using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Tests;

public sealed class TemplateDistributionMigrationTests
{
    [Fact]
    public void Schema_adds_only_nullable_distribution_pair_and_check_with_protected_rollback()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations["20261127061945_TemplateItemDistribution"], "Microsoft.EntityFrameworkCore.SqlServer");
        AssertDelta(migration.UpOperations);
        var previous = assembly.CreateMigration(assembly.Migrations["20261127045430_WeeklyDistributionDrafts"], "Microsoft.EntityFrameworkCore.SqlServer");
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var before = initializer.Initialize(previous.TargetModel, designTime: true);
        var after = initializer.Initialize(migration.TargetModel, designTime: true);
        AssertDelta(db.GetService<IMigrationsModelDiffer>().GetDifferences(before.GetRelationalModel(), after.GetRelationalModel()));
        Assert.False(db.Database.HasPendingModelChanges());
        var item = after.FindEntityType("RaceIT.ProjectManager.Domain.TemplateItem")!;
        Assert.True(item.FindProperty("DistributionDaysMask")!.IsNullable);
        var hours = item.FindProperty("DistributionHoursPerDay")!;
        Assert.True(hours.IsNullable);
        Assert.Equal(10, hours.GetPrecision());
        Assert.Equal(2, hours.GetScale());
        Assert.Equal(4, migration.DownOperations.Count);
        var guard = Assert.IsType<SqlOperation>(migration.DownOperations[0]);
        Assert.Contains("WHERE [DistributionDaysMask] IS NOT NULL OR [DistributionHoursPerDay] IS NOT NULL", guard.Sql);
        Assert.Contains("THROW 50000", guard.Sql);
        Assert.IsType<DropCheckConstraintOperation>(migration.DownOperations[1]);
        Assert.Equal(new[] { "DistributionDaysMask", "DistributionHoursPerDay" }, migration.DownOperations.OfType<DropColumnOperation>().Select(c => c.Name));
    }

    [Theory]
    [InlineData(null, .25)]
    [InlineData(1, null)]
    [InlineData(0, .25)]
    [InlineData(128, .25)]
    public async Task Database_check_rejects_incomplete_pairs_and_invalid_masks(int? mask, double? hours)
    {
        // SQLite stores decimals as TEXT, so its numeric check semantics differ from
        // SQL Server's decimal(10,2). Zero/negative hours are covered through the service
        // and the SQL Server check definition above; this fixture covers null pairs/masks.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Templates.Add(new Template
        {
            Name = "Invalid synthetic template", Items = [new TemplateItem
            {
                Title = "Item", EstimatedHours = 8m, Order = 1,
                DistributionDaysMask = mask, DistributionHoursPerDay = hours is null ? null : (decimal)hours.Value
            }]
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Templates.ToListAsync());
        Assert.Empty(await db.TemplateItems.ToListAsync());
    }

    private static void AssertDelta(IReadOnlyList<MigrationOperation> operations)
    {
        Assert.Equal(3, operations.Count);
        var columns = operations.OfType<AddColumnOperation>().ToList();
        Assert.Equal(2, columns.Count);
        Assert.All(columns, c =>
        {
            Assert.Equal("TemplateItems", c.Table);
            Assert.True(c.IsNullable);
            Assert.Null(c.DefaultValue);
            Assert.Null(c.DefaultValueSql);
        });
        Assert.Equal("int", columns.Single(c => c.Name == "DistributionDaysMask").ColumnType);
        Assert.Equal("decimal(10,2)", columns.Single(c => c.Name == "DistributionHoursPerDay").ColumnType);
        var constraint = Assert.Single(operations.OfType<AddCheckConstraintOperation>());
        Assert.Equal("TemplateItems", constraint.Table);
        Assert.Equal("CK_TemplateItem_Distribution", constraint.Name);
        Assert.Contains("[DistributionDaysMask] IS NULL AND [DistributionHoursPerDay] IS NULL", constraint.Sql);
        Assert.Contains("[DistributionDaysMask] IS NOT NULL AND [DistributionHoursPerDay] IS NOT NULL", constraint.Sql);
        Assert.Contains("[DistributionDaysMask] >= 1 AND [DistributionDaysMask] <= 127", constraint.Sql);
        Assert.Contains("[DistributionHoursPerDay] > 0", constraint.Sql);
    }

    private sealed class RejectConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
            => throw new InvalidOperationException("Template migration checks must stay offline.");
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Template migration checks must stay offline.");
    }
}
