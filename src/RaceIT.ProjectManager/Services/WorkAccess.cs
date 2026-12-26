using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public enum WorkPermission { ReadOwnWork, ManageOwnWork, ManageProjects, ReadAll, ManageUsers }

public sealed class WorkAccess(AuthenticationStateProvider authentication, IDbContextFactory<ProjectManagerDbContext> factory,
    MobileReviewProfile? mobileProfile = null, DotMyWeekRequest? dotRequest = null,
    JarvisOperationRequest? jarvisRequest = null)
{
    internal DotMyWeekRequest? DotRequest => dotRequest?.PersonId is not null ? dotRequest : null;
    internal JarvisOperationRequest? JarvisRequest => jarvisRequest?.IsBound == true ? jarvisRequest : null;

    public Task<ClaimsPrincipal> UserAsync() => UserAsync(null);

    internal async Task<ClaimsPrincipal> UserAsync(ProjectManagerDbContext? transactionDb)
    {
        await using var ownedDb = transactionDb is null ? await factory.CreateDbContextAsync() : null;
        var db = transactionDb ?? ownedDb!;
        if (DotRequest?.PersonId is int dotPersonId)
        {
            await DotMyWeekRequest.RequireActiveAsync(db, dotPersonId);
            return new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("PersonId", dotPersonId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Role, "Usuario")
            ], DotMyWeekAccess.Scheme));
        }
        if (JarvisRequest is not null)
            return await JarvisRequest.ResolveAsync(db);
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        var id = PersonIdOf(user);
        var source = user.FindFirst("auth_source")?.Value;
        var sourceAllowed = mobileProfile is null ? source is "google" or "selector" : source == MobileReviewProfile.Source;
        if (user.Identity?.IsAuthenticated != true || id is null || !sourceAllowed)
            return new ClaimsPrincipal(new ClaimsIdentity());
        var person = mobileProfile is null
            ? await db.People.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.IsActive)
            : await mobileProfile.FindAsync(db, id.Value);
        if (person is null) return new ClaimsPrincipal(new ClaimsIdentity());
        var claims = new List<Claim>
        {
            new("PersonId", person.Id.ToString()),
            new(ClaimTypes.NameIdentifier, $"person:{person.Id}"),
            new(ClaimTypes.Name, person.Name),
            new(ClaimTypes.Role, person.Role == PersonRole.Admin ? "Administrador" : "Usuario"),
            new("auth_source", source!)
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies"));
    }

    public static bool IsAdmin(ClaimsPrincipal user) => user.IsInRole("Administrador");
    public static int? PersonIdOf(ClaimsPrincipal user) =>
        int.TryParse(user.FindFirst("PersonId")?.Value, out var id) ? id : null;
    public static bool CanCreateActivityInProject(bool isAdmin, bool ownWorkOnly, int? activityPersonId, int? projectPersonId) =>
        isAdmin && !ownWorkOnly || activityPersonId is not null && activityPersonId == projectPersonId;
    public static bool CanEditProject(bool isAdmin, int? currentPersonId, int? projectPersonId) =>
        isAdmin || currentPersonId is not null && currentPersonId == projectPersonId;
    public static bool Allows(ClaimsPrincipal user, WorkPermission permission) =>
        user.Identity?.IsAuthenticated == true &&
        (IsAdmin(user) ||
         (user.IsInRole("Usuario") && permission is WorkPermission.ReadOwnWork or WorkPermission.ManageOwnWork));

    public async Task<bool> IsAuthenticatedAsync() => (await UserAsync()).Identity?.IsAuthenticated == true;
    public async Task<bool> IsAdminAsync() => IsAdmin(await UserAsync());
    public async Task<int?> PersonIdAsync() => PersonIdOf(await UserAsync());

    public async Task RequireAuthenticatedAsync()
    {
        if (!await IsAuthenticatedAsync()) throw new UnauthorizedAccessException("Inicia sesión para continuar.");
    }

    internal async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginJarvisAdminMutationAsync(ProjectManagerDbContext db)
    {
        if (JarvisRequest is not { } request) return null;
        var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            if (!IsAdmin(await request.ResolveAsync(db))) throw new UnauthorizedAccessException();
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task RequireAdminAsync()
    {
        if (!await IsAdminAsync()) throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
    }

    public async Task RequireOwnAsync(int? personId)
    {
        await RequireAuthenticatedAsync();
        if (await IsAdminAsync()) return;
        var current = await PersonIdAsync();
        if (personId is null || current is null || current != personId)
            throw new UnauthorizedAccessException("El trabajo no está asignado a ti.");
    }
}
