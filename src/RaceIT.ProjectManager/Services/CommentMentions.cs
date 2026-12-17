using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record MentionOption(int Id, string Name);

internal static partial class CommentMentions
{
    internal static IQueryable<Person> ActivityPeople(ProjectManagerDbContext db, int activityId) =>
        db.People.AsNoTracking().Where(person => person.IsActive &&
            db.Activities.Any(activity => activity.Id == activityId &&
                (person.Role == PersonRole.Admin || activity.PersonId == person.Id)));

    internal static IQueryable<Person> FrontPeople(ProjectManagerDbContext db, int frontId) =>
        db.People.AsNoTracking().Where(person => person.IsActive &&
            (db.OpenFronts.Any(front => front.Id == frontId && front.PersonId == person.Id) ||
             db.OpenFrontCollaborators.Any(member => member.OpenFrontId == frontId && member.PersonId == person.Id)));

    internal static async Task<List<MentionOption>> OptionsAsync(IQueryable<Person> people, ProjectManagerDbContext db,
        MobileReviewProfile? profile, CancellationToken cancellationToken = default)
    {
        if (profile is not null)
        {
            var ids = (await profile.ListAsync(db, cancellationToken)).Select(x => x.Id).ToArray();
            people = people.Where(person => ids.Contains(person.Id));
        }
        return await people.OrderBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => new MentionOption(x.Id, x.Name)).ToListAsync(cancellationToken);
    }

    internal static string DraftToken(MentionOption person)
    {
        var label = person.Name.Replace("\\", "\\\\").Replace("]", "\\]");
        return $"@[{label}](#{person.Id.ToString(CultureInfo.InvariantCulture)})";
    }

    internal static (string Body, MentionOption[] Mentions) ResolveDraft(string body, IReadOnlyCollection<int> ids,
        IEnumerable<MentionOption> options)
    {
        if (ids.Count == 0) return (body, []);
        var eligible = options.Where(person => ids.Contains(person.Id)).ToDictionary(person => person.Id);
        var selected = new Dictionary<int, MentionOption>();
        var text = DraftTokenPattern().Replace(body, match =>
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                !eligible.TryGetValue(id, out var person)) return match.Value;
            selected.TryAdd(id, person);
            return "@" + person.Name;
        });
        return (text, selected.Values.ToArray());
    }

    [GeneratedRegex(@"@\[(?:\\.|[^\]\\\r\n])*\]\(#([0-9]{1,10})\)")]
    private static partial Regex DraftTokenPattern();

    internal static string? Store(MentionOption[] mentions) => mentions.Length == 0 ? null : JsonSerializer.Serialize(mentions);

    internal static MentionOption[] Read(string? data) =>
        data is null ? [] : JsonSerializer.Deserialize<MentionOption[]>(data) ?? [];

    internal static string? Retain(string body, string? data) =>
        Store(Read(data).Where(mention => Contains(body, mention.Name)).ToArray());

    internal static bool Contains(string body, string name)
    {
        var mention = "@" + name;
        for (var start = 0; start < body.Length;)
        {
            var index = body.IndexOf(mention, start, StringComparison.Ordinal);
            if (index < 0) return false;
            var next = index + mention.Length;
            if ((index == 0 || !char.IsLetterOrDigit(body[index - 1])) &&
                (next == body.Length || !char.IsLetterOrDigit(body[next]))) return true;
            start = next;
        }
        return false;
    }
}
