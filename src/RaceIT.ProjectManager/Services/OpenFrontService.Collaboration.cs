using System.Data;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed partial class OpenFrontService
{
    internal static IQueryable<OpenFront> VisibleOpenFronts(ProjectManagerDbContext db, int personId) =>
        db.OpenFronts.AsNoTracking().Where(front => front.Status != OpenFrontStatus.Archived &&
            (front.PersonId == personId ||
             db.OpenFrontCollaborators.Any(member => member.OpenFrontId == front.Id && member.PersonId == personId)));

    public async Task<IReadOnlyList<OpenFrontPerson>> ListShareOptionsAsync(ClaimsPrincipal actor, int frontId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(FrontAccessIsolation(db));
        var ownerId = await RequireActiveActorAsync(db, actor);
        await RequireOpenOwnedFrontAsync(db, ownerId, frontId);
        var people = await db.People.AsNoTracking()
            .Where(person => person.IsActive && person.Id != ownerId &&
                !db.OpenFrontCollaborators.Any(member => member.OpenFrontId == frontId && member.PersonId == person.Id))
            .OrderBy(person => person.Name).ThenBy(person => person.Id)
            .Select(person => new OpenFrontPerson(person.Id, person.Name))
            .ToListAsync();
        await transaction.CommitAsync();
        return people;
    }

    public Task AddCollaboratorsAsync(ClaimsPrincipal actor, int frontId, IReadOnlyCollection<int> personIds)
    {
        var requested = personIds.Distinct().Order().ToArray();
        return JoinWithRetryAsync(async db =>
        {
            var ownerId = await RequireCollaborationActorAsync(db, actor);
            await RequireOpenOwnedFrontAsync(db, ownerId, frontId);
            if (requested.Length == 0 || requested.Contains(ownerId) ||
                await db.People.CountAsync(person => person.IsActive && requested.Contains(person.Id)) != requested.Length)
                throw new ArgumentException("Selecciona usuarios activos de Project Manager.");

            var existing = await db.OpenFrontCollaborators.AsNoTracking()
                .Where(member => member.OpenFrontId == frontId && requested.Contains(member.PersonId))
                .Select(member => member.PersonId)
                .ToListAsync();
            foreach (var personId in requested.Except(existing))
                db.OpenFrontCollaborators.Add(new OpenFrontCollaborator { OpenFrontId = frontId, PersonId = personId });
            return true;
        });
    }

    public Task<OpenFront> JoinAsAdministratorAsync(ClaimsPrincipal actor, int frontId) =>
        JoinWithRetryAsync(async db =>
        {
            var personId = await RequireCollaborationActorAsync(db, actor);
            var administrator = await db.People.AnyAsync(person =>
                person.Id == personId && person.IsActive && person.Role == PersonRole.Admin);
            if (!administrator) throw new OpenFrontUnavailableException();

            var front = await db.OpenFronts.AsNoTracking().SingleOrDefaultAsync(front =>
                front.Id == frontId && front.PersonId != personId &&
                front.Status != OpenFrontStatus.Archived && front.Person.IsActive)
                ?? throw new OpenFrontUnavailableException();
            if (!await db.OpenFrontCollaborators.AnyAsync(member =>
                member.OpenFrontId == frontId && member.PersonId == personId))
                db.OpenFrontCollaborators.Add(new OpenFrontCollaborator { OpenFrontId = frontId, PersonId = personId });
            return front;
        });

    public async Task<IReadOnlyList<OpenFrontCommentEntry>> ListCommentsAsync(ClaimsPrincipal actor, int frontId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(FrontAccessIsolation(db));
        var personId = await RequireActiveActorAsync(db, actor);
        await RequireVisibleOpenFrontAsync(db, personId, frontId);
        var comments = await db.OpenFrontComments.AsNoTracking().Where(comment => comment.OpenFrontId == frontId)
            .OrderBy(comment => comment.Id)
            .Select(comment => new OpenFrontCommentEntry(comment.Id, comment.Author.Name, comment.Body, comment.CreatedAtUtc)
            { ReplyToId = comment.ReplyToId })
            .ToListAsync();
        await transaction.CommitAsync();
        return comments;
    }

    public async Task<IReadOnlyList<MentionOption>> CommentMentionOptionsAsync(ClaimsPrincipal actor, int frontId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var personId = await RequireActiveActorAsync(db, actor);
        await RequireVisibleOpenFrontAsync(db, personId, frontId);
        return await CommentMentions.OptionsAsync(CommentMentions.FrontPeople(db, frontId).Where(x => x.Id != personId),
            db, mobileProfile);
    }

    public Task<OpenFrontCommentEntry> AddCommentAsync(ClaimsPrincipal actor, int frontId, string? body) =>
        AddCommentAsync(actor, frontId, body, [], null);

    public async Task<OpenFrontCommentEntry> AddCommentAsync(ClaimsPrincipal actor, int frontId, string? body,
        IReadOnlyCollection<int> mentions, int? replyToId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(FrontAccessIsolation(db));
        var personId = await RequireCollaborationActorAsync(db, actor);
        await RequireVisibleOpenFrontAsync(db, personId, frontId);
        var text = body?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > OpenFrontComment.MaxBodyLength)
            throw new ArgumentException($"Escribe un comentario de hasta {OpenFrontComment.MaxBodyLength} caracteres.");

        var options = mentions.Count == 0 && replyToId is null ? [] :
            await CommentMentions.OptionsAsync(CommentMentions.FrontPeople(db, frontId), db, mobileProfile);
        var draft = CommentMentions.ResolveDraft(text, mentions, options);
        if (draft.Body.Length > OpenFrontComment.MaxBodyLength)
            throw new ArgumentException($"Escribe un comentario de hasta {OpenFrontComment.MaxBodyLength} caracteres.");
        var recipients = draft.Mentions.Select(x => x.Id).ToList();
        if (replyToId is int parentId)
        {
            var parent = await db.OpenFrontComments.AsNoTracking().SingleOrDefaultAsync(
                x => x.OpenFrontId == frontId && x.Id == parentId)
                ?? throw new ArgumentException("El comentario de origen ya no está disponible.");
            if (options.Any(x => x.Id == parent.AuthorId) &&
                CommentMentions.Read(parent.MentionData).Any(x => x.Id == personId))
                recipients.Add(parent.AuthorId);
        }
        var author = await db.People.Where(person => person.Id == personId).Select(person => person.Name).SingleAsync();
        var comment = new OpenFrontComment
        {
            OpenFrontId = frontId,
            AuthorId = personId,
            Body = draft.Body,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            ReplyToId = replyToId,
            MentionData = CommentMentions.Store(draft.Mentions)
        };
        db.OpenFrontComments.Add(comment);
        await db.SaveChangesAsync();
        NotificationService.Add(db, personId, recipients, NotificationKind.FrontComment, comment.Id);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return new OpenFrontCommentEntry(comment.Id, author, comment.Body, comment.CreatedAtUtc) { ReplyToId = comment.ReplyToId };
    }

    private Task<int> RequireCollaborationActorAsync(ProjectManagerDbContext db, ClaimsPrincipal actor) =>
        actor.Identities.Any(identity => identity.AuthenticationType == JarvisConnectorAccess.Scheme)
            ? RequireConnectorAsync(db, actor)
            : RequireActiveActorAsync(db, actor);

    private static async Task RequireOpenOwnedFrontAsync(ProjectManagerDbContext db, int personId, int frontId)
    {
        if (!await db.OpenFronts.AnyAsync(front =>
            front.Id == frontId && front.PersonId == personId && front.Status != OpenFrontStatus.Archived))
            throw new OpenFrontUnavailableException();
    }

    private static async Task RequireVisibleOpenFrontAsync(ProjectManagerDbContext db, int personId, int frontId)
    {
        if (!await VisibleOpenFronts(db, personId).AnyAsync(front => front.Id == frontId))
            throw new OpenFrontUnavailableException();
    }

    private static IsolationLevel FrontAccessIsolation(ProjectManagerDbContext db) =>
        db.Database.IsSqlServer() ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable;

    private async Task<TResult> JoinWithRetryAsync<TResult>(Func<ProjectManagerDbContext, Task<TResult>> prepare)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync();
                await using var transaction = await db.Database.BeginTransactionAsync(FrontAccessIsolation(db));
                var result = await prepare(db);
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
                return result;
            }
            catch (DbUpdateException ex) when (attempt < 2 && ex.InnerException is SqlException { Number: 2601 or 2627 or 1205 })
            {
                // The transaction has rolled back. Reauthorize and recompute missing memberships from the database.
            }
            catch (SqlException ex) when (attempt < 2 && ex.Number == 1205)
            {
                // SQL Server rolled back this transaction as the deadlock victim.
            }
        }
    }
}

public sealed record OpenFrontPerson(int Id, string Name);
public sealed record OpenFrontCommentEntry(int Id, string Author, string Body, DateTimeOffset CreatedAtUtc)
{
    [JsonIgnore] public int? ReplyToId { get; init; }
}
