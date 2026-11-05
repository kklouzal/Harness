internal static class CodexAuthenticationDiagnosticEndpoints
{
    internal static void MapCodexAuthenticationDiagnostics(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/api/provider-plugins/codex/authentication/diagnostics", ReadAsync);

    private static async Task<IResult> ReadAsync(
        HttpContext context, CodexWorkerProviderAdapter adapter, CurrentIdentity identity, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await adapter.DiagnoseAsync(identity.User.Id, cancellationToken);
            return Results.Json(result, statusCode: result.State == "settled"
                ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        }
        catch (ProviderAuthenticationCapacityException)
        {
            return Results.Json(new { error = "Codex is busy; authentication diagnosis requires an idle native host." },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Results.Empty; }
        catch (Exception failure) when (failure is CodexAppServerProtocolException or ProviderUnavailableException
            or IOException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
            return Results.Json(new { error = "Codex authentication diagnosis is unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
