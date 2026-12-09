using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Services;

internal sealed class DotMyWeekAccess
{
    public const string Scheme = "DotMyWeek";
    public const string PersonClaim = "dot_my_week_person_id";
    private sealed record Connector(string Id, int PersonId, byte[] Digest);
    private readonly List<Connector> connectors = [];

    public DotMyWeekAccess(IConfiguration configuration)
    {
        var section = configuration.GetSection("Authentication:DotMyWeek");
        if (!section.GetValue<bool>("Enabled")) return;

        var legacy = configuration.GetSection("Authentication:Jarvis");
        var legacyDigest = legacy.GetValue<bool>("Enabled") ? legacy["TokenSha256"] : null;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var digests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in section.GetSection("Connectors").GetChildren())
        {
            if (!item.GetValue<bool>("Enabled")) continue;
            var id = item["ConnectorId"] ?? "";
            var personId = item.GetValue<int>("PersonId");
            var digest = item["TokenSha256"] ?? "";
            if (id.Length is < 1 or > 200 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
                personId <= 0 || digest.Length != 64 || digest.Any(c => !char.IsAsciiHexDigit(c)) ||
                !ids.Add(id) || !digests.Add(digest) || string.Equals(digest, legacyDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("La configuración privada de Dot Mi semana no es válida.");
            connectors.Add(new(id, personId, Convert.FromHexString(digest)));
        }
    }

    public ClaimsPrincipal? Authenticate(string token)
    {
        if (token.Length is < 43 or > 512 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '+' or '/' or '=')))
            return null;

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        Connector? matched = null;
        foreach (var connector in connectors)
        {
            if (CryptographicOperations.FixedTimeEquals(digest, connector.Digest))
                matched = connector;
        }

        return matched is null ? null : new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, $"connector:{matched.Id}"),
            new Claim(PersonClaim, matched.PersonId.ToString(System.Globalization.CultureInfo.InvariantCulture))
        ], Scheme));
    }
}

internal sealed class DotMyWeekHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, DotMyWeekAccess access) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var headers = Request.Headers.Authorization;
        if (!Request.IsHttps || headers.Count != 1)
            return Task.FromResult(AuthenticateResult.NoResult());

        var header = headers[0] ?? "";
        var principal = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? access.Authenticate(header[7..]) : null;
        return Task.FromResult(principal is null
            ? AuthenticateResult.Fail("Credencial de conector no válida.")
            : AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        Response.Headers.CacheControl = "no-store";
        return Response.WriteAsJsonAsync(new { error = "unauthenticated" });
    }
}

// Bound only by the authenticated Dot route filter, never by a browser principal.
public sealed class DotMyWeekRequest
{
    internal int? PersonId { get; private set; }
    internal DateOnly? WeekStart { get; private set; }

    internal void Bind(int personId, DateOnly? weekStart)
    {
        PersonId = personId;
        WeekStart = weekStart;
    }

    internal static async Task RequireActiveAsync(ProjectManagerDbContext db, int personId)
    {
        if (!await db.People.AnyAsync(p => p.Id == personId && p.IsActive))
            throw new DotMyWeekException(403, "forbidden");
    }

    internal static DotMyWeekException Missing() => new(404, "not_found");
    internal static DotMyWeekException Conflict() => new(409, "conflict");
}

internal sealed class DotMyWeekException(int status, string error) : Exception(error)
{
    public int Status { get; } = status;
}
