using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

internal static class ApiErrors
{
    internal static IServiceCollection AddApiErrors(this IServiceCollection services)
    {
        services.AddProblemDetails(options => options.CustomizeProblemDetails = CustomizeProblemDetails);
        return services;
    }

    internal static WebApplication UseApiErrors(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            StatusCodeSelector = exception => exception switch
            {
                BadHttpRequestException badRequest => badRequest.StatusCode,
                // A remote project's share is offline: an actionable, retryable refusal.
                ProjectStorageOfflineException => StatusCodes.Status503ServiceUnavailable,
                // The owner's execution environment or its storage cannot be used: stated plainly, with no fallback.
                OwnerRuntimeUnavailableException => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError
            }
        });
        app.UseStatusCodePages();
        return app;
    }

    /// <summary>
    /// 404 for a row of the caller's own that is absent. A foreign row answers with exactly this too, so the text never
    /// says which it is. <paramref name="what"/> is the thing in the words the web uses ("conversation", "scheduled job").
    /// </summary>
    internal static IResult NotFound(string what) =>
        Results.NotFound(new { error = $"This {what} no longer exists or is not yours. It may have been deleted elsewhere: reload to see what is there now." });

    /// <summary>404 for an absent row that belongs to the instance, not to an account (a shared provider, an account, a channel account).</summary>
    internal static IResult Missing(string what) =>
        Results.NotFound(new { error = $"This {what} no longer exists. It may have been removed elsewhere: reload to see what is there now." });

    /// <summary>404 for a provider outside the caller's union: absent, another account's own, or (for a User) a disabled shared one.</summary>
    internal static IResult ProviderNotFound() => Results.NotFound(new
    {
        error = "This provider no longer exists or is not available to you. It may have been removed or disabled elsewhere: reload to see the current providers."
    });

    internal static Task WriteAsync(HttpResponse response, int statusCode, string? error = null)
    {
        response.StatusCode = statusCode;
        response.ContentType = "application/json";
        return response.WriteAsJsonAsync(new { error = error ?? MessageFor(statusCode) });
    }

    private static void CustomizeProblemDetails(ProblemDetailsContext context)
    {
        if (!context.HttpContext.Request.Path.StartsWithSegments(
                "/api", StringComparison.Ordinal)) return;

        var statusCode = context.HttpContext.Response.StatusCode;
        context.ProblemDetails.Status = null;
        context.ProblemDetails.Title = null;
        context.ProblemDetails.Type = null;
        context.ProblemDetails.Detail = null;
        context.ProblemDetails.Instance = null;
        context.ProblemDetails.Extensions.Clear();
        if (context.Exception is ProjectStorageOfflineException offline)
        {
            context.ProblemDetails.Extensions["error"] = offline.Message;
            context.ProblemDetails.Extensions["code"] = ProjectStorageOfflineException.Code;
            context.ProblemDetails.Extensions["projectId"] = offline.ProjectId;
            return;
        }
        if (context.Exception is OwnerRuntimeUnavailableException unavailable)
        {
            context.ProblemDetails.Extensions["error"] = unavailable.Message;
            context.ProblemDetails.Extensions["code"] = unavailable.Code;
            return;
        }
        context.ProblemDetails.Extensions["error"] = MessageFor(statusCode);
    }

    private static string MessageFor(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "The request body is invalid.",
        StatusCodes.Status404NotFound => "The requested API resource was not found.",
        StatusCodes.Status405MethodNotAllowed => "The HTTP method is not allowed for this API resource.",
        StatusCodes.Status415UnsupportedMediaType => "The request content type is not supported.",
        StatusCodes.Status500InternalServerError => "An unexpected server error occurred.",
        StatusCodes.Status503ServiceUnavailable => "The API service is unavailable.",
        _ => "The API request failed."
    };
}
