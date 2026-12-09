using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class LeaveDayMigrationTests
{
    [Fact]
    public void SqlServer_migration_is_additive_and_rollback_protects_existing_movements()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat036OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        const string provider = "Microsoft.EntityFrameworkCore.SqlServer";
        var migrations = db.GetService<IMigrationsAssembly>();
        const string current = "20261209131143_LeaveDayMovements";
        var previous = migrations.Migrations.Keys.Last(key => string.CompareOrdinal(key, current) < 0);
        var migration = migrations.CreateMigration(migrations.Migrations[current], provider);

        AssertDelta(migration.UpOperations);
        var previousMigration = migrations.CreateMigration(migrations.Migrations[previous], provider);
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var target = initializer.Initialize(migration.TargetModel, designTime: true);
        var previousTarget = initializer.Initialize(previousMigration.TargetModel, designTime: true);
        var differ = db.GetService<IMigrationsModelDiffer>();
        AssertDelta(differ.GetDifferences(previousTarget.GetRelationalModel(), target.GetRelationalModel()));

        var currentModel = db.GetService<IDesignTimeModel>().Model;
        var latestMigration = migrations.CreateMigration(migrations.Migrations.Last().Value, provider);
        var latestTarget = initializer.Initialize(latestMigration.TargetModel, designTime: true);
        Assert.Empty(differ.GetDifferences(latestTarget.GetRelationalModel(), currentModel.GetRelationalModel()));
        Assert.False(db.Database.HasPendingModelChanges());

        Assert.Collection(migration.DownOperations,
            operation => Assert.Contains("IF EXISTS (SELECT 1 FROM [LeaveDayMovements])", Assert.IsType<SqlOperation>(operation).Sql),
            operation => Assert.Equal("LeaveDayMovements", Assert.IsType<DropTableOperation>(operation).Name));
        var rollback = db.GetService<IMigrator>().GenerateScript(current, previous);
        Assert.Contains("THROW 50000", rollback);
        Assert.True(rollback.IndexOf("THROW 50000", StringComparison.Ordinal) <
            rollback.IndexOf("DROP TABLE [LeaveDayMovements]", StringComparison.Ordinal));
    }

    private static void AssertDelta(IReadOnlyList<MigrationOperation> operations)
    {
        Assert.Equal(3, operations.Count);
        var table = Assert.Single(operations.OfType<CreateTableOperation>());
        Assert.Equal("LeaveDayMovements", table.Name);
        Assert.Equal("decimal(10,2)", table.Columns.Single(column => column.Name == "Days").ColumnType);
        Assert.Equal("Latin1_General_100_BIN2", table.Columns.Single(column => column.Name == "RaceReferenceKey").Collation);
        var foreignKey = Assert.Single(table.ForeignKeys);
        Assert.Equal("People", foreignKey.PrincipalTable);
        Assert.Equal(ReferentialAction.NoAction, foreignKey.OnDelete);
        Assert.Equal(5, table.CheckConstraints.Count);
        Assert.Contains(table.CheckConstraints, check => check.Name == "CK_LeaveDayMovement_RaceWeekend");

        var indexes = operations.OfType<CreateIndexOperation>().ToList();
        var race = Assert.Single(indexes, index => index.IsUnique);
        Assert.Equal(new[] { "PersonId", "RaceReferenceKey" }, race.Columns);
        Assert.Equal("[RaceReferenceKey] IS NOT NULL", race.Filter);
        var history = Assert.Single(indexes, index => !index.IsUnique);
        Assert.Equal(new[] { "PersonId", "RecordedAtUtc", "Id" }, history.Columns);
        Assert.Equal(new[] { false, true, true }, history.IsDescending);
    }

    private sealed class RejectConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
            => throw new InvalidOperationException("Migration verification must stay offline.");
    }
}
