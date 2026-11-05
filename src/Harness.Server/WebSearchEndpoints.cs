using Microsoft.AspNetCore.Http.Features;
using System.Text.Json;

internal static class WebSearchEndpoints
{
    internal static IEndpointRouteBuilder MapWebSearch(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/web-search/settings", async (HttpContext context, CurrentIdentity identity, WebSearchService service, CancellationToken token) =>
            await HandleAsync(context, () => service.SettingsAsync(identity.User.Id, token))).RequireAdministrator();
        app.MapPut("/api/web-search/settings", async (HttpContext context, CurrentIdentity identity, WebSearchService service, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var fields = Fields(body.RootElement, ["expectedRevision", "enabled", "safeSearch", "country", "language", "keyAction", "apiKey"]);
                var value = body.RootElement;
                if (!fields.Contains("expectedRevision") || !fields.Contains("enabled") || !fields.Contains("safeSearch")
                    || !fields.Contains("country") || !fields.Contains("language")) throw Invalid();
                var request = new WebSearchSettingsUpdate(value.GetProperty("expectedRevision").GetGuid(),
                    value.GetProperty("enabled").GetBoolean(), value.GetProperty("safeSearch").GetString()!,
                    value.GetProperty("country").GetString()!, value.GetProperty("language").GetString()!,
                    value.TryGetProperty("keyAction", out var action) ? action.GetString()! : "keep",
                    value.TryGetProperty("apiKey", out var key) && key.ValueKind != JsonValueKind.Null ? key.GetString() : null);
                return await service.UpdateAsync(identity.User.Id, request, token);
            })).RequireAdministrator();
        app.MapPost("/api/web-search/test", async (HttpContext context, CurrentIdentity identity, WebSearchService service, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                if (!Fields(body.RootElement, ["expectedRevision"]).Contains("expectedRevision")) throw Invalid();
                return await service.TestAsync(identity.User.Id, body.RootElement.GetProperty("expectedRevision").GetGuid(), token);
            })).RequireAdministrator();
        return app;
    }
    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<WebSearchSettingsResponse>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await operation()); }
        catch (WebSearchException failure)
        {
            var status = failure.Code switch
            {
                "settings_conflict" or "settings_changed" => 409,
                "invalid_settings" or "invalid_request" or "invalid_arguments" => 400,
                "busy" or "rate_limited" => 429,
                _ => 503
            };
            return Results.Json(new { error = failure.Message, code = failure.Code, retryAt = failure.RetryAt }, statusCode: status);
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { return Results.BadRequest(new { error = "Web Search settings must be a valid bounded JSON object with the expected field types. No new credential is returned.", code = "invalid_request" }); }
    }
    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) throw Invalid();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 16 * 1024;
        await using var bounded = new BoundedReadStream(context.Request.Body, 16 * 1024, Invalid, leaveOpen: true);
        return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 3 }, token);
    }
    private static HashSet<string> Fields(JsonElement value, string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject()) if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.Add(field.Name)) throw Invalid();
        return fields;
    }
    private static WebSearchException Invalid() => new("invalid_request", "Web Search request fields or content type are invalid; send one bounded JSON object.");
}
