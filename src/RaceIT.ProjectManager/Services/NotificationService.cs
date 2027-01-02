using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class NotificationService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null, TimeProvider? clock = null, IOptions<NotificationOptions>? options = null)
{
    public const string Unavailable = "Ya no disponible";
    private const int PageSize = 20;
    private static readonly NotificationKind[] ActionKinds = [NotificationKind.AbsenceRequested, NotificationKind.ReturnRequested];

    public sealed record Item(long Id, string Text, DateTime CreatedAtUtc, bool IsRead, bool CanHide, string? Note = null);
    public sealed record Page(IReadOnlyList<Item> Items, long? MoreBefore, bool CanViewRecent);
    public sealed record Target(NotificationKind Kind, long ResourceId, int? CommentId, string Text,
        PersonalCalendarItem? Personal = null, RequestDetails? Request = null, LeaveCreditDetails? LeaveCredit = null);
    public sealed record LeaveCreditDetails(string Type, string Days, string? Note = null);
    public sealed record RequestDetails(int PersonId, string Requester, IReadOnlyList<WeekAbsence> Days,
        int BlockId, AbsenceReturn? Return, bool CanDecide, bool CanWithdraw);

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        var recipient = await RequireRecipientAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await MainRows(db, recipient).CountAsync(x => x.ReadAtUtc == null, cancellationToken);
    }

    public Task<Page> ListAsync(long? before = null, CancellationToken cancellationToken = default) =>
        ReadPageAsync(false, before, cancellationToken);

    public Task<Page> ListRecentAsync(long? before = null, CancellationToken cancellationToken = default) =>
        ReadPageAsync(true, before, cancellationToken);

    private async Task<Page> ReadPageAsync(bool recent, long? before, CancellationToken cancellationToken)
    {
        var recipient = await RequireRecipientAsync();
        if (recent && recipient.IsAdmin) return new([], null, false);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = recent ? RecentRows(db, recipient.Id) : MainRows(db, recipient);
        var rows = await query.AsNoTracking()
            .Where(x => before == null || x.Id < before)
            .OrderByDescending(x => x.Id).Take(PageSize + 1).ToListAsync(cancellationToken);
        var items = new List<Item>();
        foreach (var row in rows.Take(PageSize))
        {
            var target = await ResolveAsync(db, recipient, row, cancellationToken);
            items.Add(new(row.Id, target?.Text ?? Unavailable, row.CreatedAtUtc, row.ReadAtUtc.HasValue,
                !recent && !recipient.IsAdmin && !ActionKinds.Contains(row.Kind), target?.LeaveCredit?.Note));
        }
        return new(items, rows.Count > PageSize ? items[^1].Id : null, !recipient.IsAdmin);
    }

    public async Task MarkAllReadAsync(CancellationToken cancellationToken = default)
    {
        var recipient = await RequireRecipientAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = UtcNow();
        await MainRows(db, recipient).Where(x => x.ReadAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAtUtc, now), cancellationToken);
    }

    public async Task<bool> HideAsync(long id, CancellationToken cancellationToken = default)
    {
        var recipient = await RequireRecipientAsync();
        if (recipient.IsAdmin) return false;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = UtcNow();
        return await MainRows(db, recipient).Where(x => x.Id == id && !ActionKinds.Contains(x.Kind))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.HiddenAtUtc, now), cancellationToken) == 1;
    }

    public async Task<string?> OpenAsync(long id, CancellationToken cancellationToken = default)
    {
        var recipient = await RequireRecipientAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var owned = InboxRows(db, recipient.Id).Where(x => x.Id == id);
        var row = await owned.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (row is null) return null;
        var target = await ResolveAsync(db, recipient, row, cancellationToken);
        var now = UtcNow();
        await owned.Where(x => x.ReadAtUtc == null).ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAtUtc, now), cancellationToken);
        if (target is null) return null;
        return target.Kind switch
        {
            NotificationKind.FrontComment => $"/frentes-abiertos?aviso={id}",
            NotificationKind.AbsenceRequested or NotificationKind.AbsenceApproved or NotificationKind.AbsenceRejected
                or NotificationKind.ReturnRequested or NotificationKind.ReturnApproved or NotificationKind.ReturnRejected =>
                $"/mi-semana?aviso={id}",
            _ => $"/avisos/{id}"
        };
    }

    public async Task<Target?> FindTargetAsync(long id, CancellationToken cancellationToken = default)
    {
        var recipient = await RequireRecipientAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await InboxRows(db, recipient.Id).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        return row is null ? null : await ResolveAsync(db, recipient, row, cancellationToken);
    }

    private static IQueryable<Notification> InboxRows(ProjectManagerDbContext db, int recipientId) =>
        db.Notifications.Where(notice => notice.RecipientId == recipientId &&
            // A deleted target still has a generic unavailable notice. A known decision removes its action notice.
            (notice.Kind != NotificationKind.AbsenceRequested ||
                !db.WeekAbsences.Any(block => block.Id == notice.TargetId && db.WeekAbsences.Any(day =>
                    day.PersonId == block.PersonId && day.RequestGroupId == block.RequestGroupId && day.Status != AbsenceStatus.Pending))) &&
            (notice.Kind != NotificationKind.ReturnRequested ||
                !db.AbsenceReturns.Any(request => request.Id == notice.TargetId && request.Status != AbsenceStatus.Pending)));

    private static IQueryable<Notification> MainRows(ProjectManagerDbContext db, (int Id, bool IsAdmin) recipient)
    {
        var inbox = InboxRows(db, recipient.Id);
        return recipient.IsAdmin ? inbox : inbox.Where(x =>
            ActionKinds.Contains(x.Kind) || (x.ReadAtUtc == null && x.HiddenAtUtc == null));
    }

    private IQueryable<Notification> RecentRows(ProjectManagerDbContext db, int recipientId)
    {
        var now = UtcNow();
        var days = options?.Value.RecentDays ?? NotificationOptions.DefaultRecentDays;
        var exited = InboxRows(db, recipientId).Where(x => !ActionKinds.Contains(x.Kind) &&
            (x.ReadAtUtc != null || x.HiddenAtUtc != null));
        if (now.Ticks / TimeSpan.TicksPerDay < days) return exited;
        var cutoff = now.AddDays(-days);
        // The earliest read or hide timestamp determines expiration, even if the other is added later.
        return exited.Where(x => (x.ReadAtUtc == null || x.ReadAtUtc > cutoff) && (x.HiddenAtUtc == null || x.HiddenAtUtc > cutoff));
    }

    private DateTime UtcNow() => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private async Task<(int Id, bool IsAdmin)> RequireRecipientAsync()
    {
        var user = await access.UserAsync();
        if (!WorkAccess.Allows(user, WorkPermission.ReadOwnWork) || WorkAccess.PersonIdOf(user) is not int id ||
            access.DotRequest is not null || access.JarvisRequest is not null)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        return (id, WorkAccess.IsAdmin(user));
    }

    private async Task<Target?> ResolveAsync(ProjectManagerDbContext db, (int Id, bool IsAdmin) recipient,
        Notification row, CancellationToken cancellationToken)
    {
        if (row.Kind == NotificationKind.LeaveCredit)
        {
            var credit = await db.LeaveDayMovements.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.TargetId &&
                x.PersonId == recipient.Id && x.Direction == LeaveDayDirection.Credit &&
                x.WeekAbsenceId == null && x.AbsenceReturnId == null, cancellationToken);
            if (credit is null) return null;
            var type = LeaveDayLedger.DisplayType(credit.Type);
            var amount = LeaveDayLedger.DisplayMovement(credit);
            var days = $"{amount} {(amount == "1" ? "día" : "días")}";
            return new(row.Kind, credit.Id, null, $"Días a favor · {days} de {type}", LeaveCredit: new(type, days, credit.Note));
        }
        if (row.TargetId is <= 0 or > int.MaxValue) return null;
        var id = (int)row.TargetId;
        var activities = VisibleActivities(db, recipient.Id, recipient.IsAdmin);
        switch (row.Kind)
        {
            case NotificationKind.ActivityAssigned:
                var activity = await activities.Where(x => x.Id == id).Select(x => x.Title).SingleOrDefaultAsync(cancellationToken);
                return activity is null ? null : new(row.Kind, id, null, $"Actividad asignada · {activity}");
            case NotificationKind.ActivityComment:
                var work = await (from comment in db.ActivityComments.AsNoTracking()
                                  join activityRow in activities on comment.ActivityId equals activityRow.Id
                                  where comment.Id == id select new { activityRow.Id, activityRow.Title })
                    .SingleOrDefaultAsync(cancellationToken);
                return work is null ? null : new(row.Kind, work.Id, id, $"Comentario · {work.Title}");
            case NotificationKind.FrontComment:
                var front = await (from comment in db.OpenFrontComments.AsNoTracking()
                                   join candidate in OpenFrontService.VisibleOpenFronts(db, recipient.Id) on comment.OpenFrontId equals candidate.Id
                                   where comment.Id == id select new { candidate.Id, candidate.Title })
                    .SingleOrDefaultAsync(cancellationToken);
                return front is null ? null : new(row.Kind, front.Id, id, $"Comentario · {front.Title}");
            case NotificationKind.PersonalActivityCreated:
                var personal = await db.PersonalActivities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
                var owner = personal is null ? null : await FindWeekOwnerAsync(db, recipient, personal.PersonId);
                if (personal is null || owner is null) return null;
                var own = recipient.Id == personal.PersonId;
                return new(row.Kind, id, null, $"Actividad personal · {owner.Name}",
                    new(personal.Id, personal.Start, personal.End, own ? personal.Title : "Ocupado", own ? personal.Description : null));
            default:
                return await ResolveRequestAsync(db, recipient, row.Kind, id, cancellationToken);
        }
    }

    private async Task<Target?> ResolveRequestAsync(ProjectManagerDbContext db, (int Id, bool IsAdmin) recipient,
        NotificationKind kind, int targetId, CancellationToken cancellationToken)
    {
        var isReturn = kind is NotificationKind.ReturnRequested or NotificationKind.ReturnApproved or NotificationKind.ReturnRejected;
        var exactReturn = isReturn
            ? await db.AbsenceReturns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == targetId, cancellationToken) : null;
        if (isReturn && exactReturn is null) return null;
        var blockId = exactReturn?.WeekAbsenceId ?? targetId;
        var block = await db.WeekAbsences.AsNoTracking().SingleOrDefaultAsync(x => x.Id == blockId, cancellationToken);
        var owner = block is null ? null : await FindWeekOwnerAsync(db, recipient, block.PersonId);
        if (block is null || owner is null) return null;
        var days = await db.WeekAbsences.AsNoTracking().Include(x => x.Returns)
            .Where(x => x.PersonId == block.PersonId && x.RequestGroupId == block.RequestGroupId)
            .OrderBy(x => x.Date).ToListAsync(cancellationToken);
        // A returned block can still have an earlier resolved request. Use the exact return's status.
        var pending = exactReturn is not null
            ? exactReturn.Status == AbsenceStatus.Pending && block.Status == AbsenceStatus.Approved
            : days.Count > 0 && days.All(day => day.Status == AbsenceStatus.Pending);
        if (!pending && kind is NotificationKind.AbsenceRequested or NotificationKind.ReturnRequested) return null;
        var details = new RequestDetails(owner.Id, owner.Name, days, blockId, exactReturn,
            recipient.IsAdmin && pending, recipient.Id == owner.Id && pending && exactReturn is null);
        var description = kind switch
        {
            NotificationKind.AbsenceRequested => "Solicitud de ausencia",
            NotificationKind.AbsenceApproved => "Ausencia aprobada",
            NotificationKind.AbsenceRejected => "Ausencia rechazada",
            NotificationKind.ReturnRequested => "Solicitud de devolución",
            NotificationKind.ReturnApproved => "Devolución aprobada",
            NotificationKind.ReturnRejected => "Devolución rechazada",
            _ => null
        };
        return description is null ? null : new(kind, blockId, null, $"{description} · {owner.Name}", Request: details);
    }

    private async Task<Person?> FindWeekOwnerAsync(ProjectManagerDbContext db, (int Id, bool IsAdmin) recipient, int owner)
    {
        if (recipient.Id != owner && !recipient.IsAdmin) return null;
        try { return await UserPreferencesService.RequireEligibleWeekTargetAsync(db, recipient.Id, owner, mobileProfile); }
        catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException) { return null; }
    }

    internal static IQueryable<Activity> VisibleActivities(ProjectManagerDbContext db, int personId, bool admin) =>
        db.Activities.AsNoTracking().Where(x => admin || x.PersonId == personId);

    internal static void Add(ProjectManagerDbContext db, int actor, IEnumerable<int> recipients, NotificationKind kind, long target)
    {
        var now = DateTime.UtcNow;
        foreach (var recipient in recipients.Where(x => x != actor).Distinct())
            db.Notifications.Add(new() { RecipientId = recipient, Kind = kind, TargetId = target, CreatedAtUtc = now });
    }

    internal static async Task AssignmentAsync(ProjectManagerDbContext db, int actor, Activity activity, int? previous,
        MobileReviewProfile? mobileProfile = null)
    {
        if (activity.PersonId is not int recipient || recipient == previous || recipient == actor) return;
        var eligible = mobileProfile is null ? await db.People.AnyAsync(x => x.Id == recipient && x.IsActive)
            : await mobileProfile.FindAsync(db, recipient) is not null;
        if (!eligible) return;
        Add(db, actor, [recipient], NotificationKind.ActivityAssigned, activity.Id);
    }

    internal static async Task NotifyAdministratorsAsync(ProjectManagerDbContext db, int actor, NotificationKind kind, int target,
        MobileReviewProfile? mobileProfile)
    {
        // An administrator's own week is inaccessible to other administrators.
        var owner = mobileProfile is null
            ? await db.People.AsNoTracking().SingleOrDefaultAsync(x => x.Id == actor && x.IsActive)
            : await mobileProfile.FindAsync(db, actor);
        if (owner?.Role != PersonRole.User) return;
        var candidates = mobileProfile is null
            ? await db.People.AsNoTracking().Where(x => x.IsActive && x.Role == PersonRole.Admin).ToListAsync()
            : await mobileProfile.ListAsync(db, CancellationToken.None);
        Add(db, actor, candidates.Where(x => x.Role == PersonRole.Admin).Select(x => x.Id), kind, target);
    }
}
