using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record GitHubRepositoryInfo(
    string Owner,
    string Name,
    string DefaultBranch,
    bool Private,
    bool Archived,
    bool? CanPush,
    DateTimeOffset? TokenExpiresAt);

internal sealed record GitHubPullRequest(
    int Number,
    string State,
    bool Merged,
    DateTimeOffset? MergedAt,
    DateTimeOffset? ClosedAt,
    string? MergeCommit,
    string HtmlUrl,
    string HeadRef,
    string HeadCommit,
    string BaseRef,
    string Title,
    string? Body);

/// <summary>Result of a conditional pull-request read: unchanged since <c>ETag</c>, or the new state.</summary>
internal sealed record GitHubPullRequestRead(GitHubPullRequest? PullRequest, string? ETag)
{
    internal bool NotModified => PullRequest is null;
}

/// <summary>
/// One source of a commit's CI results (commit statuses, or check runs): how many GitHub reports
/// (<c>Total</c>), how many this read saw (at most one page of 100), and how those ended.
/// Completed check runs that are neutral, skipped or stale count only toward the totals.
/// </summary>
internal sealed record GitHubChecksPart(int Total, int Seen, int Failed, int Pending, int Succeeded);

/// <summary>A conditional checks read: unchanged since <c>ETag</c> (<c>Part</c> null), or the new summary.</summary>
internal sealed record GitHubChecksRead(GitHubChecksPart? Part, string? ETag)
{
    internal bool NotModified => Part is null;
}

/// <summary>
/// Typed GitHub REST client for the upstream workflow (no Octokit: eight fixed endpoints do not
/// justify a dependency and its transitive surface). Fixed API host (<see cref="UpstreamEndpoints"/>),
/// pinned <c>X-GitHub-Api-Version</c>, no redirects or cookies, a 20-second deadline (headers and
/// body) and a 1 MiB response bound per request. Primary (<c>X-RateLimit-Remaining: 0</c>) and secondary
/// (<c>Retry-After</c>) limits block further requests with the same credential until the reported
/// time, without contacting GitHub. Error bodies contribute only GitHub's own bounded message.
/// The token is sent only in the Authorization header and is never logged (this client is not an
/// IHttpClientFactory client, whose handlers log request lines).
/// </summary>
internal sealed class GitHubClient : IDisposable
{
    internal const string ApiVersion = "2022-11-28";
    internal const int MaximumResponseBytes = 1_048_576;
    internal const int MaximumTitleLength = 256;
    internal const int MaximumBodyLength = 65_536;
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultSecondaryBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromHours(1);
    private const int MaximumMessageLength = 300;

    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly Uri apiBase;
    private readonly TimeProvider clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> blockedUntil = new(StringComparer.Ordinal);
    private readonly TimeSpan requestTimeout;

    public GitHubClient(UpstreamEndpoints endpoints, TimeProvider clock) : this(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxResponseHeadersLength = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = Timeout.InfiniteTimeSpan }, endpoints, clock) => ownsClient = true;

    internal GitHubClient(HttpClient client, UpstreamEndpoints endpoints, TimeProvider clock, TimeSpan? requestTimeout = null)
    {
        this.client = client;
        apiBase = endpoints.ApiBase;
        this.clock = clock;
        this.requestTimeout = requestTimeout ?? RequestTimeout;
    }

    /// <summary>Reads the repository with the token (or anonymously), proving at least read access.</summary>
    internal async Task<GitHubRepositoryInfo> GetRepositoryAsync(GitHubRepository repository, string? token,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"repos/{repository.FullName}", token, null, null, cancellationToken);
        using var document = await ReadAsync(response, cancellationToken);
        DateTimeOffset? expires = null;
        // Fine-grained and expiring classic tokens report their expiry on every response.
        // The header reads like "2026-12-31 23:59:59 UTC" (or a numeric offset).
        if (response.Headers.TryGetValues("github-authentication-token-expiration", out var values)
            && values.First().Trim() is { Length: <= 64 } text
            && DateTimeOffset.TryParse(text.EndsWith(" UTC", StringComparison.Ordinal) ? text[..^4] : text,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            expires = parsed;
        try
        {
            var root = document.RootElement;
            var owner = root.GetProperty("owner").GetProperty("login").GetString();
            var name = root.GetProperty("name").GetString();
            var defaultBranch = root.GetProperty("default_branch").GetString();
            if (!GitHubRepository.IsOwner(owner) || !GitHubRepository.IsName(name) || !UpstreamRefNames.IsBranch(defaultBranch))
                throw Protocol();
            bool? canPush = root.TryGetProperty("permissions", out var permissions) && permissions.ValueKind == JsonValueKind.Object
                && permissions.TryGetProperty("push", out var push) && push.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? push.GetBoolean() : null;
            return new(owner!, name!, defaultBranch!, root.GetProperty("private").GetBoolean(),
                root.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True, canPush, expires);
        }
        catch (Exception failure) when (failure is KeyNotFoundException or InvalidOperationException)
        {
            throw Protocol();
        }
    }

    /// <summary>Lists one open pull request, proving the token can read pull requests (Pull requests: Read).</summary>
    internal async Task ProbePullRequestAccessAsync(GitHubRepository repository, string token, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"repos/{repository.FullName}/pulls?state=open&per_page=1",
            token, null, null, cancellationToken);
        using var document = await ReadAsync(response, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw Protocol();
    }

    internal async Task<GitHubPullRequest> CreatePullRequestAsync(GitHubRepository repository, string token, string head,
        string baseBranch, string title, string body, CancellationToken cancellationToken)
    {
        if (title.Length is < 1 or > MaximumTitleLength || body.Length > MaximumBodyLength)
            throw new ArgumentException("Pull request title or body exceeds GitHub's limits.");
        using var response = await SendAsync(HttpMethod.Post, $"repos/{repository.FullName}/pulls", token,
            new { title, head, @base = baseBranch, body, maintainer_can_modify = false }, null, cancellationToken);
        using var document = await ReadAsync(response, cancellationToken);
        return ParsePullRequest(document.RootElement);
    }

    /// <summary>Conditional read: with a stored ETag an unchanged pull request costs no rate allowance (304).</summary>
    internal async Task<GitHubPullRequestRead> GetPullRequestAsync(GitHubRepository repository, string token, int number,
        string? etag, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"repos/{repository.FullName}/pulls/{number}", token, null,
            etag, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified) return new(null, etag);
        using var document = await ReadAsync(response, cancellationToken);
        var newTag = response.Headers.ETag?.ToString();
        return new(ParsePullRequest(document.RootElement), newTag is { Length: <= 200 } ? newTag : null);
    }

    /// <summary>Pull requests whose head is <c>owner:branch</c> in this repository (newest first, at most 10).</summary>
    internal async Task<IReadOnlyList<GitHubPullRequest>> ListPullRequestsForHeadAsync(GitHubRepository repository,
        string token, string branch, string state, CancellationToken cancellationToken)
    {
        if (state is not ("open" or "closed" or "all")) throw new ArgumentException("Unknown state.", nameof(state));
        var head = Uri.EscapeDataString($"{repository.Owner}:{branch}");
        using var response = await SendAsync(HttpMethod.Get,
            $"repos/{repository.FullName}/pulls?state={state}&head={head}&sort=created&direction=desc&per_page=10",
            token, null, null, cancellationToken);
        using var document = await ReadAsync(response, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw Protocol();
        return document.RootElement.EnumerateArray().Select(ParsePullRequest)
            .Where(pull => pull.HeadRef == branch).ToArray();
    }

    internal async Task<GitHubPullRequest> UpdatePullRequestBodyAsync(GitHubRepository repository, string token, int number,
        string body, CancellationToken cancellationToken)
    {
        if (body.Length > MaximumBodyLength) throw new ArgumentException("Pull request body exceeds GitHub's limit.");
        using var response = await SendAsync(HttpMethod.Patch, $"repos/{repository.FullName}/pulls/{number}", token,
            new { body }, null, cancellationToken);
        using var document = await ReadAsync(response, cancellationToken);
        return ParsePullRequest(document.RootElement);
    }

    internal const int ChecksPageSize = 100;

    /// <summary>
    /// The combined commit status of <paramref name="commit"/> (one page: GitHub returns the latest
    /// status of each context). Fine-grained tokens need <c>Commit statuses: Read</c>. Conditional
    /// with <paramref name="etag"/>: unchanged statuses cost no rate allowance.
    /// </summary>
    internal async Task<GitHubChecksRead> GetCommitStatusesAsync(GitHubRepository repository, string token, string commit,
        string? etag, CancellationToken cancellationToken)
    {
        if (!UpstreamRefNames.IsCommit(commit)) throw new ArgumentException("A full commit ID is required.", nameof(commit));
        using var response = await SendAsync(HttpMethod.Get,
            $"repos/{repository.FullName}/commits/{commit}/status?per_page={ChecksPageSize}", token, null, etag, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified) return new(null, etag);
        using var document = await ReadAsync(response, cancellationToken);
        try
        {
            var root = document.RootElement;
            var total = root.GetProperty("total_count").GetInt32();
            var statuses = root.GetProperty("statuses");
            if (total < 0 || statuses.ValueKind != JsonValueKind.Array) throw Protocol();
            int seen = 0, failed = 0, pending = 0, succeeded = 0;
            foreach (var status in statuses.EnumerateArray())
            {
                seen++;
                switch (status.GetProperty("state").GetString())
                {
                    case "success": succeeded++; break;
                    case "pending": pending++; break;
                    case "failure" or "error": failed++; break;
                    default: throw Protocol();
                }
            }
            return new(new(Math.Max(total, seen), seen, failed, pending, succeeded), Tag(response));
        }
        catch (Exception failure) when (failure is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Protocol();
        }
    }

    /// <summary>
    /// The check runs of <paramref name="commit"/> (GitHub Actions and other apps; the latest run of
    /// each check, one page of 100). GitHub offers this endpoint to classic tokens and apps, not to
    /// fine-grained personal access tokens, which are refused (<c>permission_missing</c>).
    /// </summary>
    internal async Task<GitHubChecksRead> GetCheckRunsAsync(GitHubRepository repository, string token, string commit,
        string? etag, CancellationToken cancellationToken)
    {
        if (!UpstreamRefNames.IsCommit(commit)) throw new ArgumentException("A full commit ID is required.", nameof(commit));
        using var response = await SendAsync(HttpMethod.Get,
            $"repos/{repository.FullName}/commits/{commit}/check-runs?filter=latest&per_page={ChecksPageSize}", token, null, etag,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified) return new(null, etag);
        using var document = await ReadAsync(response, cancellationToken);
        try
        {
            var root = document.RootElement;
            var total = root.GetProperty("total_count").GetInt32();
            var runs = root.GetProperty("check_runs");
            if (total < 0 || runs.ValueKind != JsonValueKind.Array) throw Protocol();
            int seen = 0, failed = 0, pending = 0, succeeded = 0;
            foreach (var run in runs.EnumerateArray())
            {
                seen++;
                if (run.GetProperty("status").GetString() != "completed")
                {
                    pending++;
                    continue;
                }
                var conclusion = run.TryGetProperty("conclusion", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                if (conclusion == "success") succeeded++;
                else if (conclusion is "failure" or "timed_out" or "cancelled" or "action_required" or "startup_failure") failed++;
            }
            return new(new(Math.Max(total, seen), seen, failed, pending, succeeded), Tag(response));
        }
        catch (Exception failure) when (failure is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Protocol();
        }
    }

    private static string? Tag(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString() is { Length: <= 200 } tag ? tag : null;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? json,
        string? etag, CancellationToken cancellationToken)
    {
        var key = CredentialKey(token);
        var now = clock.GetUtcNow();
        if (blockedUntil.TryGetValue(key, out var until))
        {
            if (until > now) throw RateLimited(until);
            blockedUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(key, until));
        }
        using var request = new HttpRequestMessage(method, new Uri(apiBase, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Harness", "1"));
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        if (json is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        // One deadline covers the headers and the whole body: a success body is buffered (bounded)
        // here, and an error body is read here, so no caller ever waits on GitHub past it.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(requestTimeout);
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw TimedOut(); }
        catch (HttpRequestException)
        { throw new UpstreamException("github_unavailable", "GitHub could not be reached. Check the server's network access and retry."); }
        try
        {
            ObserveRateLimit(response, key);
            if (response.StatusCode == HttpStatusCode.NotModified) return response;
            if (response.IsSuccessStatusCode)
            {
                if (response.Content.Headers.ContentLength is > MaximumResponseBytes) throw TooLarge();
                await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, deadline.Token);
                return response;
            }
            throw await MapFailureAsync(response, key, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            throw TimedOut();
        }
        catch (HttpRequestException)
        {
            response.Dispose();
            throw new UpstreamException("github_unavailable", "GitHub's answer could not be read in full (or exceeded the 1 MiB limit). Retry later.");
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private void ObserveRateLimit(HttpResponseMessage response, string key)
    {
        var now = clock.GetUtcNow();
        DateTimeOffset? until = null;
        var status = (int)response.StatusCode;
        if (Header(response, "x-ratelimit-remaining") == "0"
            && long.TryParse(Header(response, "x-ratelimit-reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset))
            until = DateTimeOffset.FromUnixTimeSeconds(Math.Min(reset, now.Add(MaximumBackoff).ToUnixTimeSeconds()));
        else if (status is 403 or 429 && response.Headers.RetryAfter is { } retry)
            until = retry.Delta is { } delta ? now.Add(delta < MaximumBackoff ? delta : MaximumBackoff)
                : retry.Date is { } date ? (date < now.Add(MaximumBackoff) ? date : now.Add(MaximumBackoff)) : null;
        else if (status == 429)
            until = now.Add(DefaultSecondaryBackoff);
        if (until is { } value && value > now) blockedUntil[key] = value;
    }

    private async Task<Exception> MapFailureAsync(HttpResponseMessage response, string key, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var message = await ErrorMessageAsync(response, cancellationToken);
        if (status is 403 or 429 && blockedUntil.TryGetValue(key, out var until) && until > clock.GetUtcNow())
            return RateLimited(until);
        // A secondary limit without Retry-After: back off for a minute (GitHub's guidance).
        if (status == 403 && message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            until = clock.GetUtcNow().Add(DefaultSecondaryBackoff);
            blockedUntil[key] = until;
            return RateLimited(until);
        }
        return status switch
        {
            401 => new UpstreamException("credentials_rejected",
                "GitHub rejected the token (expired, revoked or mistyped). Replace it in the project's upstream settings."),
            403 => new UpstreamException("permission_missing",
                $"GitHub refused this with the saved token ({message}). Use a fine-grained token for this repository with Contents: Read and write and Pull requests: Read and write."),
            404 => new UpstreamException("repository_not_found",
                "GitHub did not find the repository or pull request, or the token cannot see it. Check the upstream URL and the token's repository access."),
            301 or 302 or 307 or 308 => new UpstreamException("repository_moved",
                "GitHub redirected the request (the repository was probably renamed or moved). Update the upstream URL."),
            422 when message.Contains("A pull request already exists", StringComparison.OrdinalIgnoreCase) =>
                new UpstreamException("pull_request_exists", "A pull request for this branch already exists on GitHub."),
            422 when message.Contains("No commits between", StringComparison.OrdinalIgnoreCase) =>
                new UpstreamException("no_commits", "The branch has no commits beyond the default branch, so there is nothing to review yet."),
            422 => new UpstreamException("github_validation_failed", $"GitHub rejected the request: {message}"),
            >= 500 => new UpstreamException("github_unavailable", "GitHub is temporarily unavailable. Retry later."),
            _ => new UpstreamException("github_failed", $"GitHub returned HTTP {status}: {message}")
        };
    }

    // GitHub error bodies are {message, errors:[{message|code}]}; only that bounded text is used.
    private static async Task<string> ErrorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await ReadAsync(response, cancellationToken, requireSuccess: false);
            var root = document.RootElement;
            var parts = new List<string>();
            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                parts.Add(message.GetString()!);
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                foreach (var error in errors.EnumerateArray().Take(3))
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var detail)
                        && detail.ValueKind == JsonValueKind.String)
                        parts.Add(detail.GetString()!);
            var text = UpstreamException.Excerpt(string.Join("; ", parts), MaximumMessageLength);
            return text.Length == 0 ? "no details" : text;
        }
        // JsonElement.GetString throws InvalidOperationException for an unpaired surrogate escape.
        catch (Exception failure) when (failure is JsonException or UpstreamException or HttpRequestException or IOException
                                            or InvalidOperationException)
        {
            return "no details";
        }
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken,
        bool requireSuccess = true)
    {
        if (requireSuccess && !response.IsSuccessStatusCode) throw Protocol();
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes) throw TooLarge();
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))) throw Protocol();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(stream, MaximumResponseBytes, TooLarge, leaveOpen: true);
        try { return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken); }
        catch (JsonException) { throw Protocol(); }
    }

    private static GitHubPullRequest ParsePullRequest(JsonElement value)
    {
        try
        {
            var number = value.GetProperty("number").GetInt32();
            var state = value.GetProperty("state").GetString();
            var mergedAt = OptionalTime(value, "merged_at");
            var merged = value.TryGetProperty("merged", out var flag) && flag.ValueKind == JsonValueKind.True || mergedAt is not null;
            var mergeCommit = value.TryGetProperty("merge_commit_sha", out var sha) && sha.ValueKind == JsonValueKind.String
                ? sha.GetString() : null;
            var url = value.GetProperty("html_url").GetString();
            var head = value.GetProperty("head");
            var headRef = head.GetProperty("ref").GetString();
            var headCommit = head.GetProperty("sha").GetString();
            var baseRef = value.GetProperty("base").GetProperty("ref").GetString();
            var title = value.GetProperty("title").GetString() ?? string.Empty;
            var body = value.TryGetProperty("body", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            if (number < 1 || state is not ("open" or "closed") || !UpstreamRefNames.IsBranch(headRef)
                || !UpstreamRefNames.IsCommit(headCommit) || !UpstreamRefNames.IsBranch(baseRef)
                || url is null || url.Length > 500 || !url.StartsWith("https://", StringComparison.Ordinal)
                || mergeCommit is not null && !UpstreamRefNames.IsCommit(mergeCommit))
                throw Protocol();
            return new(number, state, merged, mergedAt, OptionalTime(value, "closed_at"), mergeCommit, url, headRef!,
                headCommit!, baseRef!, TextBounds.Truncate(title, MaximumTitleLength),
                body is { Length: <= MaximumBodyLength } ? body : null);
        }
        catch (Exception failure) when (failure is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Protocol();
        }
    }

    private static DateTimeOffset? OptionalTime(JsonElement value, string name) =>
        value.TryGetProperty(name, out var time) && time.ValueKind == JsonValueKind.String ? time.GetDateTimeOffset() : null;

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;

    // Rate limits are per credential; a hash keys the block without retaining the token.
    private static string CredentialKey(string? token) =>
        token is null ? "anonymous" : Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static UpstreamException RateLimited(DateTimeOffset until) => new("rate_limited",
        $"GitHub's rate limit for this token is exhausted until {until.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC; Harness waits until then.", until);

    private static UpstreamException Protocol() =>
        new("github_protocol", "GitHub returned a response Harness could not interpret. Retry later.");

    private static UpstreamException TimedOut() =>
        new("github_unavailable", "GitHub did not answer in time. Retry later.");

    private static UpstreamException TooLarge() =>
        new("github_protocol", "GitHub's response exceeded the 1 MiB safety limit.");

    public void Dispose()
    {
        if (ownsClient) client.Dispose();
    }
}
