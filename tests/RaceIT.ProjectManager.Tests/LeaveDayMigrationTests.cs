using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Tests;

public sealed class LeaveDayMigrationTests
{
    [Fact]
    public void Movement_note_is_nullable_and_rollback_requires_preserving_stored_notes()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat057OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations["20261231204316_LeaveDayMovementNotes"],
            "Microsoft.EntityFrameworkCore.SqlServer");

        var column = Assert.IsType<AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal(("LeaveDayMovements", "Note", "nvarchar(2000)"), (column.Table, column.Name, column.ColumnType));
        Assert.True(column.IsNullable);
        Assert.Null(column.DefaultValue);
        Assert.Null(column.DefaultValueSql);
        Assert.Collection(migration.DownOperations,
            operation => Assert.Contains("WHERE [Note] IS NOT NULL", Assert.IsType<SqlOperation>(operation).Sql),
            operation =>
            {
                var drop = Assert.IsType<DropColumnOperation>(operation);
                Assert.Equal((column.Table, column.Name), (drop.Table, drop.Name));
            });
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Credit_references_widen_and_absence_positions_are_nullable_with_safe_rollback()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat049OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        const string provider = "Microsoft.EntityFrameworkCore.SqlServer";
        var migrations = db.GetService<IMigrationsAssembly>();
        var credit = migrations.CreateMigration(migrations.Migrations["20261219201427_LeaveCreditNotifications"], provider);
        var target = Assert.IsType<AlterColumnOperation>(Assert.Single(credit.UpOperations));
        Assert.Equal(("Notifications", "TargetId", "bigint"), (target.Table, target.Name, target.ColumnType));
        Assert.Equal("int", target.OldColumn.ColumnType);
        Assert.Contains("[Kind] = 10 OR [TargetId] NOT BETWEEN", Assert.IsType<SqlOperation>(credit.DownOperations[0]).Sql);

        var position = migrations.CreateMigration(migrations.Migrations["20261219201744_WeeklyAbsenceStartMinutes"], provider);
        Assert.Collection(position.UpOperations,
            operation =>
            {
                var column = Assert.IsType<AddColumnOperation>(operation);
                Assert.Equal(("WeekAbsences", "ScheduledStartMinutes"), (column.Table, column.Name));
                Assert.True(column.IsNullable);
                Assert.Null(column.DefaultValue);
            },
            operation => Assert.Contains("[ScheduledStartMinutes] % 15 = 0",
                Assert.IsType<AddCheckConstraintOperation>(operation).Sql));
        Assert.Contains("[ScheduledStartMinutes] IS NOT NULL", Assert.IsType<SqlOperation>(position.DownOperations[0]).Sql);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Group_migration_assigns_independent_keys_and_preserves_day_blocks_and_links()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat047OfflineOnly;Integrated Security=True;Encrypt=True")
            .AddInterceptors(new RejectConnection()).Options);
        const string current = "20261216015313_GroupWeeklyAbsenceRequests";
        var migrations = db.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations[current], "Microsoft.EntityFrameworkCore.SqlServer");
        Assert.Collection(migration.UpOperations,
            op => Assert.Equal("IX_WeekAbsences_PersonId_Date", Assert.IsType<DropIndexOperation>(op).Name),
            op =>
            {
                var column = Assert.IsType<AddColumnOperation>(op);
                Assert.Equal("RequestGroupId", column.Name);
                Assert.Equal(typeof(Guid), column.ClrType);
                Assert.False(column.IsNullable);
                Assert.Equal("NEWID()", column.DefaultValueSql);
            },
            op =>
            {
                var index = Assert.IsType<CreateIndexOperation>(op);
                Assert.Equal(new[] { "PersonId", "Date" }, index.Columns);
                Assert.False(index.IsUnique);
                Assert.Equal("[Status] IN (0, 1)", index.Filter);
            },
            op =>
            {
                var index = Assert.IsType<CreateIndexOperation>(op);
                Assert.Equal(new[] { "RequestGroupId", "Date" }, index.Columns);
                Assert.True(index.IsUnique);
            });
        var guard = Assert.IsType<SqlOperation>(migration.DownOperations[0]);
        Assert.Contains("GROUP BY [RequestGroupId]", guard.Sql);
        Assert.Contains("GROUP BY [PersonId], [Date]", guard.Sql);
        Assert.Contains("THROW 50000", guard.Sql);
        Assert.False(db.Database.HasPendingModelChanges());
    }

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

        // A migration designer describes its own branch; the combined model is compared with the snapshot.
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
