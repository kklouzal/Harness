using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Harness.Server.Tests;

/// <summary>A Kestrel server on an ephemeral loopback port with one request delegate.</summary>
internal sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private LoopbackHttpServer(WebApplication app, Uri baseAddress)
    {
        _app = app;
        BaseAddress = baseAddress;
    }

    internal Uri BaseAddress { get; }

    internal static async Task<LoopbackHttpServer> StartAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(handler);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new(app, new Uri(address.TrimEnd('/') + "/"));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Runs the real git CLI for fixture setup (never through Harness's runners).</summary>
internal static class FixtureGit
{
    internal static string Run(string? gitDirectory, params string[] arguments) => Run(gitDirectory, null, arguments);

    internal static string Run(string? gitDirectory, byte[]? stdin, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["HOME"] = "/nonexistent";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_AUTHOR_NAME"] = "Fixture";
        start.Environment["GIT_AUTHOR_EMAIL"] = "fixture@harness.test";
        start.Environment["GIT_COMMITTER_NAME"] = "Fixture";
        start.Environment["GIT_COMMITTER_EMAIL"] = "fixture@harness.test";
        if (gitDirectory is not null) start.Environment["GIT_DIR"] = gitDirectory;
        using var process = Process.Start(start)!;
        if (stdin is not null) process.StandardInput.BaseStream.Write(stdin);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed ({process.ExitCode}): {error}");
        return output.Trim();
    }

    internal static void InitBare(string path, string branch = "main")
    {
        Directory.CreateDirectory(path);
        Run(null, "init", "--quiet", "--bare", $"--initial-branch={branch}", path);
    }

    /// <summary>A commit with one file (content distinguishes it) on top of <paramref name="parent"/>.</summary>
    internal static string Commit(string gitDirectory, string? parent, string fileContent, string message)
    {
        var blob = Run(gitDirectory, Encoding.UTF8.GetBytes(fileContent), "hash-object", "-w", "--stdin");
        var tree = Run(gitDirectory, Encoding.UTF8.GetBytes($"100644 blob {blob}\tfile.txt\n"), "mktree");
        return parent is null
            ? Run(gitDirectory, "commit-tree", tree, "-m", message)
            : Run(gitDirectory, "commit-tree", tree, "-p", parent, "-m", message);
    }

    internal static string? Ref(string gitDirectory, string name)
    {
        try { return Run(gitDirectory, "rev-parse", "--verify", "--quiet", name + "^{commit}"); }
        catch (InvalidOperationException) { return null; }
    }
}

/// <summary>
/// Smart-HTTP git server: <c>git http-backend</c> (CGI) behind Kestrel, serving bare repositories
/// at <c>/&lt;owner&gt;/&lt;repo&gt;.git</c>. Requests must carry the token as
/// <c>Authorization: Basic base64(x-access-token:TOKEN)</c>, exactly what the network runner sends.
/// </summary>
internal sealed class GitHttpFixture : IAsyncDisposable
{
    private LoopbackHttpServer? _server;

    private GitHttpFixture(string root, string token)
    {
        ProjectRoot = root;
        Token = token;
    }

    internal string ProjectRoot { get; }
    internal string Token { get; set; }
    internal Uri BaseAddress => _server!.BaseAddress;
    internal ConcurrentQueue<string?> AuthorizationHeaders { get; } = new();
    internal ConcurrentQueue<string> RequestLines { get; } = new();

    /// <summary>Runs before authentication; returning true means it answered the request.</summary>
    internal Func<HttpContext, Task<bool>>? Intercept { get; set; }

    internal static async Task<GitHttpFixture> StartAsync(string root, string token)
    {
        Directory.CreateDirectory(root);
        var fixture = new GitHttpFixture(root, token);
        fixture._server = await LoopbackHttpServer.StartAsync(fixture.HandleAsync);
        return fixture;
    }

    internal string Repository(string owner, string name) => Path.Combine(ProjectRoot, owner, name + ".git");

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        RequestLines.Enqueue($"{request.Method} {request.Path}{request.QueryString}");
        if (Intercept is { } intercept && await intercept(context)) return;
        var authorization = request.Headers.Authorization.ToString();
        AuthorizationHeaders.Enqueue(authorization.Length == 0 ? null : authorization);
        var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + Token));
        if (authorization != expected)
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"fixture\"";
            return;
        }
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("http-backend");
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["HOME"] = "/nonexistent";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_PROJECT_ROOT"] = ProjectRoot;
        start.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
        start.Environment["REMOTE_USER"] = "fixture";
        start.Environment["REMOTE_ADDR"] = "127.0.0.1";
        start.Environment["REQUEST_METHOD"] = request.Method;
        start.Environment["PATH_INFO"] = request.Path.Value!;
        start.Environment["QUERY_STRING"] = request.QueryString.HasValue ? request.QueryString.Value![1..] : "";
        if (request.ContentType is { } type) start.Environment["CONTENT_TYPE"] = type;
        if (request.ContentLength is { } length) start.Environment["CONTENT_LENGTH"] = length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (request.Headers.ContentEncoding.ToString() is { Length: > 0 } encoding) start.Environment["HTTP_CONTENT_ENCODING"] = encoding;
        if (request.Headers["Git-Protocol"].ToString() is { Length: > 0 } protocol) start.Environment["GIT_PROTOCOL"] = protocol;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        await request.Body.CopyToAsync(process.StandardInput.BaseStream);
        process.StandardInput.Close();
        var output = process.StandardOutput.BaseStream;
        // CGI headers end at the first empty line.
        var header = new List<byte>();
        while (true)
        {
            var value = output.ReadByte();
            if (value < 0) break;
            header.Add((byte)value);
            var count = header.Count;
            if (count >= 2 && header[count - 1] == '\n' && (header[count - 2] == '\n'
                || count >= 4 && header[count - 2] == '\r' && header[count - 3] == '\n')) break;
        }
        foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Status", StringComparison.OrdinalIgnoreCase)) context.Response.StatusCode = int.Parse(value[..3]);
            else context.Response.Headers.Append(name, value);
        }
        await output.CopyToAsync(context.Response.Body);
        await process.WaitForExitAsync();
        await stderr;
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
    }
}

/// <summary>
/// A stateful fake of the GitHub REST endpoints Harness uses, backed by the git fixture's bare
/// repositories (head commits are read from the pushed branches). Tests can merge (squash) or
/// close pull requests "on GitHub" and inject one-shot failures.
/// </summary>
internal sealed class FakeGitHubApi : IAsyncDisposable
{
    private readonly GitHttpFixture _git;
    private readonly object _gate = new();
    private readonly List<PullRequest> _pulls = [];
    private LoopbackHttpServer? _server;

    private FakeGitHubApi(GitHttpFixture git) => _git = git;

    internal sealed class PullRequest
    {
        internal int Number { get; init; }
        internal string State { get; set; } = "open";
        internal bool Merged { get; set; }
        internal string? MergeCommit { get; set; }
        internal string Head { get; init; } = "";
        internal string Base { get; set; } = "";
        internal string Title { get; set; } = "";
        internal string? Body { get; set; }
        internal int Version { get; set; }
    }

    internal Uri BaseAddress => _server!.BaseAddress;
    internal string Owner { get; set; } = "octo";
    internal string Name { get; set; } = "widgets";
    internal string DefaultBranch { get; set; } = "main";
    internal bool? CanPush { get; set; } = true;
    internal bool PullRequestsReadable { get; set; } = true;
    internal string? TokenExpiration { get; set; } = "2027-01-31 12:00:00 UTC";
    internal ConcurrentQueue<string> Requests { get; } = new();
    internal ConcurrentQueue<Func<HttpContext, Task<bool>>> Failures { get; } = new();
    internal int Creates { get; private set; }

    /// <summary>Commit statuses (state per context) and check runs (status, conclusion) reported for every commit.</summary>
    internal List<string> Statuses { get; } = [];
    internal List<(string Status, string? Conclusion)> CheckRuns { get; } = [];
    internal bool StatusesReadable { get; set; } = true;
    /// <summary>GitHub refuses check runs to fine-grained personal access tokens.</summary>
    internal bool CheckRunsReadable { get; set; } = true;
    /// <summary>Bumped when the checks change; part of their ETags.</summary>
    internal int ChecksVersion { get; set; }
    internal int BodyUpdates { get; private set; }

    internal IReadOnlyList<PullRequest> Pulls
    {
        get { lock (_gate) return _pulls.ToArray(); }
    }

    internal static async Task<FakeGitHubApi> StartAsync(GitHttpFixture git)
    {
        var api = new FakeGitHubApi(git);
        api._server = await LoopbackHttpServer.StartAsync(api.HandleAsync);
        return api;
    }

    /// <summary>Squash-merges on "GitHub": a new commit on the base with the head's tree, not a descendant of the head.</summary>
    internal string SquashMerge(int number)
    {
        var repository = _git.Repository(Owner, Name);
        PullRequest pull;
        lock (_gate) pull = _pulls.Single(item => item.Number == number);
        var head = FixtureGit.Run(repository, "rev-parse", "refs/heads/" + pull.Head);
        var tree = FixtureGit.Run(repository, "rev-parse", head + "^{tree}");
        var baseCommit = FixtureGit.Run(repository, "rev-parse", "refs/heads/" + pull.Base);
        var squash = FixtureGit.Run(repository, "commit-tree", tree, "-p", baseCommit, "-m", $"Squash #{number}");
        FixtureGit.Run(repository, "update-ref", "refs/heads/" + pull.Base, squash);
        lock (_gate)
        {
            pull.State = "closed";
            pull.Merged = true;
            pull.MergeCommit = squash;
            pull.Version++;
        }
        return squash;
    }

    internal void Close(int number)
    {
        lock (_gate)
        {
            var pull = _pulls.Single(item => item.Number == number);
            pull.State = "closed";
            pull.Version++;
        }
    }

    /// <summary>A pull request someone opened on GitHub directly.</summary>
    internal int AddExternal(string head, string title)
    {
        lock (_gate)
        {
            var pull = new PullRequest { Number = _pulls.Count + 1, Head = head, Base = DefaultBranch, Title = title, Body = "External" };
            _pulls.Add(pull);
            return pull.Number;
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        Requests.Enqueue($"{request.Method} {request.Path}{request.QueryString}");
        if (Failures.TryDequeue(out var failure) && await failure(context)) return;
        if (request.Headers["X-GitHub-Api-Version"] != GitHubClient.ApiVersion
            || !request.Headers.Accept.ToString().Contains("application/vnd.github+json", StringComparison.Ordinal))
        {
            await Json(context, 400, new { message = "Missing API version or media type" });
            return;
        }
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.Length > 0 && authorization != "Bearer " + _git.Token)
        {
            await Json(context, 401, new { message = "Bad credentials" });
            return;
        }
        var authenticated = authorization.Length > 0;
        if (authenticated && TokenExpiration is not null) context.Response.Headers["github-authentication-token-expiration"] = TokenExpiration;
        var prefix = $"/repos/{Owner}/{Name}";
        var path = request.Path.Value!;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            await Json(context, 404, new { message = "Not Found" });
            return;
        }
        var rest = path[prefix.Length..];
        if (rest == "" && request.Method == "GET")
        {
            await Json(context, 200, new
            {
                name = Name,
                owner = new { login = Owner },
                default_branch = DefaultBranch,
                @private = authenticated,
                archived = false,
                permissions = CanPush is null || !authenticated ? null : new { push = CanPush, pull = true }
            });
            return;
        }
        if (!authenticated)
        {
            await Json(context, 404, new { message = "Not Found" });
            return;
        }
        if (rest == "/pulls" && request.Method == "GET")
        {
            if (!PullRequestsReadable)
            {
                await Json(context, 403, new { message = "Resource not accessible by personal access token" });
                return;
            }
            var state = request.Query["state"].ToString();
            var head = request.Query["head"].ToString();
            PullRequest[] matches;
            lock (_gate)
                matches = _pulls.Where(pull => (state == "all" || pull.State == state)
                        && (head.Length == 0 || $"{Owner}:{pull.Head}" == head))
                    .OrderByDescending(pull => pull.Number).Take(10).ToArray();
            await Json(context, 200, matches.Select(Describe).ToArray());
            return;
        }
        if (rest == "/pulls" && request.Method == "POST")
        {
            var body = (await JsonNode.ParseAsync(request.Body))!.AsObject();
            var head = body["head"]!.GetValue<string>();
            if (FixtureGit.Ref(_git.Repository(Owner, Name), "refs/heads/" + head) is null)
            {
                await Json(context, 422, new { message = "Validation Failed", errors = new[] { new { message = "head invalid" } } });
                return;
            }
            PullRequest created;
            lock (_gate)
            {
                if (_pulls.Any(pull => pull.State == "open" && pull.Head == head))
                    created = null!;
                else
                {
                    created = new PullRequest
                    {
                        Number = _pulls.Count + 1,
                        Head = head,
                        Base = body["base"]!.GetValue<string>(),
                        Title = body["title"]!.GetValue<string>(),
                        Body = body["body"]?.GetValue<string>()
                    };
                    _pulls.Add(created);
                    Creates++;
                }
            }
            if (created is null)
            {
                await Json(context, 422, new
                {
                    message = "Validation Failed",
                    errors = new[] { new { message = $"A pull request already exists for {Owner}:{head}." } }
                });
                return;
            }
            await Json(context, 201, Describe(created));
            return;
        }
        if (rest.StartsWith("/commits/", StringComparison.Ordinal) && request.Method == "GET"
            && (rest.EndsWith("/status", StringComparison.Ordinal) || rest.EndsWith("/check-runs", StringComparison.Ordinal)))
        {
            var runs = rest.EndsWith("/check-runs", StringComparison.Ordinal);
            if (!(runs ? CheckRunsReadable : StatusesReadable))
            {
                await Json(context, 403, new { message = "Resource not accessible by personal access token" });
                return;
            }
            var tag = $"\"{(runs ? "runs" : "status")}-{ChecksVersion}-{rest.Split('/')[2]}\"";
            if (request.Headers.IfNoneMatch.ToString() == tag)
            {
                context.Response.StatusCode = 304;
                return;
            }
            context.Response.Headers.ETag = tag;
            if (runs)
                await Json(context, 200, new
                {
                    total_count = CheckRuns.Count,
                    check_runs = CheckRuns.Select(run => new { status = run.Status, conclusion = run.Conclusion, name = "ci" }).ToArray()
                });
            else
                await Json(context, 200, new
                {
                    state = Statuses.Count == 0 ? "pending" : Statuses.Contains("failure") ? "failure" : "success",
                    total_count = Statuses.Count,
                    statuses = Statuses.Select(state => new { state, context = "ci" }).ToArray()
                });
            return;
        }
        if (rest.StartsWith("/pulls/", StringComparison.Ordinal) && int.TryParse(rest["/pulls/".Length..], out var number))
        {
            PullRequest? pull;
            lock (_gate) pull = _pulls.SingleOrDefault(item => item.Number == number);
            if (pull is null)
            {
                await Json(context, 404, new { message = "Not Found" });
                return;
            }
            if (request.Method == "PATCH")
            {
                var body = (await JsonNode.ParseAsync(request.Body))!.AsObject();
                lock (_gate)
                {
                    pull.Body = body["body"]!.GetValue<string>();
                    pull.Version++;
                    BodyUpdates++;
                }
            }
            var etag = $"\"v{pull.Number}-{pull.Version}\"";
            if (request.Method == "GET" && request.Headers.IfNoneMatch.ToString() == etag)
            {
                context.Response.StatusCode = 304;
                return;
            }
            context.Response.Headers.ETag = etag;
            await Json(context, 200, Describe(pull));
            return;
        }
        await Json(context, 404, new { message = "Not Found" });
    }

    private object Describe(PullRequest pull)
    {
        var head = FixtureGit.Ref(_git.Repository(Owner, Name), "refs/heads/" + pull.Head) ?? new string('0', 40);
        return new
        {
            number = pull.Number,
            state = pull.State,
            merged = pull.Merged,
            merged_at = pull.Merged ? "2026-10-26T12:00:00Z" : null,
            closed_at = pull.State == "closed" ? "2026-10-26T12:00:00Z" : null,
            merge_commit_sha = pull.MergeCommit,
            html_url = $"https://github.com/{Owner}/{Name}/pull/{pull.Number}",
            head = new { @ref = pull.Head, sha = head },
            @base = new { @ref = pull.Base },
            title = pull.Title,
            body = pull.Body
        };
    }

    internal static async Task Json(HttpContext context, int status, object value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(value));
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
    }
}

/// <summary>In-memory projects module for upstream tests.</summary>
internal sealed class FakeUpstreamDirectory : IUpstreamProjectDirectory
{
    internal ConcurrentDictionary<Guid, UpstreamProjectRecord> Projects { get; } = new();
    internal ConcurrentDictionary<Guid, UpstreamBranchRecord> Branches { get; } = new();
    internal ConcurrentQueue<(Guid ConversationId, string? MergeCommit)> Merged { get; } = new();
    internal ConcurrentQueue<(Guid ProjectId, string Commit)> DefaultBranchUpdates { get; } = new();
    internal Guid Owner { get; set; }
    /// <summary>Runs after a branch read: what a turn that commits right after it does.</summary>
    internal Action? AfterBranchRead { get; set; }

    public Task<UpstreamProjectRecord?> FindProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult(ownerUserId == Owner && Projects.TryGetValue(projectId, out var project) ? project : null);

    public Task<UpstreamBranchRecord?> FindConversationBranchAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken, string? knownTip = null)
    {
        var read = ownerUserId == Owner && Branches.TryGetValue(conversationId, out var branch)
            ? knownTip is null ? branch : branch with { TipCommit = knownTip } : null;
        AfterBranchRead?.Invoke();
        return Task.FromResult(read);
    }

    public Task<Guid?> FindConversationProjectAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        Task.FromResult(ownerUserId == Owner && Branches.TryGetValue(conversationId, out var branch) ? branch.ProjectId : (Guid?)null);

    public Task MarkBranchMergedAsync(Guid ownerUserId, Guid projectId, Guid conversationId, string? mergeCommit,
        CancellationToken cancellationToken)
    {
        Merged.Enqueue((conversationId, mergeCommit));
        return Task.CompletedTask;
    }

    public Task DefaultBranchUpdatedAsync(Guid ownerUserId, Guid projectId, string commit, CancellationToken cancellationToken)
    {
        DefaultBranchUpdates.Enqueue((projectId, commit));
        return Task.CompletedTask;
    }
}
