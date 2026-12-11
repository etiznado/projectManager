using System.Security.Claims;
using ImageMagick;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class ActivityCollaborationTests
{
    [Fact]
    public async Task Owner_can_add_and_edit_and_moderator_can_manage_other_users_content()
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = fixture.As(101);
        var moderator = fixture.As(102);

        await owner.AddCommentAsync(1001, " Borrador ");
        await owner.AddPhotoAsync(1001, Png(80, 60));
        var first = await owner.GetAsync(1001);
        var original = Assert.Single(first.Comments);
        var originalPhoto = Assert.Single(first.Photos);
        Assert.True(original.CanEdit);
        Assert.True(originalPhoto.CanDelete);

        await owner.EditCommentAsync(1001, original.Id, "Editado");
        Assert.Equal("Editado", Assert.Single((await owner.GetAsync(1001)).Comments).Body);

        await moderator.AddCommentAsync(1001, "Nota de administración");
        await moderator.AddPhotoAsync(1001, Png(40, 30));
        await moderator.EditCommentAsync(1001, original.Id, "Moderado");
        await moderator.DeletePhotoAsync(1001, originalPhoto.Id);

        var updated = await owner.GetAsync(1001);
        Assert.Collection(updated.Comments,
            comment =>
            {
                Assert.Equal("Mar Admin", comment.Author);
                Assert.False(comment.CanEdit);
            },
            comment =>
            {
                Assert.Equal(original.CreatedAtUtc, comment.CreatedAtUtc);
                Assert.Equal("Sol Dueña", comment.Author);
                Assert.Equal("Moderado", comment.Body);
            });
        var photo = Assert.Single(updated.Photos);
        Assert.Equal("Mar Admin", photo.Uploader);
        Assert.False(photo.CanDelete);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.EditCommentAsync(1001, updated.Comments[0].Id, "Intruso"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.DeletePhotoAsync(1001, photo.Id));
        Assert.Equal("Nota de administración", (await owner.GetAsync(1001)).Comments[0].Body);
        Assert.Equal(photo.Id, Assert.Single((await owner.GetAsync(1001)).Photos).Id);
    }

    [Fact]
    public async Task Sessions_must_be_active_and_content_must_belong_to_the_activity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = fixture.As(101);
        var moderator = fixture.As(102);
        await owner.AddCommentAsync(1001, "Comentario");
        await owner.AddPhotoAsync(1001, Png(32, 48));
        var detail = await owner.GetAsync(1001);
        var comment = Assert.Single(detail.Comments);
        var photo = Assert.Single(detail.Photos);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.GetAsync(1002));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.As(103).GetAsync(1001));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.As(null).AddCommentAsync(1001, "Sin sesión"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => moderator.EditCommentAsync(1002, comment.Id, "Otra actividad"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => moderator.DeletePhotoAsync(1002, photo.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => moderator.GetPhotoAsync(1002, photo.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => owner.AddPhotoAsync(1001, "<svg/>"u8.ToArray()));
        await Assert.ThrowsAsync<ArgumentException>(() => owner.AddCommentAsync(1001, " "));
        Assert.Equal(photo.Id, Assert.Single((await owner.GetAsync(1001)).Photos).Id);
    }

    [Theory]
    [InlineData(2400, 1600, 1200, 800)]
    [InlineData(1600, 2400, 800, 1200)]
    [InlineData(800, 600, 800, 600)]
    [InlineData(1210, 1, 1200, 1)]
    public async Task Stored_photo_preserves_aspect_ratio_and_owner_can_delete(uint width, uint height, uint expectedWidth, uint expectedHeight)
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = fixture.As(101);
        await owner.AddPhotoAsync(1001, Png(width, height));

        var photo = Assert.Single((await owner.GetAsync(1001)).Photos);
        using var thumbnail = new MagickImage(photo.Thumbnail);
        Assert.InRange(Math.Max(thumbnail.Width, thumbnail.Height), 1u, 240u);
        using var image = new MagickImage(await owner.GetPhotoAsync(1001, photo.Id));
        Assert.Equal(MagickFormat.WebP, image.Format);
        Assert.Equal((expectedWidth, expectedHeight), (image.Width, image.Height));

        await owner.DeletePhotoAsync(1001, photo.Id);
        Assert.Empty((await owner.GetAsync(1001)).Photos);
    }

    [Fact]
    public void Migration_adds_only_collaboration_tables_and_protects_rollback()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat039OfflineOnly;Integrated Security=True;Encrypt=True").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        const string id = "20261210142327_ActivityCollaboration";
        var revision = migrations.CreateMigration(migrations.Migrations[id], "Microsoft.EntityFrameworkCore.SqlServer");
        var tables = revision.UpOperations.OfType<CreateTableOperation>().ToArray();
        Assert.Equal(new[] { "ActivityComments", "ActivityPhotos" }, tables.Select(x => x.Name));
        Assert.Equal(4000, tables[0].Columns.Single(x => x.Name == "Body").MaxLength);
        Assert.All(revision.UpOperations, operation => Assert.True(operation is CreateTableOperation or CreateIndexOperation));
        Assert.All(tables, table => Assert.Equal(2, table.ForeignKeys.Count));
        Assert.Contains("IF EXISTS", Assert.IsType<SqlOperation>(revision.DownOperations[0]).Sql);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static byte[] Png(uint width, uint height)
    {
        using var image = new MagickImage(MagickColors.CornflowerBlue, width, height);
        return image.ToByteArray(MagickFormat.Png);
    }

    private sealed class Fixture(SqliteConnection connection, DbContextOptions<ProjectManagerDbContext> options)
        : IDbContextFactory<ProjectManagerDbContext>, IAsyncDisposable
    {
        public ProjectManagerDbContext CreateDbContext() => new(options);
        public ValueTask DisposeAsync() => connection.DisposeAsync();

        public ActivityCollaborationService As(int? id) => new(this, new WorkAccess(new Session(id), this));

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection, new DbContextOptionsBuilder<ProjectManagerDbContext>()
                .UseSqlite(connection).Options);
            await using var db = fixture.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(
                new Person { Id = 101, Name = "Sol Dueña" },
                new Person { Id = 102, Name = "Mar Admin", Role = PersonRole.Admin },
                new Person { Id = 103, Name = "Cuenta inactiva", IsActive = false });
            db.Activities.AddRange(
                new Activity { Id = 1001, Title = "Propia", PersonId = 101 },
                new Activity { Id = 1002, Title = "Ajena", PersonId = 102 });
            await db.SaveChangesAsync();
            return fixture;
        }
    }

    private sealed class Session(int? id) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(id is int personId
                ? new ClaimsIdentity([new Claim("PersonId", personId.ToString()), new Claim("auth_source", "selector")], "Cookies")
                : new ClaimsIdentity())));
    }
}