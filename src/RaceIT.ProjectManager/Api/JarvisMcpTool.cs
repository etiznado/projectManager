using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Api;

internal sealed class JarvisMcpTool<TInput, TService> : McpServerTool
    where TInput : class where TService : notnull
{
    private static readonly JsonElement EmptyArguments = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonSerializerOptions InputJson = new(JarvisOperationEndpoints.RequestJson)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    private static readonly JsonSerializerOptions OutputJson = new(JsonSerializerDefaults.Web);

    private readonly RoutePatternParameterPart[] routeParameters;
    private readonly bool extendedOperation;
    private readonly Func<TService, ClaimsPrincipal, JarvisMcpRouteValues, TInput, CancellationToken, Task<IResult>> call;

    internal JarvisMcpTool(string name, string method, string route, string description,
        Func<TService, ClaimsPrincipal, JarvisMcpRouteValues, TInput, CancellationToken, Task<IResult>> call,
        bool extendedOperation, bool hasRestRoute = true)
    {
        this.call = call;
        this.extendedOperation = extendedOperation;
        routeParameters = RoutePatternFactory.Parse(JarvisPlanningEndpoints.Prefix + route).Parameters.ToArray();
        var readOnly = method == "GET";
        ProtocolTool = new Tool
        {
            Name = name,
            Description = description,
            InputSchema = BuildSchema(),
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = readOnly,
                DestructiveHint = !readOnly,
                IdempotentHint = readOnly,
                OpenWorldHint = false
            },
            Meta = hasRestRoute ? new JsonObject { ["raceit.dev/rest"] = method + " " + JarvisPlanningEndpoints.Prefix + route } : null
        };
    }

    public override Tool ProtocolTool { get; }
    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (request.User is not { } actor || request.Services is not { } services)
                return Failure(403, "forbidden");
            services.GetRequiredService<JarvisOperationRequest>().Bind(actor);

            // Read the original object so a repeated argument cannot be collapsed into a dictionary entry.
            var arguments = request.JsonRpcRequest.Params?["arguments"] is { } node
                ? JsonSerializer.SerializeToElement(node)
                : EmptyArguments;
            if (arguments.ValueKind != JsonValueKind.Object)
                return Failure(400, "invalid_input");
            var route = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var body = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arguments.EnumerateObject())
            {
                if (routeParameters.Any(parameter => parameter.Name == item.Name))
                    route.Add(item.Name, item.Value);
                else
                    body.Add(item.Name, item.Value);
            }

            var values = new JarvisMcpRouteValues(route);
            foreach (var parameter in routeParameters)
            {
                if (IsInteger(parameter))
                {
                    if (values.Number(parameter.Name) < 1 && IsPositive(parameter))
                        return Failure(404, "not_found");
                }
                else
                    values.Text(parameter.Name);
            }

            var input = JsonSerializer.SerializeToElement(body).Deserialize<TInput>(InputJson)
                ?? throw new JsonException();
            var result = await call(services.GetRequiredService<TService>(), actor, values, input, cancellationToken);
            var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
            var data = (result as IValueHttpResult)?.Value;
            if (status >= 400)
                return Failure(status, JsonSerializer.SerializeToElement(data, OutputJson) is { ValueKind: JsonValueKind.Object } errorBody &&
                    errorBody.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                        ? error.GetString()! : "request_failed");
            return Response(status, new { status, data });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var (status, error) = ex switch
            {
                JsonException or ArgumentException or FormatException => (400, "invalid_input"),
                UnauthorizedAccessException => (403, "forbidden"),
                OpenFrontUnavailableException => (404, "front_unavailable"),
                PlanningUnavailableException => (404, "item_unavailable"),
                KeyNotFoundException => (404, "not_found"),
                ActivityChecklistRequiredException => (409, "checklist_required"),
                OpenFrontIssueManagedException => (409, "issue_managed"),
                OpenFrontConflictException or PlanningConflictException or DbUpdateConcurrencyException =>
                    (409, "revision_conflict"),
                DbUpdateException { InnerException: SqlException { Number: 1205 or 2601 or 2627 } } when extendedOperation =>
                    (409, "revision_conflict"),
                SqlException { Number: 1205 } when extendedOperation => (409, "revision_conflict"),
                BadHttpRequestException { StatusCode: 413 } => (413, "request_failed"),
                BadHttpRequestException { StatusCode: 415 } => (415, "unsupported_media_type"),
                DbUpdateException or DbException => (503, "persistence_failed"),
                _ => (503, "request_failed")
            };
            return Failure(status, error);
        }
    }

    private static CallToolResult Failure(int status, string error) => Response(status, new { status, error });

    private static CallToolResult Response(int status, object value)
    {
        var content = JsonSerializer.SerializeToElement(value, OutputJson);
        return new CallToolResult
        {
            IsError = status >= 400,
            StructuredContent = content,
            Content = [new TextContentBlock { Text = content.GetRawText() }]
        };
    }

    private JsonElement BuildSchema()
    {
        var schema = (JsonObject)InputJson.GetJsonSchemaAsNode(typeof(TInput), new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true
        });
        schema["additionalProperties"] = false;
        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        var required = schema["required"] as JsonArray ?? new JsonArray();
        foreach (var parameter in routeParameters)
        {
            var parameterSchema = new JsonObject { ["type"] = IsInteger(parameter) ? "integer" : "string" };
            if (IsPositive(parameter)) parameterSchema["minimum"] = 1;
            properties.Add(parameter.Name, parameterSchema);
            required.Add(parameter.Name);
        }
        if (typeof(TInput) == typeof(MonitorReviewRequest))
            properties["reviewedAtUtc"] = new JsonObject { ["type"] = "string", ["format"] = "date-time" };
        if (typeof(TInput) == typeof(EditProjectRequest) || typeof(TInput) == typeof(EditActivityRequest))
        {
            properties["description"] = new JsonObject { ["type"] = new JsonArray("string", "null") };
            var parent = typeof(TInput) == typeof(EditProjectRequest) ? "initiativeId" : "projectId";
            properties[parent] = new JsonObject { ["type"] = new JsonArray("integer", "null"), ["minimum"] = 1 };
        }
        if (schema["properties"] is null) schema.Add("properties", properties);
        if (schema["required"] is null && required.Count > 0) schema.Add("required", required);
        return JsonSerializer.SerializeToElement(schema);
    }

    private static bool IsInteger(RoutePatternParameterPart parameter) =>
        parameter.ParameterPolicies.Any(policy => policy.Content == "int");

    private static bool IsPositive(RoutePatternParameterPart parameter) =>
        parameter.ParameterPolicies.Any(policy => policy.Content == "min(1)");
}

internal sealed record JarvisMcpRouteValues(IReadOnlyDictionary<string, JsonElement> Values)
{
    internal int Number(string name) =>
        Values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : throw new JsonException();

    internal string Text(string name) =>
        Values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text && !text.Contains('/')
            ? text : throw new JsonException();
}
