using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Net.Http.Headers;

namespace RaceIT.ProjectManager.Api;

internal static class SatelliteProbeEndpoint
{
    private const string Path = "/api/diagnostics/satellite-probe";
    private const string ExpirationSetting = "Diagnostics:SatelliteProbe:ExpiresAtUtc";
    private const int MaximumBodyBytes = 256;

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public static void MapSatelliteProbe(this WebApplication app)
    {
        app.MapWhen(
            context => HttpMethods.IsPost(context.Request.Method) &&
                string.Equals(context.Request.Path.Value, Path, StringComparison.Ordinal),
            branch => branch.Run(context => RespondAsync(context, app.Configuration)));
    }

    private static async Task RespondAsync(HttpContext context, IConfiguration configuration)
    {
        context.Response.Headers.CacheControl = "no-store";
        var request = context.Request;
        if (!request.IsHttps ||
            !DateTimeOffset.TryParseExact(configuration[ExpirationSetting], "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiresAt) ||
            expiresAt <= DateTimeOffset.UtcNow)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        if (request.ContentLength > MaximumBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var buffer = new byte[MaximumBodyBytes + 1];
        var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwIfEndOfStream: false,
            cancellationToken: context.RequestAborted);
        if (count > MaximumBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        Probe? input;
        try
        {
            input = JsonSerializer.Deserialize<Probe>(buffer.AsSpan(0, count), RequestJson);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (input?.ProbeId is not { Length: 16 } id || !id.All(char.IsAsciiHexDigit))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        await context.Response.WriteAsJsonAsync(new { probeId = id }, context.RequestAborted);
    }

    private sealed record Probe([property: JsonPropertyName("probeId")] string? ProbeId);
}
