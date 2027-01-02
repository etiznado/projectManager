using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class ActivityCollaborationService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null)
{
    public sealed record Comment(int Id, string Author, DateTime CreatedAtUtc, string Body, bool CanEdit, int? ReplyToId);
    public sealed record Photo(int Id, string Uploader, bool CanDelete, byte[] Thumbnail);
    public sealed record Detail(IReadOnlyList<Comment> Comments, IReadOnlyList<Photo> Photos);
    internal sealed record PhotoSummary(int Id, string Uploader, bool CanDelete);

    public async Task<Detail> GetAsync(int activityId, CancellationToken cancellationToken = default)
    {
        var actor = await GetActorAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);

        var comments = await Comments(db, activityId, actor).ToListAsync(cancellationToken);
        var photos = await Photos(db, activityId)
            .Select(x => new Photo(x.Id, x.Uploader.Name, actor.Admin || x.UploaderId == actor.Id, x.Thumbnail))
            .ToListAsync(cancellationToken);
        return new(comments, photos);
    }

    internal Task<List<Comment>> ListCommentsForJarvisAsync(int activityId, CancellationToken cancellationToken) =>
        ReadForJarvisAsync(activityId, (db, actor) => Comments(db, activityId, actor).ToListAsync(cancellationToken), cancellationToken);

    internal Task<List<PhotoSummary>> ListPhotosForJarvisAsync(int activityId, CancellationToken cancellationToken) =>
        ReadForJarvisAsync(activityId, (db, actor) => Photos(db, activityId)
            .Select(x => new PhotoSummary(x.Id, x.Uploader.Name, actor.Admin || x.UploaderId == actor.Id))
            .ToListAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<MentionOption>> MentionOptionsAsync(int activityId, CancellationToken cancellationToken = default)
    {
        var actor = await GetActorAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        return await CommentMentions.OptionsAsync(CommentMentions.ActivityPeople(db, activityId).Where(x => x.Id != actor.Id),
            db, mobileProfile, cancellationToken);
    }

    public Task AddCommentAsync(int activityId, string body, CancellationToken cancellationToken = default) =>
        AddCommentAsync(activityId, body, [], null, cancellationToken);

    public async Task AddCommentAsync(int activityId, string body, IReadOnlyCollection<int> mentions, int? replyToId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var actor = await GetActorAsync(db, cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        var text = Normalize(body);
        var options = mentions.Count == 0 && replyToId is null ? [] :
            await CommentMentions.OptionsAsync(CommentMentions.ActivityPeople(db, activityId), db, mobileProfile, cancellationToken);
        var draft = CommentMentions.ResolveDraft(text, mentions, options);
        var recipients = draft.Mentions.Select(x => x.Id).ToList();
        if (replyToId is int parentId)
        {
            var parent = await db.ActivityComments.AsNoTracking().SingleOrDefaultAsync(
                x => x.ActivityId == activityId && x.Id == parentId, cancellationToken)
                ?? throw new ArgumentException("El comentario de origen ya no está disponible.");
            if (options.Any(x => x.Id == parent.AuthorId) &&
                CommentMentions.Read(parent.MentionData).Any(x => x.Id == actor.Id))
                recipients.Add(parent.AuthorId);
        }
        var comment = new ActivityComment
        {
            ActivityId = activityId, AuthorId = actor.Id, CreatedAtUtc = DateTime.UtcNow, Body = Normalize(draft.Body),
            ReplyToId = replyToId, MentionData = CommentMentions.Store(draft.Mentions)
        };
        db.ActivityComments.Add(comment);
        await db.SaveChangesAsync(cancellationToken);
        NotificationService.Add(db, actor.Id, recipients, NotificationKind.ActivityComment, comment.Id);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task EditCommentAsync(int activityId, int commentId, string body, CancellationToken cancellationToken = default)
    {
        var actor = await GetActorAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        var comment = await db.ActivityComments.SingleOrDefaultAsync(
            x => x.ActivityId == activityId && x.Id == commentId && (actor.Admin || x.AuthorId == actor.Id), cancellationToken)
            ?? throw new UnauthorizedAccessException("No puedes editar este comentario.");
        comment.Body = Normalize(body);
        comment.MentionData = CommentMentions.Retain(comment.Body, comment.MentionData);
        await db.SaveChangesAsync(cancellationToken);
    }

    internal async Task AuthorizeUploadAsync(int activityId, CancellationToken cancellationToken)
    {
        var actor = await GetActorAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
    }

    public async Task AddPhotoAsync(int activityId, byte[] upload, CancellationToken cancellationToken = default)
    {
        var actor = await GetActorAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        var photo = ActivityPhotoProcessor.Process(upload);
        cancellationToken.ThrowIfCancellationRequested();
        await using var transaction = access.JarvisRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        actor = await GetActorAsync(db, cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        db.ActivityPhotos.Add(new()
        {
            ActivityId = activityId, UploaderId = actor.Id, CreatedAtUtc = DateTime.UtcNow,
            Width = photo.Width, Height = photo.Height, Image = photo.Image, Thumbnail = photo.Thumbnail
        });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public async Task<byte[]> GetPhotoAsync(int activityId, int photoId, CancellationToken cancellationToken = default)
    {
        var actor = await GetActorAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        return await PhotoBytesAsync(db, activityId, photoId, cancellationToken)
            ?? throw new InvalidOperationException("La foto ya no está disponible.");
    }

    internal Task<byte[]> GetPhotoForJarvisAsync(int activityId, int photoId, CancellationToken cancellationToken) =>
        ReadForJarvisAsync(activityId, async (db, _) => await PhotoBytesAsync(db, activityId, photoId, cancellationToken)
            ?? throw new KeyNotFoundException(), cancellationToken);

    public async Task DeletePhotoAsync(int activityId, int photoId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = access.JarvisRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var actor = await GetActorAsync(db, cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        var photo = await db.ActivityPhotos.SingleOrDefaultAsync(
            x => x.ActivityId == activityId && x.Id == photoId && (actor.Admin || x.UploaderId == actor.Id), cancellationToken)
            ?? throw new UnauthorizedAccessException("No puedes borrar esta foto.");
        db.ActivityPhotos.Remove(photo);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    private async Task<T> ReadForJarvisAsync<T>(int activityId,
        Func<ProjectManagerDbContext, (int Id, bool Admin), Task<T>> read, CancellationToken cancellationToken)
    {
        if (access.JarvisRequest is null) throw new UnauthorizedAccessException();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var actor = await GetActorAsync(db, cancellationToken);
        await RequireActivityAsync(db, actor, activityId, cancellationToken);
        return await read(db, actor);
    }

    private static IQueryable<Comment> Comments(ProjectManagerDbContext db, int activityId, (int Id, bool Admin) actor) =>
        db.ActivityComments.AsNoTracking().Where(x => x.ActivityId == activityId).OrderByDescending(x => x.Id)
            .Select(x => new Comment(x.Id, x.Author.Name, x.CreatedAtUtc, x.Body, actor.Admin || x.AuthorId == actor.Id, x.ReplyToId));

    private static IOrderedQueryable<ActivityPhoto> Photos(ProjectManagerDbContext db, int activityId) =>
        db.ActivityPhotos.AsNoTracking().Where(x => x.ActivityId == activityId).OrderByDescending(x => x.Id);

    private static Task<byte[]?> PhotoBytesAsync(ProjectManagerDbContext db, int activityId, int photoId,
        CancellationToken cancellationToken) =>
        db.ActivityPhotos.AsNoTracking().Where(x => x.ActivityId == activityId && x.Id == photoId)
            .Select(x => x.Image).SingleOrDefaultAsync(cancellationToken);

    private async Task<(int Id, bool Admin)> GetActorAsync(ProjectManagerDbContext? db = null,
        CancellationToken cancellationToken = default)
    {
        if (access.DotRequest is not null)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");

        var user = db is not null && access.JarvisRequest is { } request
            ? await request.ResolveAsync(db, cancellationToken)
            : await access.UserAsync();
        if (!WorkAccess.Allows(user, WorkPermission.ManageOwnWork) || WorkAccess.PersonIdOf(user) is not int id)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");

        return (id, WorkAccess.IsAdmin(user));
    }

    private async Task RequireActivityAsync(ProjectManagerDbContext db, (int Id, bool Admin) actor, int activityId,
        CancellationToken cancellationToken)
    {
        if (!await NotificationService.VisibleActivities(db, actor.Id, actor.Admin)
            .AnyAsync(x => x.Id == activityId, cancellationToken))
        {
            if (access.JarvisRequest is not null) throw new KeyNotFoundException();
            throw new UnauthorizedAccessException("No puedes consultar la colaboración de esta actividad.");
        }
    }

    private static string Normalize(string body)
    {
        body = body.Trim();
        if (body.Length is 0 or > ActivityComment.MaxBodyLength)
            throw new ArgumentException($"Escribe un comentario de hasta {ActivityComment.MaxBodyLength} caracteres.");

        return body;
    }
}
