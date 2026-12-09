using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Api;

public static class GoogleAccessEndpoints
{
    public static void MapGoogleAccess(this IEndpointRouteBuilder endpoints, GoogleAccessAvailability availability)
    {
        endpoints.MapGet("/auth/google/start", (HttpContext context) =>
            availability.IsAvailable ? Results.Challenge(GoogleAttemptState.StartSignIn(context), ["Google"]) : Results.NotFound()).AllowAnonymous();

        endpoints.MapPost("/auth/google/accept", async (HttpContext context) =>
        {
            if (!availability.IsAvailable) return Results.NotFound();
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            var form = await context.Request.ReadFormAsync();
            var token = form["invitation"].ToString();
            if (token.Length is < 32 or > 128)
            {
                GoogleAttemptState.ClearInvitation(context);
                await context.RequestServices.GetRequiredService<GoogleAccessService>().RecordAcceptanceRejectionAsync();
                return Results.LocalRedirect("/login?google=failed");
            }
            return Results.Challenge(GoogleAttemptState.StartAcceptance(context, token), ["Google"]);
        }).AllowAnonymous();

        endpoints.MapGet("/auth/google/complete", async (HttpContext context, GoogleAccessService service) =>
        {
            if (!availability.IsAvailable) return Results.NotFound();
            var external = await context.AuthenticateAsync("GoogleTemp");
            await context.SignOutAsync("GoogleTemp");
            var validAttempt = GoogleAttemptState.TryReadCompletion(context, external.Properties, out var invitationToken);
            GoogleAttemptState.ClearInvitation(context);
            var identity = validAttempt && external.Succeeded && external.Principal is not null
                ? GoogleAccessService.ReadVerifiedIdentity(external.Principal)
                : null;
            if (identity is null)
            {
                if (external.Succeeded && GoogleAttemptState.IsAcceptance(external.Properties))
                    await service.RecordAcceptanceRejectionAsync();
                return Results.LocalRedirect("/login?google=failed");
            }
            Person? person = null;
            try
            {
                person = invitationToken is not null ? await service.AcceptAsync(invitationToken, identity) : await service.FindLinkedPersonAsync(identity);
            }
            catch (Exception) { return Results.LocalRedirect("/login?google=failed"); }
            if (person is null) return Results.LocalRedirect("/login?google=failed");
            await context.SignInAsync("Cookies", CreatePrincipal(person, "google"));
            return Results.LocalRedirect(person.Role == PersonRole.Admin ? "/administracion" : "/mi-semana");
        }).AllowAnonymous();

        endpoints.MapPost("/auth/invitations", async (HttpContext context, GoogleAccessService service) =>
        {
            if (!availability.IsAvailable) return Results.NotFound();
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            var form = await context.Request.ReadFormAsync();
            if (!int.TryParse(form["personId"], out var personId) || !DateTimeOffset.TryParse(form["expiresUtc"], out var expiresUtc))
            {
                await service.RecordIssuanceRejectionAsync();
                return Results.BadRequest();
            }
            try
            {
                var token = await service.IssueInvitationAsync(context.User, personId, form["email"].ToString(), expiresUtc);
                return Results.Text(token, "text/plain");
            }
            catch (UnauthorizedAccessException) { return Results.Forbid(); }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.BadRequest(); }
        }).RequireAuthorization();
    }

    internal static ClaimsPrincipal CreatePrincipal(Person person, string source, string? accordionSession = null) => new(new ClaimsIdentity(
        [new(ClaimTypes.NameIdentifier, $"person:{person.Id}"), new("PersonId", person.Id.ToString()),
         new(ClaimTypes.Name, person.Name), new(ClaimTypes.Role, person.Role == PersonRole.Admin ? "Administrador" : "Usuario"),
         new("auth_source", source), new(AccordionSessions.ClaimType, accordionSession ?? Guid.NewGuid().ToString("N"))], "Cookies"));
}
