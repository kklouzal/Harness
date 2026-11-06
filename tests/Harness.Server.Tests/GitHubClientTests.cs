using System.Globalization;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GitHubClientTests
{
    private const string Token = "github_pat_client_fixture_0123456789";
    private static readonly GitHubRepository Repository = new("octo", "widgets");

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // The production handler's redirect policy: a redirect is reported, never followed.
    private static GitHubClient Client(Uri api, TimeProvider? clock = null) =>
        new(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan },
            UpstreamEndpoints.Loopback(api, api), clock ?? TimeProvider.System);

    [Fact]
    public async Task CommitStatusesAndCheckRunsAreSummarizedConditionallyAndRefusalsAreReported()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "harness-github-" + Guid.NewGuid().ToString("N"));
        await using var git = await GitHttpFixture.StartAsync(root, Token);
        await using var api = await FakeGitHubApi.StartAsync(git);
        try
        {
            using var client = Client(api.BaseAddress);
            var commit = new string('c', 40);
            api.Statuses.AddRange(["success", "pending", "error"]);
            api.CheckRuns.AddRange([("completed", "success"), ("completed", "timed_out"), ("in_progress", null), ("completed", "skipped")]);
            var statuses = await client.GetCommitStatusesAsync(Repository, Token, commit, null, token);
            Assert.Equal(new GitHubChecksPart(3, 3, 1, 1, 1), statuses.Part);
            var runs = await client.GetCheckRunsAsync(Repository, Token, commit, null, token);
            Assert.Equal(new GitHubChecksPart(4, 4, 1, 1, 1), runs.Part);
            Assert.True((await client.GetCheckRunsAsync(Repository, Token, commit, runs.ETag, token)).NotModified);
            Assert.True((await client.GetCommitStatusesAsync(Repository, Token, commit, statuses.ETag, token)).NotModified);
            api.ChecksVersion++;
            Assert.False((await client.GetCheckRunsAsync(Repository, Token, commit, runs.ETag, token)).NotModified);
            Assert.Contains(api.Requests, line => line.Contains($"/commits/{commit}/check-runs?filter=latest&per_page=100", StringComparison.Ordinal));
            api.CheckRunsReadable = false;
            Assert.Equal("permission_missing", (await Assert.ThrowsAsync<UpstreamException>(() =>
                client.GetCheckRunsAsync(Repository, Token, commit, null, token))).Code);
            await Assert.ThrowsAsync<ArgumentException>(() => client.GetCommitStatusesAsync(Repository, Token, "main", null, token));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepositoryPullRequestLifecycleUsesThePinnedApiAndConditionalReads()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "harness-github-" + Guid.NewGuid().ToString("N"));
        await using var git = await GitHttpFixture.StartAsync(root, Token);
        await using var api = await FakeGitHubApi.StartAsync(git);
        try
        {
            var upstream = git.Repository("octo", "widgets");
            FixtureGit.InitBare(upstream);
            var seed = FixtureGit.Commit(upstream, null, "seed", "seed");
            FixtureGit.Run(upstream, "update-ref", "refs/heads/main", seed);
            var head = FixtureGit.Commit(upstream, seed, "change", "change");
            FixtureGit.Run(upstream, "update-ref", "refs/heads/harness/p/c", head);
            using var client = Client(api.BaseAddress);

            var info = await client.GetRepositoryAsync(Repository, Token, token);
            Assert.Equal(("octo", "widgets", "main", true, false), (info.Owner, info.Name, info.DefaultBranch, info.CanPush, info.Archived));
            Assert.Equal(new DateTimeOffset(2027, 1, 31, 12, 0, 0, TimeSpan.Zero), info.TokenExpiresAt);
            var anonymous = await client.GetRepositoryAsync(Repository, null, token);
            Assert.Null(anonymous.CanPush);
            Assert.Null(anonymous.TokenExpiresAt);
            await client.ProbePullRequestAccessAsync(Repository, Token, token);

            var created = await client.CreatePullRequestAsync(Repository, Token, "harness/p/c", "main", "Title", "Body", token);
            Assert.Equal((1, "open", false, head, "harness/p/c"),
                (created.Number, created.State, created.Merged, created.HeadCommit, created.HeadRef));
            var duplicate = await Assert.ThrowsAsync<UpstreamException>(() =>
                client.CreatePullRequestAsync(Repository, Token, "harness/p/c", "main", "Title", "Body", token));
            Assert.Equal("pull_request_exists", duplicate.Code);
            Assert.Equal(1, Assert.Single(await client.ListPullRequestsForHeadAsync(Repository, Token, "harness/p/c", "open", token)).Number);
            Assert.Empty(await client.ListPullRequestsForHeadAsync(Repository, Token, "harness/p/other", "open", token));

            var read = await client.GetPullRequestAsync(Repository, Token, 1, null, token);
            Assert.NotNull(read.ETag);
            Assert.True((await client.GetPullRequestAsync(Repository, Token, 1, read.ETag, token)).NotModified);
            var updated = await client.UpdatePullRequestBodyAsync(Repository, Token, 1, "New body", token);
            Assert.Equal("New body", updated.Body);
            Assert.False((await client.GetPullRequestAsync(Repository, Token, 1, read.ETag, token)).NotModified);

            var squash = api.SquashMerge(1);
            var merged = (await client.GetPullRequestAsync(Repository, Token, 1, null, token)).PullRequest!;
            Assert.True(merged.Merged);
            Assert.Equal("closed", merged.State);
            Assert.Equal(squash, merged.MergeCommit);
            // A reviewer may retarget a pull request on GitHub to any base, including names outside the subset Harness
            // creates; Harness never reads the base, so polling keeps working instead of failing as a protocol error.
            api.Pulls[0].Base = "release+1/ü";
            Assert.True((await client.GetPullRequestAsync(Repository, Token, 1, null, token)).PullRequest!.Merged);

            var badToken = await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, "github_pat_wrong", token));
            Assert.Equal("credentials_rejected", badToken.Code);
            Assert.DoesNotContain("github_pat_wrong", badToken.ToString(), StringComparison.Ordinal);
            api.PullRequestsReadable = false;
            var permission = await Assert.ThrowsAsync<UpstreamException>(() => client.ProbePullRequestAccessAsync(Repository, Token, token));
            Assert.Equal("permission_missing", permission.Code);
            Assert.Contains("Resource not accessible by personal access token", permission.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheRequestDeadlineCoversAResponseBodyThatStallsAfterItsHeaders()
    {
        var token = TestContext.Current.CancellationToken;
        var status = 200;
        await using var server = await LoopbackHttpServer.StartAsync(async context =>
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = 100;
            await context.Response.WriteAsync("{\"message\":", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        using var client = new GitHubClient(
            new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan },
            UpstreamEndpoints.Loopback(server.BaseAddress, server.BaseAddress), TimeProvider.System, TimeSpan.FromSeconds(1));
        foreach (var code in new[] { 200, 404 })
        {
            status = code;
            var stalled = await Assert.ThrowsAsync<UpstreamException>(() =>
                client.GetRepositoryAsync(Repository, Token, token).WaitAsync(TimeSpan.FromSeconds(15), token));
            Assert.Equal("github_unavailable", stalled.Code);
        }
    }

    [Fact]
    public async Task ErrorsMapToActionableCodesWithoutReadingForeignBodies()
    {
        var token = TestContext.Current.CancellationToken;
        var responses = new Queue<Func<HttpContext, Task>>();
        await using var server = await LoopbackHttpServer.StartAsync(context => responses.Dequeue()(context));
        using var client = Client(server.BaseAddress);

        async Task<string> Code(Func<HttpContext, Task> response)
        {
            responses.Enqueue(response);
            return (await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, Token, token))).Code;
        }

        Assert.Equal("repository_not_found", await Code(context => FakeGitHubApi.Json(context, 404, new { message = "Not Found" })));
        Assert.Equal("repository_moved", await Code(context =>
        {
            context.Response.StatusCode = 301;
            context.Response.Headers.Location = new Uri(server.BaseAddress, "repositories/1").AbsoluteUri;
            return Task.CompletedTask;
        }));
        Assert.Equal("github_unavailable", await Code(context => FakeGitHubApi.Json(context, 502, new { message = "Bad gateway" })));
        Assert.Equal("github_protocol", await Code(async context =>
        {
            context.Response.ContentType = "text/html";
            await context.Response.WriteAsync("<html>");
        }));
        Assert.Equal("github_protocol", await Code(async context =>
        {
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = GitHubClient.MaximumResponseBytes + 1;
            await context.Response.Body.WriteAsync(new byte[GitHubClient.MaximumResponseBytes + 1]);
        }));
        Assert.Equal("github_protocol", await Code(context => FakeGitHubApi.Json(context, 200, new { name = "widgets" })));
        Assert.Equal("github_validation_failed", await Code(context =>
            FakeGitHubApi.Json(context, 422, new { message = "Validation Failed", errors = new[] { new { message = "bad\nthing" } } })));
        // An unpaired surrogate escape in GitHub's error body is not quoted; the status still maps.
        responses.Enqueue(async context =>
        {
            context.Response.StatusCode = 422;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"message\":\"Validation \\ud83d failed\"}");
        });
        var invalid = await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, Token, token));
        Assert.Equal("github_validation_failed", invalid.Code);
        Assert.Contains("no details", invalid.Message, StringComparison.Ordinal);
        responses.Enqueue(context => FakeGitHubApi.Json(context, 422, new
        {
            message = "Validation Failed",
            errors = new[] { new { message = "No commits between main and harness/p/c" } }
        }));
        Assert.Equal("no_commits", (await Assert.ThrowsAsync<UpstreamException>(() =>
            client.CreatePullRequestAsync(Repository, Token, "harness/p/c", "main", "t", "b", token))).Code);
    }

    [Fact]
    public async Task RateLimitsBlockTheCredentialUntilTheReportedTime()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(DateTimeOffset.UtcNow);
        var requests = 0;
        var responses = new Queue<Func<HttpContext, Task>>();
        await using var server = await LoopbackHttpServer.StartAsync(context =>
        {
            Interlocked.Increment(ref requests);
            return responses.Dequeue()(context);
        });
        using var client = Client(server.BaseAddress, clock);
        var reset = clock.Now.AddMinutes(10).ToUnixTimeSeconds();
        responses.Enqueue(context =>
        {
            context.Response.Headers["x-ratelimit-remaining"] = "0";
            context.Response.Headers["x-ratelimit-reset"] = reset.ToString(CultureInfo.InvariantCulture);
            return FakeGitHubApi.Json(context, 403, new { message = "API rate limit exceeded" });
        });
        var primary = await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, Token, token));
        Assert.Equal("rate_limited", primary.Code);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), primary.RetryAt);
        // Blocked locally: GitHub is not contacted again until the reset.
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<UpstreamException>(() =>
            client.GetPullRequestAsync(Repository, Token, 1, null, token))).Code);
        Assert.Equal(1, requests);
        // Another credential (and anonymous reads) are limited separately.
        responses.Enqueue(context => FakeGitHubApi.Json(context, 404, new { message = "Not Found" }));
        await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, null, token));
        Assert.Equal(2, requests);

        clock.Now = DateTimeOffset.FromUnixTimeSeconds(reset).AddSeconds(1);
        responses.Enqueue(context =>
        {
            context.Response.Headers.RetryAfter = "30";
            return FakeGitHubApi.Json(context, 403, new { message = "You have exceeded a secondary rate limit" });
        });
        var secondary = await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, Token, token));
        Assert.Equal("rate_limited", secondary.Code);
        Assert.Equal(clock.Now.AddSeconds(30), secondary.RetryAt);

        clock.Now = clock.Now.AddSeconds(31);
        responses.Enqueue(context => FakeGitHubApi.Json(context, 403, new { message = "You have exceeded a secondary rate limit" }));
        var withoutHeader = await Assert.ThrowsAsync<UpstreamException>(() => client.GetRepositoryAsync(Repository, Token, token));
        Assert.Equal("rate_limited", withoutHeader.Code);
        Assert.Equal(clock.Now.AddSeconds(60), withoutHeader.RetryAt);
        Assert.Equal(4, requests);
    }
}
