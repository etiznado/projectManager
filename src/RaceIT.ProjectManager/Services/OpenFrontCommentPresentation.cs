using System.Text.RegularExpressions;

namespace RaceIT.ProjectManager.Services;

public static partial class OpenFrontCommentPresentation
{
    public static IEnumerable<(string Text, Uri? Link)> Parts(string body)
    {
        foreach (var part in Whitespace().Split(body))
        {
            if (part.Length == 0) continue;
            if (Uri.TryCreate(part, UriKind.Absolute, out var link) && link.IsWellFormedOriginalString() &&
                link.Scheme is "https" or "http" && link.Host.Length > 0)
                yield return (part, link);
            else
                yield return (part, null);
        }
    }

    [GeneratedRegex(@"(\s+)")]
    private static partial Regex Whitespace();
}
