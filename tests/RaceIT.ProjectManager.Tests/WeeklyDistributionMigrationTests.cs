using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyDistributionMigrationTests
{
    [Fact]
    public void Schema_delta_preserves_old_blocks_and_indexes_and_rollback_refuses_information_loss()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations["20261126232800_WeeklyDistributionAndArchivedFronts"], "Microsoft.EntityFrameworkCore.SqlServer");
        AssertDelta(migration.UpOperations);
        var previous = assembly.CreateMigration(assembly.Migrations["20261126182000_ProjectEstimatedDate"], "Microsoft.EntityFrameworkCore.SqlServer");
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var before = initializer.Initialize(previous.TargetModel, designTime: true);
        var after = initializer.Initialize(migration.TargetModel, designTime: true);
        AssertDelta(db.GetService<IMigrationsModelDiffer>().GetDifferences(before.GetRelationalModel(), after.GetRelationalModel()));
        Assert.False(db.Database.HasPendingModelChanges());
        var guard = Assert.IsType<SqlOperation>(migration.DownOperations[0]);
        Assert.Contains("[ScheduledDate] IS NOT NULL", guard.Sql);
        Assert.Contains("[Status] = 3", guard.Sql);
        Assert.Contains("THROW 50000", guard.Sql);
        Assert.DoesNotContain(migration.UpOperations, o => o is InsertDataOperation or UpdateDataOperation or DeleteDataOperation or DropColumnOperation or DropTableOperation or DropIndexOperation);
        var plan = after.FindEntityType("RaceIT.ProjectManager.Domain.PlanBlock")!;
        Assert.Contains(plan.GetIndexes(), i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "WeeklyPlanId" }));
    }

    private static void AssertDelta(IReadOnlyList<MigrationOperation> operations)
    {
        Assert.Equal(4, operations.Count);
        var column = Assert.Single(operations.OfType<AddColumnOperation>());
        Assert.Equal("PlanBlocks", column.Table);
        Assert.Equal("ScheduledDate", column.Name);
        Assert.Equal("date", column.ColumnType);
        Assert.True(column.IsNullable);
        var index = Assert.Single(operations.OfType<CreateIndexOperation>());
        Assert.True(index.IsUnique);
        Assert.Equal(new[] { "WeeklyPlanId", "ActivityId", "ScheduledDate" }, index.Columns);
        Assert.Equal("[ScheduledDate] IS NOT NULL", index.Filter);
        Assert.Equal("CK_OpenFront_Status", Assert.Single(operations.OfType<DropCheckConstraintOperation>()).Name);
        Assert.Equal("[Status] >= 0 AND [Status] <= 3", Assert.Single(operations.OfType<AddCheckConstraintOperation>()).Sql);
    }

    private sealed class RejectConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
            => throw new InvalidOperationException("Schema checks must stay offline.");
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Schema checks must stay offline.");
    }
}
