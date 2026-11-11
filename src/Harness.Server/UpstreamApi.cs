using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// Owner-scoped upstream API (docs/api.md "Projects: GitHub upstream and pull requests"). The token
/// is write-only: requests may carry one with credential action <c>replace</c>; no response ever
/// returns it. Bodies are bounded strict JSON objects; unknown fields are rejected.
/// </summary>
internal static class UpstreamApi
{
    private const int MaximumBodyBytes = 16 * 1024;

    internal static void MapUpstream(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectId:guid}/upstream", async (Guid projectId, HttpContext context, CurrentIdentity identity,
            UpstreamService service, CancellationToken token) => await HandleAsync(context, async () =>
                await service.GetAsync(identity.User.Id, projectId, token) is { } view ? Results.Ok(view) : NotFound()));
        app.MapPut("/api/projects/{projectId:guid}/upstream", async (Guid projectId, HttpContext context, CurrentIdentity identity,
            UpstreamService service, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, required: true, token);
                return Results.Ok(await service.ConfigureAsync(identity.User.Id, projectId, ParseSettings(body!.RootElement), token));
            }));
        app.MapDelete("/api/projects/{projectId:guid}/upstream", async (Guid projectId, long? expectedRevision, HttpContext context,
            CurrentIdentity identity, UpstreamService service, CancellationToken token) => await HandleAsync(context, async () =>
            {
                if (expectedRevision is <= 0) throw Invalid("expectedRevision must be positive when supplied.");
                return await service.RemoveAsync(identity.User.Id, projectId, expectedRevision, token) switch
                {
                    true => Results.NoContent(),
                    false => Results.Conflict(new { error = "The upstream settings changed. Reload before removing them.", code = "settings_conflict" }),
                    // The store answers the same for a project without an upstream and for one that is not the caller's.
                    null => Results.NotFound(new { error = "This project has no GitHub upstream to remove, or the project was not found.", code = "upstream_not_configured" })
                };
            }));
        app.MapPost("/api/projects/{projectId:guid}/upstream/sync", async (Guid projectId, HttpContext context, CurrentIdentity identity,
            UpstreamService service, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var result = await service.SyncFromUpstreamAsync(identity.User.Id, projectId, token);
                return Results.Ok(new
                {
                    status = result.Status switch
                    {
                        UpstreamSyncStatus.UpToDate => "up_to_date",
                        UpstreamSyncStatus.FastForwarded => "fast_forwarded",
                        _ => "diverged"
                    },
                    upstreamCommit = result.UpstreamCommit,
                    localCommit = result.LocalCommit,
                    message = result.Message
                });
            }));
        app.MapGet("/api/conversations/{conversationId:guid}/pull-request", async (Guid conversationId, HttpContext context,
            CurrentIdentity identity, UpstreamService service, CancellationToken token) => await HandleAsync(context, async () =>
                Results.Ok(new { pullRequest = await service.GetPullRequestAsync(identity.User.Id, conversationId, token) })));
        app.MapPost("/api/conversations/{conversationId:guid}/pull-request", async (Guid conversationId, HttpContext context,
            CurrentIdentity identity, UpstreamService service, CancellationToken token) => await HandleAsync(context, async () =>
            {
                string? link = null;
                using (var body = await ReadBodyAsync(context, required: false, token))
                    if (body is not null)
                    {
                        var fields = Fields(body.RootElement, ["conversationUrl"]);
                        if (fields.Contains("conversationUrl")) link = NullableString(body.RootElement, "conversationUrl");
                    }
                var result = await service.OpenPullRequestAsync(identity.User.Id, conversationId, link, token);
                return Results.Ok(new { pullRequest = result.PullRequest, created = result.Created, push = PushName(result.Push) });
            }));
    }

    internal static string PushName(UpstreamPushOutcome outcome) => outcome switch
    {
        UpstreamPushOutcome.Created => "created",
        UpstreamPushOutcome.FastForwarded => "fast_forwarded",
        UpstreamPushOutcome.Forced => "forced",
        UpstreamPushOutcome.UpToDate => "up_to_date",
        _ => "rejected"
    };

    private static UpstreamSettingsUpdate ParseSettings(JsonElement value)
    {
        try { return ParseSettingsFields(value); }
        catch (Exception failure) when (failure is InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw InvalidShape();
        }
    }

    private static UpstreamSettingsUpdate ParseSettingsFields(JsonElement value)
    {
        var fields = Fields(value, ["expectedRevision", "url", "defaultBranch", "branchPrefix", "autoUpdatePullRequests",
            "fetchIntervalSeconds", "credentialAction", "token"]);
        if (!fields.Contains("url") || !fields.Contains("autoUpdatePullRequests") || !fields.Contains("fetchIntervalSeconds"))
            throw Invalid("url, autoUpdatePullRequests and fetchIntervalSeconds are required (fetchIntervalSeconds may be null).");
        long? revision = value.TryGetProperty("expectedRevision", out var expected) && expected.ValueKind != JsonValueKind.Null
            ? expected.GetInt64() : null;
        int? interval = value.GetProperty("fetchIntervalSeconds").ValueKind == JsonValueKind.Null
            ? null : value.GetProperty("fetchIntervalSeconds").GetInt32();
        return new(revision, NullableString(value, "url") ?? throw Invalid("url is required."), NullableString(value, "defaultBranch"),
            NullableString(value, "branchPrefix"), value.GetProperty("autoUpdatePullRequests").GetBoolean(), interval,
            NullableString(value, "credentialAction") ?? "keep", NullableString(value, "token"));
    }

    private static string? NullableString(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind == JsonValueKind.String ? field.GetString() : throw Invalid($"{name} must be a string or null.");

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (UpstreamException failure)
        {
            if (failure.RetryAt is { } retryAt)
                context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling((retryAt - DateTimeOffset.UtcNow).TotalSeconds))
                    .ToString(CultureInfo.InvariantCulture);
            return Results.Json(new { error = failure.Message, code = failure.Code, retryAt = failure.RetryAt },
                statusCode: Status(failure.Code));
        }
    }

    // Only the body's shape maps to invalid_request: the same exception types from the service are
    // defects and propagate as server errors instead of being reported as the caller's mistake.
    private static UpstreamException InvalidShape() =>
        Invalid("The request must be one bounded JSON object with the documented fields and types. No credential is returned.");

    internal static int Status(string code) => code switch
    {
        "project_not_found" or "not_coding_conversation" => 404,
        "invalid_settings" or "invalid_request" or "invalid_branch" or "invalid_project" => 400,
        "settings_conflict" or "repository_change_blocked" or "remote_branch_changed" or "remote_branch_diverged"
            or "branch_record_conflict" or "repository_not_empty" or "default_branch_checked_out" or "default_branch_diverged"
            or "upstream_history_mismatch" or "no_upstream" or "credential_missing" or "pull_request_merged" => 409,
        "rate_limited" => 429,
        "credential_storage_unavailable" or "sandbox_unavailable" or "repository_unavailable" or "storage_offline" => 503,
        "github_unavailable" or "network_unavailable" or "git_timed_out" or "github_protocol" or "git_protocol"
            or "github_failed" or "git_failed" or "git_unsettled" => 502,
        _ => 422
    };

    private static async Task<JsonDocument?> ReadBodyAsync(HttpContext context, bool required, CancellationToken token)
    {
        if (!required && context.Request.ContentLength is 0 or null && !context.Request.HasJsonContentType()) return null;
        if (!context.Request.HasJsonContentType()) throw Invalid("Send a JSON object with Content-Type application/json.");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaximumBodyBytes;
        await using var bounded = new BoundedReadStream(context.Request.Body, MaximumBodyBytes,
            () => Invalid("The request body exceeds 16 KiB."), leaveOpen: true);
        try { return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 3 }, token); }
        catch (JsonException) { throw InvalidShape(); }
    }

    private static HashSet<string> Fields(JsonElement value, string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("The request body must be a JSON object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.Add(field.Name))
                throw Invalid($"Unknown or repeated field. Accepted fields: {string.Join(", ", allowed)}.");
        return fields;
    }

    private static IResult NotFound() => Results.NotFound(new { error = "The project was not found.", code = "project_not_found" });

    private static UpstreamException Invalid(string message) => new("invalid_request", message);
}

/// <summary>
/// <c>/pr</c> on every surface (web composer and Cloak): pushes this coding conversation's branch
/// and opens or updates its pull request. Available in coding conversations whose project has an
/// upstream; anyone who can talk to the agent there may use it (GAP-REPORT §1).
/// </summary>
// Dependencies are resolved on first use: the command registry is built at startup for
// adapter discovery, before workspace and upstream configuration are needed.
internal sealed class UpstreamCommands(IServiceProvider services) : ICommandModule
{
    private UpstreamService Service => services.GetRequiredService<UpstreamService>();
    private UpstreamStore Store => services.GetRequiredService<UpstreamStore>();
    private IUpstreamProjectDirectory Directory => services.GetRequiredService<IUpstreamProjectDirectory>();

    public IEnumerable<CommandDefinition> Commands =>
    [
        new("pr", "Open or update this conversation's pull request", CommandKind.Control, OpenAsync,
            Availability: AvailableAsync, HelpSummary: "push this branch and open or update its pull request"),
    ];

    // Database rows only: listing commands (each time the composer's menu opens, /help) must neither read the
    // repository nor start the owner's Pod, and must not fail when the Pod cannot start.
    private async ValueTask<bool> AvailableAsync(CommandRoute route, CommandSurface surface, CancellationToken cancellationToken) =>
        !route.IsSubagentChild
        && await Directory.FindConversationProjectAsync(route.OwnerUserId, route.ConversationId, cancellationToken) is { } project
        && await Store.GetAsync(route.OwnerUserId, project, cancellationToken) is not null;

    private async Task<CommandResult> OpenAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        // The registry refuses arguments: the definition declares none.
        var route = invocation.RequiredRoute;
        try
        {
            var result = await Service.OpenPullRequestAsync(route.OwnerUserId, route.ConversationId, null, cancellationToken);
            var pull = result.PullRequest;
            var forced = result.Push == UpstreamPushOutcome.Forced ? " (the branch was rewritten, so it was force-updated with a lease)" : string.Empty;
            return CommandResult.Completed(result.Created ? "command_pull_request_opened" : "command_pull_request_updated",
                (result.Created ? $"Opened pull request #{pull.Number}: {pull.Url}" : $"Pull request #{pull.Number} is up to date: {pull.Url}")
                + $"\nPushed {pull.RemoteBranch} at {pull.PushedCommit?[..12]}{forced}.");
        }
        catch (UpstreamException failure)
        {
            return CommandResult.Failed("command_pull_request_failed", failure.Message);
        }
    }
}
