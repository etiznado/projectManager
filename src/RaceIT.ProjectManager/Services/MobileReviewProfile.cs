using System.Data.Common;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class MobileReviewProfile
{
    public const string EnvironmentName = "MobileReviewQa";
    public const string Source = "mobile-review";
    public const string CookieName = "__Host-RaceIT.MobileReview";
    public const string ConnectionString = @"Server=.\SQLEXPRESS;Database=RaceIT_PM_FEAT033_Synthetic;Integrated Security=true;Encrypt=true;TrustServerCertificate=true";
    private const string Invalid = "La configuración del perfil móvil sintético no es válida.";
    private const string SyntheticDomain = "@feat033.invalid";
    private readonly IPAddress client;
    private readonly IPAddress listener;
    private readonly int port;
    private readonly Dictionary<int, string> identities;
    private readonly string certificatePath;

    private MobileReviewProfile(IPAddress client, IPAddress listener, int port, Dictionary<int, string> identities, string certificatePath)
    {
        this.client = client;
        this.listener = listener;
        this.port = port;
        this.identities = identities;
        this.certificatePath = certificatePath;
    }

    public static MobileReviewProfile? Load(string environment, string machine, IConfiguration configuration)
    {
        if (environment != EnvironmentName) return null;
        var settings = configuration.GetSection("MobileReview");
        if (!settings.GetValue<bool>("Enabled")) return null;
        if (!string.Equals(machine, "RACEIT-DEV-01", StringComparison.OrdinalIgnoreCase) ||
            !settings.GetValue<bool>("SyntheticDataOnly") ||
            !TryPrivateAddress(settings["ClientIp"], out var client) ||
            !TryPrivateAddress(settings["ListenIp"], out var listener) || client.Equals(listener) ||
            !int.TryParse(settings["Port"], out var port) || port is < 1024 or > 65535 ||
            settings["CertificatePath"] is not { } certificatePath || !Path.IsPathFullyQualified(certificatePath))
            throw new InvalidOperationException(Invalid);

        var identities = new Dictionary<int, string>();
        foreach (var entry in settings.GetSection("Identities").GetChildren())
        {
            if (!int.TryParse(entry.Key, out var id) || id <= 0 || entry.Value is not { } email ||
                !email.EndsWith(SyntheticDomain, StringComparison.Ordinal) || email.Count(c => c == '@') != 1 ||
                email.Length == SyntheticDomain.Length || email.Any(char.IsWhiteSpace) || !identities.TryAdd(id, email))
                throw new InvalidOperationException(Invalid);
        }
        if (identities.Count == 0 || identities.Values.Distinct(StringComparer.Ordinal).Count() != identities.Count)
            throw new InvalidOperationException(Invalid);

        return new MobileReviewProfile(client, listener, port, identities, certificatePath);
    }

    public bool Allows(HttpContext context) => context.Request.IsHttps &&
        client.Equals(SocketAddress(context.Connection.RemoteIpAddress)) &&
        listener.Equals(SocketAddress(context.Connection.LocalIpAddress)) && context.Connection.LocalPort == port;

    public bool Matches(Person person) => person.IsActive && identities.TryGetValue(person.Id, out var email) &&
        string.Equals(person.Email, email, StringComparison.Ordinal);

    public async Task<List<Person>> ListAsync(ProjectManagerDbContext db, CancellationToken cancellationToken)
    {
        var ids = identities.Keys.ToArray();
        var candidates = await db.People.AsNoTracking().Where(person => person.IsActive && ids.Contains(person.Id))
            .OrderBy(person => person.Name).ThenBy(person => person.Id).ToListAsync(cancellationToken);
        return candidates.Where(Matches).ToList();
    }

    public async Task<Person?> FindAsync(ProjectManagerDbContext db, int id, CancellationToken cancellationToken = default)
    {
        if (!identities.ContainsKey(id)) return null;
        var person = await db.People.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id && row.IsActive, cancellationToken);
        return person is not null && Matches(person) ? person : null;
    }

    public async Task VerifyFixtureAsync(ProjectManagerDbContext db)
    {
        if ((await db.Database.GetPendingMigrationsAsync()).Any() ||
            await db.GoogleIdentityLinks.AnyAsync() || await db.GoogleInvitations.AnyAsync() ||
            (await ListAsync(db, CancellationToken.None)).Count != identities.Count)
            throw new InvalidOperationException(Invalid);
    }

    public void Configure(WebApplicationBuilder builder)
    {
        var password = System.Environment.GetEnvironmentVariable("RACEIT_MOBILE_REVIEW_PFX_PASSWORD");
        System.Environment.SetEnvironmentVariable("RACEIT_MOBILE_REVIEW_PFX_PASSWORD", null);
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password, X509KeyStorageFlags.EphemeralKeySet);
        if (!certificate.HasPrivateKey || DateTime.UtcNow < certificate.NotBefore.ToUniversalTime() ||
            DateTime.UtcNow >= certificate.NotAfter.ToUniversalTime())
        {
            certificate.Dispose();
            throw new InvalidOperationException(Invalid);
        }

        builder.Services.AddSingleton<X509Certificate2>(_ => certificate);
        builder.Services.AddDataProtection().SetApplicationName("RaceIT.ProjectManager.MobileReview")
            .UseEphemeralDataProtectionProvider();

        // Remove inherited endpoints, connection strings and integration settings in the dedicated instance.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ProjectManager"] = ConnectionString
        });
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(listener, port, endpoint => endpoint.UseHttps(certificate)));
    }

    public static DbConnectionInterceptor ConnectionGuard() => new MobileConnectionGuard();

    private static IPAddress? SocketAddress(IPAddress? address) =>
        address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;

    private static bool TryPrivateAddress(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            parsed.ToString() != value) return false;
        var bytes = parsed.GetAddressBytes();
        if (!(bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168))
            return false;
        address = parsed;
        return true;
    }

    private sealed class MobileConnectionGuard : DbConnectionInterceptor
    {
        private static void Verify(DbConnection connection)
        {
            var actual = new SqlConnectionStringBuilder(connection.ConnectionString);
            var approved = new SqlConnectionStringBuilder(ConnectionString);
            actual.Remove("Application Name");
            if (!actual.EquivalentTo(approved)) throw new InvalidOperationException(Invalid);
        }

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Verify(connection);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Verify(connection);
            return ValueTask.FromResult(result);
        }
    }
}
