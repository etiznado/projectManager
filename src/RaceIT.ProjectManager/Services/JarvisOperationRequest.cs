using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class JarvisOperationRequest(JarvisConnectorAccess connector)
{
    private bool bound;

    internal bool IsBound => bound;

    internal void Bind(ClaimsPrincipal connectorPrincipal)
    {
        connector.RequireIdentity(connectorPrincipal);
        bound = true;
    }

    internal async Task<ClaimsPrincipal> ResolveAsync(ProjectManagerDbContext db, CancellationToken cancellationToken = default)
    {
        if (!bound) throw new UnauthorizedAccessException();
        var person = await db.People.AsNoTracking()
            .Where(person => person.Id == connector.PersonId && person.IsActive)
            .Select(person => new { person.Id, person.Role })
            .SingleOrDefaultAsync(cancellationToken) ?? throw new UnauthorizedAccessException();
        return new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("PersonId", person.Id.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Role, person.Role == PersonRole.Admin ? "Administrador" : "Usuario")
        ], JarvisConnectorAccess.Scheme));
    }
}
