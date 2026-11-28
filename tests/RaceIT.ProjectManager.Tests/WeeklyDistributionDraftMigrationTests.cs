using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyDistributionDraftMigrationTests
{
    [Fact]
    public void Draft_schema_is_additive_with_unique_owner_activity_week_and_protected_rollback()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations["20261127045430_WeeklyDistributionDrafts"], "Microsoft.EntityFrameworkCore.SqlServer");
        AssertDelta(migration.UpOperations);
        var previous = assembly.CreateMigration(assembly.Migrations["20261126232800_WeeklyDistributionAndArchivedFronts"], "Microsoft.EntityFrameworkCore.SqlServer");
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var before = initializer.Initialize(previous.TargetModel, designTime: true);
        var after = initializer.Initialize(migration.TargetModel, designTime: true);
        AssertDelta(db.GetService<IMigrationsModelDiffer>().GetDifferences(before.GetRelationalModel(), after.GetRelationalModel()));
        Assert.False(db.Database.HasPendingModelChanges());
        var guard = Assert.IsType<SqlOperation>(migration.DownOperations[0]);
        Assert.Contains("IF EXISTS (SELECT 1 FROM [WeeklyDistributionDrafts])", guard.Sql);
        Assert.Contains("THROW 50000", guard.Sql);
        Assert.Equal("WeeklyDistributionDrafts", Assert.IsType<DropTableOperation>(migration.DownOperations[1]).Name);
        var draft = after.FindEntityType("RaceIT.ProjectManager.Domain.WeeklyDistributionDraft")!;
        Assert.True(draft.FindProperty("Revision")!.IsConcurrencyToken);
        Assert.Equal(10, draft.FindProperty("HoursPerDay")!.GetPrecision());
        Assert.Equal(2, draft.FindProperty("HoursPerDay")!.GetScale());
    }

    private static void AssertDelta(IReadOnlyList<MigrationOperation> operations)
    {
        Assert.Equal(2, operations.Count);
        var table = Assert.Single(operations.OfType<CreateTableOperation>());
        Assert.Equal("WeeklyDistributionDrafts", table.Name);
        Assert.Equal(new[] { "PersonId", "ActivityId", "WeekStart" }, table.PrimaryKey!.Columns);
        Assert.Equal(6, table.Columns.Count);
        Assert.Equal("date", table.Columns.Single(c => c.Name == "WeekStart").ColumnType);
        Assert.Equal("decimal(10,2)", table.Columns.Single(c => c.Name == "HoursPerDay").ColumnType);
        Assert.Equal(3, table.CheckConstraints.Count);
        Assert.Equal(2, table.ForeignKeys.Count);
        Assert.All(table.ForeignKeys, fk => Assert.Equal(ReferentialAction.NoAction, fk.OnDelete));
        Assert.Equal("WeeklyDistributionDrafts", Assert.Single(operations.OfType<CreateIndexOperation>()).Table);
        Assert.DoesNotContain(operations, operation => operation is InsertDataOperation or UpdateDataOperation or DeleteDataOperation or DropColumnOperation or DropTableOperation or DropIndexOperation);
    }

    private sealed class RejectConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
            => throw new InvalidOperationException("Draft migration checks must stay offline.");
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Draft migration checks must stay offline.");
    }
}
