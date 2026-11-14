using Microsoft.AspNetCore.Http.Features;
using System.Text.Json;

// Settings → eBay (docs/ebay.md, docs/api.md): Administrator only. Responses never carry the Client Secret.
internal static class EbayEndpoints
{
    private const int MaximumBodyBytes = 8 * 1024;

    internal static IEndpointRouteBuilder MapEbay(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/ebay/settings", async (HttpContext context, EbayService service, CancellationToken token) =>
            await HandleAsync(context, () => service.SettingsAsync(token))).RequireAdministrator();
        app.MapPut("/api/ebay/settings", async (HttpContext context, CurrentIdentity identity, EbayService service, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var value = body.RootElement;
                var fields = Fields(value, ["expectedRevision", "enabled", "marketplace", "credentialAction", "clientId", "clientSecret"]);
                if (!fields.Contains("expectedRevision") || !fields.Contains("enabled") || !fields.Contains("marketplace")) throw Invalid();
                return await service.UpdateAsync(identity.User.Id, new EbaySettingsUpdate(value.GetProperty("expectedRevision").GetGuid(),
                    value.GetProperty("enabled").GetBoolean(), value.GetProperty("marketplace").GetString()!,
                    value.TryGetProperty("credentialAction", out var action) ? action.GetString()! : "keep",
                    OptionalString(value, "clientId"), OptionalString(value, "clientSecret")), token);
            })).RequireAdministrator();
        app.MapPost("/api/ebay/test", async (HttpContext context, EbayService service, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                if (!Fields(body.RootElement, ["expectedRevision"]).Contains("expectedRevision")) throw Invalid();
                return await service.TestAsync(body.RootElement.GetProperty("expectedRevision").GetGuid(), token);
            })).RequireAdministrator();
        return app;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<EbaySettingsResponse>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await operation()); }
        catch (EbayException failure)
        {
            var status = failure.Code switch
            {
                "settings_conflict" or "settings_changed" => 409,
                "invalid_settings" or "invalid_request" => 400,
                "busy" or "rate_limited" => 429,
                _ => 503
            };
            return Results.Json(new { error = failure.Message, code = failure.Code, retryAt = failure.RetryAt }, statusCode: status);
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { return Results.BadRequest(new { error = "eBay settings must be one bounded JSON object with the expected field types. No credential is returned.", code = "invalid_request" }); }
    }

    private static string? OptionalString(JsonElement value, string field) =>
        value.TryGetProperty(field, out var found) && found.ValueKind != JsonValueKind.Null ? found.GetString() : null;

    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) throw Invalid();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaximumBodyBytes;
        await using var bounded = new BoundedReadStream(context.Request.Body, MaximumBodyBytes, Invalid, leaveOpen: true);
        return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 3 }, token);
    }

    private static HashSet<string> Fields(JsonElement value, string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.Add(field.Name)) throw Invalid();
        return fields;
    }

    private static EbayException Invalid() => new("invalid_request", "eBay settings request fields or content type are invalid; send one bounded JSON object.");
}
