using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Api;

public static class JarvisMcpEndpoints
{
    private const string Path = "/mcp";
    // Leave room for a 12 MiB photo in base64 and the client's JSON escaping.
    private const int MaxRequestBytes = 30_000_000;

    public static IServiceCollection AddJarvisMcp(this IServiceCollection services)
    {
        services.AddLogging(logging =>
        {
            // Hosting emits request URLs before middleware can reject queries.
            logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
            logging.AddFilter("ModelContextProtocol", LogLevel.None);
        });
        services.AddMcpServer(options => options.ServerInfo = new Implementation
            {
                Name = "RaceIT.ProjectManager",
                Version = "1.0"
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools(JarvisMcpCatalog.Tools);
        return services;
    }

    public static void MapJarvisMcp(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapMcp(Path).RequireAuthorization(JarvisConnectorAccess.Scheme);

    internal static bool IsMcpPath(HttpContext context) =>
        context.Request.Path.Equals(new PathString(Path)) || context.Request.Path.Equals(new PathString(Path + "/"));

    public static IApplicationBuilder UseJarvisMcpTransport(this IApplicationBuilder app) =>
        app.UseWhen(IsMcpPath, branch => branch.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            // Authenticate before query/origin checks and before the SDK reads a request.
            if (!(await context.AuthenticateAsync(JarvisConnectorAccess.Scheme)).Succeeded)
            {
                await context.ChallengeAsync(JarvisConnectorAccess.Scheme);
                return;
            }
            if (context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (context.Request.QueryString.HasValue)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (context.Request.ContentLength > MaxRequestBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size &&
                (size.MaxRequestBodySize is null || size.MaxRequestBodySize > MaxRequestBytes))
                size.MaxRequestBodySize = MaxRequestBytes;

            try { await next(context); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
            {
                SetFailure(context, exception.StatusCode);
            }
            catch (Exception) when (!context.Response.HasStarted)
            {
                SetFailure(context, StatusCodes.Status503ServiceUnavailable);
            }
        }));

    private static void SetFailure(HttpContext context, int status)
    {
        context.Response.Clear();
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
    }
}
