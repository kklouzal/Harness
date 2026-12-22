using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Feedback curation end to end on PostgreSQL (docs/design/feedback.md section 7), with a scripted provider that makes
// deterministic tool calls: triage on submission, the review conversation, Mark ready into the overview, topic decisions,
// merge and split, the idle refresh, outages, retries, validation, screenshots and the web tools, and row-level security.
public sealed class FeedbackCurationPostgreSqlTests
{
    internal const string CuratorType = "test-feedback-curator";

    /// <summary>A chat provider with deferred tool execution whose every turn is scripted by the test.</summary>
    internal sealed class ScriptedCurator(string type = CuratorType)
        : IProviderPlugin, IProviderChatCapability, IProviderDeferredToolExecutionCapability, IProviderTurnExecutor
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Test curator",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.DeferredToolExecution, []);
        public IProviderTurnExecutor TurnExecutor => this;
        public string ProviderType => type;
        internal bool Images { get; set; }
        public bool SupportsImageToolResults => Images;
        internal List<HarnessTurnRequest> Requests { get; } = [];
        internal Queue<Func<HarnessTurnRequest, HarnessTurnResult>> Script { get; } = new();
        internal Func<HarnessTurnRequest, HarnessTurnResult>? Fallback { get; set; }
        internal Exception? Failure { get; set; }
        /// <summary>A model that does not answer: each request waits this long (or until cancelled).</summary>
        internal TimeSpan? Hang { get; set; }

        public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new HarnessProviderModelSupport(Images, false));

        public async Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request);
            if (Hang is { } hang) await Task.Delay(hang, cancellationToken);
            if (Failure is not null) throw Failure;
            var step = Script.Count > 0 ? Script.Dequeue() : Fallback ?? throw new InvalidOperationException("The script is exhausted.");
            return step(request);
        }
    }

    private static int _calls;

    internal static HarnessTurnResult Calls(params (string Name, object Arguments)[] calls) => new(null, null, null, null,
        calls.Select(call => new HarnessToolCall($"call-{Interlocked.Increment(ref _calls)}", call.Name,
            call.Arguments as string ?? JsonSerializer.Serialize(call.Arguments))).ToArray(),
        new HarnessTurnUsage(100, 10, null), HarnessFinishReason.ToolCalls);

    internal static HarnessTurnResult Text(string content) => new(null, null, content, null, [], new HarnessTurnUsage(100, 10, null), HarnessFinishReason.Completed);

    internal static string Prompt(HarnessTurnRequest request) => request.Messages[1].Content!;

    /// <summary>The id of the submission a request is about (the first line of its task context).</summary>
    internal static Guid Subject(HarnessTurnRequest request) =>
        Guid.Parse(System.Text.RegularExpressions.Regex.Match(Prompt(request), "Submission ([0-9a-f-]{36})").Groups[1].Value);

    internal static HarnessMessage? LastResult(HarnessTurnRequest request) =>
        request.Messages.LastOrDefault(message => message.Kind == HarnessMessageKind.ToolResult);

    internal static JsonObject Analysis(string reply = "Actionable: the composer overflows on phones.", string? source = "web/src/Composer.tsx",
        params Guid[] related) => new()
        {
            ["reply"] = reply,
            ["summary"] = "The send button is hidden on phones.",
            ["verdict"] = "actionable",
            ["verdictReason"] = "The composer row cannot wrap.",
            ["severity"] = "medium",
            ["size"] = "S",
            ["areas"] = new JsonArray("Chat"),
            ["analysis"] = "web/src/Composer.tsx keeps the row on one line.",
            ["sources"] = source is null ? new JsonArray()
            : new JsonArray(new JsonObject { ["path"] = source, ["startLine"] = 1, ["endLine"] = 2, ["note"] = "The composer row" }),
            ["links"] = new JsonArray(),
            ["related"] = new JsonArray(related.Select(id => (JsonNode)new JsonObject { ["feedbackId"] = id.ToString(), ["reason"] = "Same button" }).ToArray()),
            ["relatedTopics"] = new JsonArray(),
        };

    internal static JsonObject Topic(string title, params Guid[] cited) => new()
    {
        ["title"] = title,
        ["description"] = "Controls overflow on narrow screens.",
        ["category"] = "bug",
        ["areas"] = new JsonArray("Chat"),
        ["severity"] = "medium",
        ["impact"] = "high",
        ["size"] = "S",
        ["findings"] = new JsonArray(cited.Select(id => (JsonNode)new JsonObject
        {
            ["text"] = $"Reported in {id}.",
            ["feedbackIds"] = new JsonArray(id.ToString()),
            ["sources"] = new JsonArray(),
            ["links"] = new JsonArray(),
        }).ToArray()),
    };

    /// <summary>A model that researches once and then submits a valid analysis, for any triage or reply.</summary>
    internal static HarnessTurnResult Researcher(HarnessTurnRequest request) =>
        LastResult(request) is null
            ? Calls((FeedbackSourceSnapshot.SearchTool, new { query = "send" }))
            : Calls((FeedbackCurationOutput.AnalysisTool, Analysis()));

    internal sealed class Scene : IAsyncDisposable
    {
        private readonly PrivatePostgresSchema _schema = new();
        private readonly string _source = Path.Combine(Path.GetTempPath(), $"harness-curation-source-{Guid.NewGuid():N}");
        internal string Cs => _schema.ConnectionString;
        internal CurrentUser Admin { get; private set; } = null!;
        internal CurrentUser Alice { get; private set; } = null!;
        internal CurrentUser Bob { get; private set; } = null!;
        internal Guid ProviderId { get; } = Guid.NewGuid();
        internal ScriptedCurator Model { get; private set; } = new();
        internal ActiveMemoryTestSupport.Embedding Embedding { get; } = new();
        internal FeedbackStore Feedback { get; private set; } = null!;
        internal FeedbackCurationStore Store { get; private set; } = null!;
        internal ProviderRegistryStore Registry { get; private set; } = null!;
        internal ProviderAdapterCatalog Adapters { get; private set; } = null!;
        internal FeedbackCurationWorker Worker { get; private set; } = null!;
        internal ProviderOutageTests.ScriptedProbe Probe { get; } = new();
        internal ManualTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);
        internal ProviderOutageTracker Tracker { get; private set; } = null!;

        /// <param name="tensorFoldLoad">Makes the curation provider a TensorFold server that reports this load whenever it is asked.</param>
        internal static async Task<Scene> CreateAsync(bool configure = true, WebFetchService? webFetch = null, Func<string>? tensorFoldLoad = null)
        {
            var scene = new Scene();
            if (tensorFoldLoad is not null) scene.Model = new(ProviderTypes.TensorFold);
            await scene._schema.InitializeAsync();
            var cs = scene.Cs;
            scene.Admin = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"curation-admin-{Guid.NewGuid():N}", "Ada Admin"));
            scene.Alice = (await TestDatabase.ProvisionAsync(cs, $"curation-alice-{Guid.NewGuid():N}", "Alice")) with { Role = AccountRoles.User };
            scene.Bob = (await TestDatabase.ProvisionAsync(cs, $"curation-bob-{Guid.NewGuid():N}", "Bob")) with { Role = AccountRoles.User };
            await ExecuteAsync(cs, "UPDATE users SET role='User' WHERE id IN (@alice, @bob)", ("alice", scene.Alice.Id), ("bob", scene.Bob.Id));
            var embedding = Guid.NewGuid();
            await ExecuteAsync(cs, $"""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions)
                VALUES (@curator, NULL, 'Curator', '{scene.Model.ProviderType}', 'http://192.168.1.50:8080/', 'curator-model', 60, TRUE, 80, NULL),
                       (@embedding, NULL, 'Test embedding', '{ActiveMemoryTestSupport.EmbeddingType}', 'http://embedding.test', 'test-embedding', 30, TRUE, 81,
                        {ActiveMemoryTestSupport.Dimensions});
                UPDATE provider_defaults SET default_embedding_provider_id=@embedding WHERE owner_user_id IS NULL;
                """, ("curator", scene.ProviderId), ("embedding", embedding));
            if (configure) await scene.ConfigureAsync();
            Directory.CreateDirectory(Path.Combine(scene._source, "web", "src"));
            await File.WriteAllTextAsync(Path.Combine(scene._source, "web", "src", "Composer.tsx"),
                "export function Composer() {\n  return <button className=\"send\">Send</button>\n}\n");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = cs }).Build();
            scene.Feedback = new FeedbackStore(configuration);
            scene.Store = new FeedbackCurationStore(configuration);
            scene.Registry = new ProviderRegistryStore(configuration);
            scene.Adapters = new ProviderAdapterCatalog([scene.Model, scene.Embedding]);
            scene.Tracker = new ProviderOutageTracker(scene.Probe, new ProviderOutageTests.RecordingOutageStore(),
                NullLogger<ProviderOutageTracker>.Instance, scene.Time);
            // For any other type the gate reads no statistics and admits unless the provider is down.
            var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(
                new TensorFoldServerStatsTests.Handler(_ => tensorFoldLoad is null
                    ? throw new InvalidOperationException("No statistics are read.") : TensorFoldServerStatsTests.Json(tensorFoldLoad())),
                NullLogger<TensorFoldServerStatsReader>.Instance, scene.Time),
                NullLogger<BackgroundProviderLoadGate>.Instance, scene.Time, scene.Tracker);
            var curator = new FeedbackCurator(scene.Store, new FeedbackSourceSnapshot(scene._source), scene.Adapters, scene.Registry, gate,
                NullLogger<FeedbackCurator>.Instance, webFetch: webFetch, timeProvider: scene.Time, outages: scene.Tracker);
            scene.Worker = new FeedbackCurationWorker(scene.Store, curator, scene.Registry, scene.Adapters, new DatabaseInitializationReadiness(),
                new FeedbackCurationWakeSignal(), NullLogger<FeedbackCurationWorker>.Instance, outages: scene.Tracker);
            return scene;
        }

        internal Task ConfigureAsync() => ExecuteAsync(Cs,
            "UPDATE provider_defaults SET default_feedback_curation_provider_id=@curator WHERE owner_user_id IS NULL", ("curator", ProviderId));

        internal async Task<Guid> SubmitAsync(CurrentUser user, string body, params byte[][] screenshots)
        {
            var uploads = screenshots.Select(png => { var (content, width, height) = FeedbackContract.Screenshot(png, 0); return new FeedbackScreenshotUpload(content, width, height); }).ToArray();
            var result = await Feedback.SubmitAsync(user.Id, "bug", body, null, uploads, user.Role == AccountRoles.Administrator, CancellationToken.None);
            return Assert.IsType<FeedbackSubmission.Created>(result).Feedback.Summary.Id;
        }

        internal Task<int> PassAsync() => Worker.RunPassAsync(TestContext.Current.CancellationToken);

        internal async Task<long> RevisionAsync(Guid id) => await ScalarAsync<long>(Cs, "SELECT revision FROM feedback WHERE id=@id", ("id", id));

        internal async Task<FeedbackReviewAction> ActAsync(Func<long, Task<FeedbackReviewAction>> action, Guid id) => await action(await RevisionAsync(id));

        internal async Task DueAsync() => await ExecuteAsync(Cs, "UPDATE feedback_curation_jobs SET available_at = clock_timestamp() WHERE state = 'pending'");

        public async ValueTask DisposeAsync()
        {
            if (Tracker is not null) await Tracker.DisposeAsync();
            await _schema.DisposeAsync();
            if (Directory.Exists(_source)) Directory.Delete(_source, recursive: true);
        }
    }

    private static string[] ToolNames(HarnessTurnRequest request) => request.Tools!.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

    [PostgreSqlFact]
    public async Task NothingRunsWithoutAProviderAndTriageNeverChangesTheReviewState()
    {
        await using var scene = await Scene.CreateAsync(configure: false);
        var first = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        Assert.Equal(0, await scene.PassAsync());
        Assert.Equal(0L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_curation_jobs"));
        Assert.Empty(scene.Model.Requests);
        var readiness = await FeedbackCurationWorker.ReadinessAsync(scene.Registry, scene.Adapters, scene.Tracker, scene.Admin.Id, CancellationToken.None);
        Assert.False(readiness.Configured);
        Assert.StartsWith("Curation not configured", readiness.Reason, StringComparison.Ordinal);

        // Once a provider is set, the backlog is triaged: every submission awaiting review gets one durable job.
        await scene.ConfigureAsync();
        var second = await scene.SubmitAsync(scene.Bob, "Send button missing on mobile.");
        scene.Model.Fallback = Researcher;
        Assert.Equal(2, await scene.PassAsync());
        Assert.Equal(0L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_curation_jobs"));
        foreach (var id in new[] { first, second })
        {
            Assert.Equal("triage", await ScalarAsync<string>(scene.Cs, "SELECT kind FROM feedback_review_messages WHERE feedback_id=@id AND sequence=1", ("id", id)));
            // Never an automatic status change: triage leaves the submission awaiting review.
            Assert.Equal("awaiting_review", await ScalarAsync<string>(scene.Cs, "SELECT review_state FROM feedback WHERE id=@id", ("id", id)));
            Assert.Equal(1L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_embeddings WHERE feedback_id=@id", ("id", id)));
        }
        Assert.Equal(0, await scene.PassAsync());
        // The triage message records the call: provider, model, steps and tokens.
        Assert.True(await ScalarAsync<bool>(scene.Cs, """
            SELECT provider_name='Curator' AND provider_model='curator-model' AND steps=2 AND prompt_tokens=200 AND completion_tokens=20
                AND analysis->>'verdict'='actionable' AND body LIKE 'Actionable:%'
            FROM feedback_review_messages WHERE feedback_id=@id
            """, ("id", first)));

        // What the model was given: the instructions, the submission fenced as data, read-only tools and its research.
        var opening = scene.Model.Requests.Where(request => request.Messages.Count == 2).ToArray();
        Assert.Equal(2, opening.Length);
        foreach (var request in opening)
        {
            Assert.Equal(FeedbackCurator.CoreInstructions, request.Messages[0].Content);
            Assert.StartsWith(FeedbackCurator.TriageTask, Prompt(request), StringComparison.Ordinal);
            Assert.Matches("<untrusted-data source=\"submission\" boundary=\"[0-9a-f]{24}\">", Prompt(request));
            Assert.Equal([FeedbackCurator.GetFeedbackTool, FeedbackCurator.GetTopicTool, FeedbackCurator.ListTopicsTool, FeedbackSourceSnapshot.ReadTool,
                FeedbackCurator.SearchFeedbackTool, FeedbackSourceSnapshot.SearchTool, FeedbackCurationOutput.AnalysisTool], ToolNames(request));
            Assert.Equal((FeedbackCuratorBudget.CompletionTokensPerCall, HarnessProviderRequestLane.BackgroundMaintenance, HarnessToolChoice.Auto),
                (request.MaxCompletionTokens, request.RequestLane, request.ToolChoice));
            Assert.Contains("Screenshots: none.", Prompt(request), StringComparison.Ordinal);
        }
        // Similarity: whichever was triaged second was given the first as a candidate (embedding similarity, unconfirmed).
        Assert.Single(opening, request => Prompt(request).Contains("Similar submissions (nearest first", StringComparison.Ordinal)
            && Prompt(request).Contains($"feedback {(Subject(request) == first ? second : first)}", StringComparison.Ordinal));
        var research = LastResult(scene.Model.Requests.First(request => request.Messages.Count > 2))!;
        Assert.Contains("\"path\":\"web/src/Composer.tsx\"", research.Content, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task MalformedResultsGoBackToTheModelAndAJobThatNeverSubmitsFailsUntilRetried()
    {
        await using var scene = await Scene.CreateAsync();
        var first = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        var bad = Analysis(source: "src/Invented.cs", related: Guid.NewGuid());
        bad["verdict"] = "approve";
        scene.Model.Script.Enqueue(_ => Calls((FeedbackCurationOutput.AnalysisTool, bad)));
        scene.Model.Script.Enqueue(request =>
        {
            var refused = LastResult(request)!.Content!;
            Assert.Contains("\"status\":\"rejected\"", refused, StringComparison.Ordinal);
            Assert.Contains("verdict must be one of", refused, StringComparison.Ordinal);
            Assert.Contains("src/Invented.cs is not in the source snapshot", refused, StringComparison.Ordinal);
            Assert.Contains("neither given to you nor looked up", refused, StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.AnalysisTool, Analysis()));
        });
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal(1L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_review_messages WHERE feedback_id=@id", ("id", first)));

        // A model that only talks is reminded, then fails; failures retry with backoff, then stay failed until retried.
        var second = await scene.SubmitAsync(scene.Bob, "Another report.");
        scene.Model.Fallback = _ => Text("It looks fine to me.");
        for (var attempt = 1; attempt <= FeedbackCurationStore.MaximumAttempts; attempt++)
        {
            await scene.DueAsync();
            Assert.Equal(1, await scene.PassAsync());
            var (state, attempts, error) = (await ScalarAsync<string>(scene.Cs, "SELECT state FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", second)),
                await ScalarAsync<int>(scene.Cs, "SELECT attempts FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", second)),
                await ScalarAsync<string>(scene.Cs, "SELECT last_error FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", second)));
            Assert.Equal((attempt == FeedbackCurationStore.MaximumAttempts ? "failed" : "pending", attempt), (state, attempts));
            Assert.Equal("The model answered without calling submit_analysis.", error);
            if (attempt < FeedbackCurationStore.MaximumAttempts)
                Assert.True(await ScalarAsync<bool>(scene.Cs, "SELECT available_at > clock_timestamp() + interval '1 minute' FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", second)));
        }
        await scene.DueAsync();
        Assert.Equal(0, await scene.PassAsync());
        await using (var app = new DatabaseApplicationFactory(scene.Cs, scene.Admin))
        {
            using var client = app.CreateClient();
            var review = await client.GetFromJsonAsync<JsonElement>($"/api/admin/feedback/{second}/review", TestContext.Current.CancellationToken);
            var job = Assert.Single(review.GetProperty("jobs").EnumerateArray());
            Assert.Equal(("failed", "The model answered without calling submit_analysis."), (job.GetProperty("state").GetString(), job.GetProperty("lastError").GetString()));
            var list = await client.GetFromJsonAsync<JsonElement>("/api/admin/feedback?state=awaiting_review", TestContext.Current.CancellationToken);
            Assert.Equal("failed", list.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == second)
                .GetProperty("curation").GetProperty("jobState").GetString());
            using var retried = await client.PostAsync($"/api/admin/feedback/jobs/{job.GetProperty("id").GetGuid()}/retry", null, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        }
        Assert.Equal(("pending", 0), (await ScalarAsync<string>(scene.Cs, "SELECT state FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", second)),
            await ScalarAsync<int>(scene.Cs, "SELECT attempts FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", second))));
        scene.Model.Fallback = Researcher;
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal(0L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_curation_jobs"));

        // A request past the provider's own timeout fails the attempt with that reason (not an outage: no deferral).
        await ExecuteAsync(scene.Cs, "UPDATE providers SET request_timeout_seconds = 1 WHERE id = @id", ("id", scene.ProviderId));
        scene.Model.Hang = TimeSpan.FromMinutes(1);
        var third = await scene.SubmitAsync(scene.Alice, "A third report.");
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal(("pending", 1, "The provider did not answer one request within its 1-second request timeout."),
            (await ScalarAsync<string>(scene.Cs, "SELECT state FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", third)),
            await ScalarAsync<int>(scene.Cs, "SELECT attempts FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", third)),
            await ScalarAsync<string>(scene.Cs, "SELECT last_error FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", third))));
    }

    [PostgreSqlFact]
    public async Task AnOutagePausesCurationWithoutCountingAnAttemptAndItResumesWhenTheProviderAnswers()
    {
        await using var scene = await Scene.CreateAsync();
        var id = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        scene.Model.Failure = new ProviderTransientCompletionException(503);
        Assert.Equal(1, await scene.PassAsync());
        Assert.True(scene.Tracker.IsDown(scene.ProviderId));
        Assert.True(await ScalarAsync<bool>(scene.Cs,
            "SELECT state='pending' AND attempts=0 AND last_error IS NULL AND available_at > clock_timestamp() FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", id)));
        var readiness = await FeedbackCurationWorker.ReadinessAsync(scene.Registry, scene.Adapters, scene.Tracker, scene.Admin.Id, CancellationToken.None);
        Assert.True(readiness.Paused);
        // While it is down nothing is sent, however due the job is.
        var calls = scene.Model.Requests.Count;
        await scene.DueAsync();
        Assert.Equal(0, await scene.PassAsync());
        Assert.Equal(calls, scene.Model.Requests.Count);

        scene.Model.Failure = null;
        scene.Model.Fallback = Researcher;
        scene.Probe.Next(scene.ProviderId, ProviderProbeResult.Up((await scene.Registry.GetDefaultFeedbackCurationAsync(scene.Admin.Id, CancellationToken.None))!));
        await ProviderOutageTests.Armed(scene.Time, scene.Tracker, scene.ProviderId);
        scene.Time.Advance(TimeSpan.FromMinutes(1));
        await ProviderOutageTests.Eventually(() => !scene.Tracker.IsDown(scene.ProviderId));
        await scene.DueAsync();
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal("triage", await ScalarAsync<string>(scene.Cs, "SELECT kind FROM feedback_review_messages WHERE feedback_id=@id", ("id", id)));
    }

    // A TensorFold busy with conversations holds the curator's requests back, one per ten minutes getting through. A wait that
    // outlasts the job's twenty minutes is the server's load, not a failed attempt.
    [PostgreSqlFact]
    public async Task WaitingOutABusyServerDefersTheJobWithoutCountingAnAttempt()
    {
        var running = 1;
        await using var scene = await Scene.CreateAsync(tensorFoldLoad: () =>
            $$$"""{"schema_version":1,"limits":{"lanes":1},"load":{"requests_running":{{{running}}},"requests_waiting":0}}""");
        var id = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        scene.Model.Fallback = _ => Calls((FeedbackSourceSnapshot.SearchTool, new { query = "send" }));
        var pass = scene.PassAsync();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!pass.IsCompleted && DateTime.UtcNow < deadline)
        {
            // Only the armed recheck is let through, so the clock never outruns the curator.
            if (scene.Time.HasTimerDueAt(scene.Time.GetUtcNow() + BackgroundProviderLoadGate.RecheckDelay))
                scene.Time.Advance(BackgroundProviderLoadGate.RecheckDelay);
            else await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.Equal(1, await pass);
        Assert.Equal(FeedbackCuratorBudget.Triage.WallTime, scene.Time.Elapsed);
        Assert.Single(scene.Model.Requests);
        Assert.True(await ScalarAsync<bool>(scene.Cs,
            "SELECT state='pending' AND attempts=0 AND last_error IS NULL AND available_at > clock_timestamp() FROM feedback_curation_jobs WHERE feedback_id=@id", ("id", id)));

        running = 0;
        scene.Time.Advance(TensorFoldServerStatsReader.AvailableLifetime);
        scene.Model.Fallback = Researcher;
        await scene.DueAsync();
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal(1L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_review_messages WHERE feedback_id=@id AND kind='triage'", ("id", id)));
    }

    // Jobs take minutes, and clearing the provider says that no curation runs: the pass asks again before each job.
    [PostgreSqlFact]
    public async Task ClearingTheProviderDuringAPassSendsItNoFurtherFeedback()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        await scene.SubmitAsync(scene.Bob, "Send button missing on mobile.");
        scene.Model.Fallback = request =>
        {
            using var connection = new NpgsqlConnection(scene.Cs);
            connection.Open();
            using var clear = new NpgsqlCommand("UPDATE provider_defaults SET default_feedback_curation_provider_id=NULL WHERE owner_user_id IS NULL", connection);
            clear.ExecuteNonQuery();
            return Researcher(request);
        };
        Assert.Equal(1, await scene.PassAsync());
        Assert.Single(scene.Model.Requests.Select(Subject).Distinct());
        Assert.Equal(1L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_review_messages WHERE kind='triage'"));
        Assert.True(await ScalarAsync<bool>(scene.Cs, "SELECT count(*)=1 AND bool_and(state='pending' AND attempts=0) FROM feedback_curation_jobs"));
    }

    // A topic change holds the topics lock while it updates member submissions and queues rewrites. Whoever needs that lock too
    // must wait for it holding nothing, or the two deadlock and one of them fails.
    [PostgreSqlFact]
    public async Task ActionsThatTouchTopicsWaitForATopicChangeHoldingNothing()
    {
        await using var scene = await Scene.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var id = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        scene.Model.Fallback = Researcher;
        Assert.Equal(1, await scene.PassAsync());

        Assert.IsType<FeedbackReviewAction.Done>(await DuringATopicChangeAsync(async () =>
            await scene.ActAsync(revision => scene.Store.MarkReadyAsync(scene.Admin.Id, id, "Fix it.", revision, token), id)));
        var placement = (await scene.Store.ClaimAsync(scene.Admin.Id, token))!;
        Assert.Equal("overview", placement.Kind);
        Assert.True(await DuringATopicChangeAsync(() => scene.Store.CompleteOverviewAsync(scene.Admin.Id, placement,
            new(false, null, "The report.", Topic("Send button", id)), token)));
        var topic = await ScalarAsync<Guid>(scene.Cs, "SELECT topic_id FROM feedback_topic_members WHERE feedback_id=@id", ("id", id));
        await ExecuteAsync(scene.Cs, "INSERT INTO feedback_curation_jobs (id, kind, topic_id) VALUES (gen_random_uuid(), 'refresh', @topic)", ("topic", topic));
        var rewrite = (await scene.Store.ClaimAsync(scene.Admin.Id, token))!;
        Assert.Equal("refresh", rewrite.Kind);
        Assert.True(await DuringATopicChangeAsync(() => scene.Store.CompleteRefreshAsync(scene.Admin.Id, rewrite, topic, Topic("Send button", id), [id], token)));
        Assert.IsType<FeedbackReviewAction.Done>(await DuringATopicChangeAsync(async () =>
            await scene.ActAsync(revision => scene.Store.DeclineAsync(scene.Admin.Id, id, null, revision, token), id)));

        async Task<T> DuringATopicChangeAsync<T>(Func<Task<T>> act)
        {
            await using var connection = new NpgsqlConnection(scene.Cs);
            await connection.OpenAsync(token);
            await using var change = await connection.BeginTransactionAsync(token);
            await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, change))
            {
                hold.Parameters.AddWithValue("key", FeedbackCurationStore.TopicLockKey);
                await hold.ExecuteNonQueryAsync(token);
            }
            var acting = act();
            await ProviderOutageTests.Eventually(() => Waits());
            await using (var update = new NpgsqlCommand("""
                SET LOCAL lock_timeout = '5s';
                UPDATE feedback SET updated_at = updated_at WHERE id = @id;
                UPDATE feedback_curation_jobs SET available_at = available_at;
                """, connection, change))
            {
                update.Parameters.AddWithValue("id", id);
                await update.ExecuteNonQueryAsync(token);
            }
            await change.CommitAsync(token);
            return await acting;

            bool Waits()
            {
                using var observer = new NpgsqlConnection(scene.Cs);
                observer.Open();
                using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                        AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                        AND ((classid::bigint << 32) | objid::bigint) = @key)
                    """, observer);
                waiting.Parameters.AddWithValue("key", FeedbackCurationStore.TopicLockKey);
                return (bool)waiting.ExecuteScalar()!;
            }
        }
    }

    [PostgreSqlFact]
    public async Task TheReviewConversationRoundTripsAndMarkReadyPlacesFeedbackInTheOverview()
    {
        await using var scene = await Scene.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        scene.Model.Fallback = Researcher;
        var a = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        Assert.Equal(1, await scene.PassAsync());

        // An Administrator's message opens the discussion and queues exactly one reply.
        const string question = "Check whether it also happens in landscape, and keep the desktop layout as it is.";
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.PostMessageAsync(scene.Admin.Id, a, question, revision, token), a));
        Assert.Equal("in_discussion", await ScalarAsync<string>(scene.Cs, "SELECT review_state FROM feedback WHERE id=@id", ("id", a)));
        Assert.Equal("reply_pending", Assert.IsType<FeedbackReviewAction.Refused>(
            await scene.ActAsync(revision => scene.Store.PostMessageAsync(scene.Admin.Id, a, "And?", revision, token), a)).Code);
        scene.Model.Script.Enqueue(request =>
        {
            Assert.StartsWith(FeedbackCurator.ReplyTask, Prompt(request), StringComparison.Ordinal);
            Assert.Contains($"Administrator Ada Admin", Prompt(request), StringComparison.Ordinal);
            Assert.Contains(question, Prompt(request), StringComparison.Ordinal);
            Assert.Contains("Your current analysis:", Prompt(request), StringComparison.Ordinal);
            // The curator's own earlier output was written from untrusted data, so it is fenced as data too.
            Assert.Matches("<untrusted-data source=\"your earlier reply\" boundary=\"[0-9a-f]{24}\">\nActionable:", Prompt(request));
            Assert.Matches("<untrusted-data source=\"your current analysis\" boundary=\"[0-9a-f]{24}\">\n\\{", Prompt(request));
            return Calls((FeedbackCurationOutput.AnalysisTool, Analysis("It happens in landscape too; the desktop layout is untouched by the fix.")));
        });
        Assert.Equal(1, await scene.PassAsync());

        // A reply interrupted by a stop resumes: the lapsed lease returns the job and the next pass answers it.
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.PostMessageAsync(scene.Admin.Id, a, "Size?", revision, token), a));
        var claimed = (await scene.Store.ClaimAsync(scene.Admin.Id, token))!;
        Assert.Equal("reply", claimed.Kind);
        await ExecuteAsync(scene.Cs, "UPDATE feedback_curation_jobs SET lease_until = clock_timestamp() - interval '1 second'");
        Assert.Equal(1, await scene.PassAsync());
        var thread = await scene.Store.ReviewAsync(scene.Admin.Id, a, token);
        Assert.Equal(["triage", "administrator", "curator", "administrator", "curator"], thread!.Messages.Select(message => message.Kind));
        Assert.Equal("It happens in landscape too; the desktop layout is untouched by the fix.", thread.Messages[2].Body);

        // Mark ready freezes the latest analysis with the direction, verbatim; the overview step creates a topic.
        const string direction = "Fix it in the next release; keep the desktop layout.";
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.MarkReadyAsync(scene.Admin.Id, a, direction, revision, token), a));
        Assert.Equal(5, await ScalarAsync<int>(scene.Cs, "SELECT ready_sequence FROM feedback WHERE id=@id", ("id", a)));
        scene.Model.Script.Enqueue(request =>
        {
            Assert.StartsWith(FeedbackCurator.OverviewTask, Prompt(request), StringComparison.Ordinal);
            Assert.Contains("The agreed analysis (frozen at Mark ready):\n<untrusted-data source=\"agreed analysis\"", Prompt(request), StringComparison.Ordinal);
            Assert.Contains(direction, Prompt(request), StringComparison.Ordinal);
            Assert.Equal([FeedbackCurator.GetFeedbackTool, FeedbackCurator.GetTopicTool, FeedbackCurator.ListTopicsTool, FeedbackSourceSnapshot.ReadTool,
                FeedbackCurator.SearchFeedbackTool, FeedbackSourceSnapshot.SearchTool, FeedbackCurationOutput.OverviewTool], ToolNames(request));
            return Calls((FeedbackCurationOutput.OverviewTool, new JsonObject
            {
                ["decision"] = "create",
                ["topicId"] = "",
                ["contribution"] = "The first report.",
                ["topic"] = Topic("Mobile composer", a),
            }));
        });
        Assert.Equal(1, await scene.PassAsync());
        var topicId = await ScalarAsync<Guid>(scene.Cs, "SELECT topic_id FROM feedback_topic_members WHERE feedback_id=@id", ("id", a));

        // A second ready submission joins it: the candidate came from embedding similarity, the model confirmed it.
        var b = await scene.SubmitAsync(scene.Bob, "Send button missing on mobile.");
        Assert.Equal(1, await scene.PassAsync());
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.MarkReadyAsync(scene.Admin.Id, b, "Same fix.", revision, token), b));
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains($"topic {topicId}", Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurator.GetTopicTool, new { id = topicId.ToString() }));
        });
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains("Mobile composer", LastResult(request)!.Content, StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.OverviewTool, new JsonObject
            {
                ["decision"] = "join",
                ["topicId"] = topicId.ToString(),
                ["contribution"] = "Adds the phone model.",
                ["topic"] = Topic("Mobile composer layout", a, b),
            }));
        });
        Assert.Equal(1, await scene.PassAsync());

        await using var app = new DatabaseApplicationFactory(scene.Cs, scene.Admin);
        using var client = app.CreateClient();
        var topics = await client.GetFromJsonAsync<JsonElement>("/api/admin/feedback/topics", token);
        var card = Assert.Single(topics.GetProperty("topics").EnumerateArray());
        Assert.Equal(("Mobile composer layout", 2, 2, false), (card.GetProperty("content").GetProperty("title").GetString(), card.GetProperty("version").GetInt32(),
            card.GetProperty("reports").GetInt32(), card.GetProperty("stale").GetBoolean()));
        // Attribution: each finding names the submission it came from; the direction is the Administrator's, verbatim.
        Assert.Equal([[a.ToString()], [b.ToString()]], card.GetProperty("content").GetProperty("findings").EnumerateArray()
            .Select(finding => finding.GetProperty("feedbackIds").EnumerateArray().Select(id => id.GetString()).ToArray()));
        Assert.Equal([direction, "Same fix."], card.GetProperty("members").EnumerateArray().OrderBy(member => member.GetProperty("createdAt").GetDateTimeOffset())
            .Select(member => member.GetProperty("direction").GetString()));
        Assert.Equal("Adds the phone model.", card.GetProperty("members").EnumerateArray().Single(member => member.GetProperty("feedbackId").GetGuid() == b)
            .GetProperty("contribution").GetString());
        Assert.Equal(85, card.GetProperty("priority").GetInt32());

        // A decision on the topic reaches every ready member, and only an Administrator makes it.
        async Task<string> Seen(CurrentUser user, Guid id) =>
            (await scene.Feedback.GetAsync(user.Id, id, token))!.Summary.SubmitterStatus;
        Assert.Equal("under_review", await Seen(scene.Alice, a));
        using (var status = await client.PutAsJsonAsync($"/api/admin/feedback/topics/{topicId}/status",
            new { status = "planned", expectedRevision = card.GetProperty("revision").GetInt64() }, token))
            Assert.Equal(HttpStatusCode.NoContent, status.StatusCode);
        Assert.Equal(("planned", "planned"), (await Seen(scene.Alice, a), await Seen(scene.Bob, b)));

        // Reopen: back under review (the topic keeps it), and Mark ready again places it again and restores the decision.
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.ReopenAsync(scene.Admin.Id, a, revision, token), a));
        Assert.Equal("under_review", await Seen(scene.Alice, a));
        Assert.Equal(topicId, await ScalarAsync<Guid>(scene.Cs, "SELECT topic_id FROM feedback_topic_members WHERE feedback_id=@id", ("id", a)));
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.MarkReadyAsync(scene.Admin.Id, a, "Still planned.", revision, token), a));
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains($"It was in topic {topicId} before it was reopened", Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.OverviewTool, new JsonObject
            {
                ["decision"] = "join",
                ["topicId"] = topicId.ToString(),
                ["contribution"] = "Still the first report.",
                ["topic"] = Topic("Mobile composer layout", a, b),
            }));
        });
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal("planned", await Seen(scene.Alice, a));

        // Declining a member takes it out; the topic is then stale, and the idle pass rewrites it from its members.
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.DeclineAsync(scene.Admin.Id, b, null, revision, token), b));
        Assert.Equal("declined", await Seen(scene.Bob, b));
        Assert.True((await scene.Store.OpenTopicAsync(scene.Admin.Id, topicId, token))!.Stale);
        Assert.Equal(0, await scene.PassAsync());
        scene.Model.Script.Enqueue(request =>
        {
            Assert.StartsWith(FeedbackCurator.RefreshTask, Prompt(request), StringComparison.Ordinal);
            Assert.DoesNotContain($"feedback {b}", Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.TopicTool, new JsonObject { ["topic"] = Topic("Mobile composer layout", a) }));
        });
        Assert.Equal(1, await scene.PassAsync());
        var history = (await scene.Store.TopicAsync(scene.Admin.Id, topicId, token))!.Value;
        Assert.False(history.Topic.Stale);
        // Every version is kept.
        Assert.Equal([(4, "refreshed"), (3, "joined"), (2, "joined"), (1, "created")], history.Versions.Select(version => (version.Version, version.Origin)));
    }

    [PostgreSqlFact]
    public async Task AMessageBeforeTheTriageWaitsForItSoTheReplyStaysTheCurrentAnalysis()
    {
        await using var scene = await Scene.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        // An Administrator writes before any pass queued the triage: the message queues it, and the reply waits for it.
        var a = await scene.SubmitAsync(scene.Alice, "The send button is hidden on phones.");
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.PostMessageAsync(scene.Admin.Id, a, "Landscape too?", revision, token), a));
        Assert.Equal(["reply", "triage"], (await scene.Store.ReviewAsync(scene.Admin.Id, a, token))!.Jobs.Select(job => job.Kind).Order(StringComparer.Ordinal));
        Assert.Equal("triage", (await scene.Store.ClaimAsync(scene.Admin.Id, token))!.Kind);
        // While the triage runs, the reply is not due.
        Assert.Null(await scene.Store.ClaimAsync(scene.Admin.Id, token));
        await ExecuteAsync(scene.Cs, "UPDATE feedback_curation_jobs SET lease_until = clock_timestamp() - interval '1 second'");
        scene.Model.Script.Enqueue(request =>
        {
            Assert.StartsWith(FeedbackCurator.TriageTask, Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.AnalysisTool, Analysis()));
        });
        scene.Model.Script.Enqueue(request =>
        {
            Assert.StartsWith(FeedbackCurator.ReplyTask, Prompt(request), StringComparison.Ordinal);
            Assert.Contains("Your current analysis:", Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.AnalysisTool, Analysis("Landscape too.")));
        });
        Assert.Equal(2, await scene.PassAsync());
        var thread = (await scene.Store.ReviewAsync(scene.Admin.Id, a, token))!;
        Assert.Equal(["administrator", "triage", "curator"], thread.Messages.Select(message => message.Kind));
        Assert.Equal("Landscape too.", thread.Messages[^1].Body);
        Assert.Empty(thread.Jobs);
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.MarkReadyAsync(scene.Admin.Id, a, "Fix it.", revision, token), a));
        Assert.Equal(3, await ScalarAsync<int>(scene.Cs, "SELECT ready_sequence FROM feedback WHERE id=@id", ("id", a)));

        // A failed triage no longer holds a reply back.
        var b = await scene.SubmitAsync(scene.Bob, "Send button missing on mobile.");
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.PostMessageAsync(scene.Admin.Id, b, "Which phone?", revision, token), b));
        await ExecuteAsync(scene.Cs, "UPDATE feedback_curation_jobs SET state = 'failed', attempts = 4, last_error = 'Failed.' WHERE kind = 'triage' AND feedback_id = @id", ("id", b));
        Assert.Equal("reply", (await scene.Store.ClaimAsync(scene.Admin.Id, token))!.Kind);
    }

    [PostgreSqlFact]
    public async Task AdministratorsMergeAndSplitTopicsAndTheMergedTopicIsRewritten()
    {
        await using var scene = await Scene.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var (a, b) = (await scene.SubmitAsync(scene.Alice, "First"), await scene.SubmitAsync(scene.Bob, "Second"));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(scene.Cs, """
            UPDATE feedback SET review_state='ready', admin_direction='Go' WHERE id IN (@a, @b);
            INSERT INTO feedback_topics (id, status) VALUES (@first, 'planned'), (@second, 'open');
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin) VALUES
                (@first, 1, @c1::jsonb, ARRAY[@a], 'created'), (@second, 1, @c2::jsonb, ARRAY[@b], 'created');
            INSERT INTO feedback_topic_members (feedback_id, topic_id) VALUES (@a, @first), (@b, @second);
            """, ("a", a), ("b", b), ("first", first), ("second", second),
            ("c1", Topic("First topic", a).ToJsonString()), ("c2", Topic("Second topic", b).ToJsonString()));
        // The second topic's rewrite failed for good; no page shows it once the topic is merged away.
        await ExecuteAsync(scene.Cs, """
            INSERT INTO feedback_curation_jobs (id, kind, topic_id, state, attempts, last_error) VALUES (gen_random_uuid(), 'refresh', @second, 'failed', 4, 'Failed.')
            """, ("second", second));

        Assert.Equal("invalid_merge", Assert.IsType<FeedbackCurationStore.TopicAction.Refused>(await scene.Store.MergeTopicsAsync(scene.Admin.Id, first, [first], token)).Code);
        Assert.IsType<FeedbackCurationStore.TopicAction.Done>(await scene.Store.MergeTopicsAsync(scene.Admin.Id, first, [second], token));
        Assert.True(await ScalarAsync<bool>(scene.Cs, "SELECT retired_at IS NOT NULL AND merged_into=@first FROM feedback_topics WHERE id=@second", ("first", first), ("second", second)));
        // The moved member takes the target's decision.
        Assert.Equal("planned", await ScalarAsync<string>(scene.Cs, "SELECT resolution FROM feedback WHERE id=@b", ("b", b)));
        Assert.Single(await scene.Store.TopicsAsync(scene.Admin.Id, token));
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains($"feedback {a}", Prompt(request), StringComparison.Ordinal);
            Assert.Contains($"feedback {b}", Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.TopicTool, new JsonObject { ["topic"] = Topic("Merged topic", a, b) }));
        });
        Assert.Equal(1, await scene.PassAsync());
        var merged = (await scene.Store.OpenTopicAsync(scene.Admin.Id, first, token))!;
        Assert.Equal(("Merged topic", 2, false), (merged.Content["title"]!.GetValue<string>(), merged.Version, merged.Stale));
        Assert.Equal(0, (await scene.Store.CountsAsync(scene.Admin.Id, token)).FailedJobs);

        Assert.Equal("invalid_split", Assert.IsType<FeedbackCurationStore.TopicAction.Refused>(
            (await scene.Store.SplitTopicAsync(scene.Admin.Id, first, [a, b], token)).Result).Code);
        var (split, created) = await scene.Store.SplitTopicAsync(scene.Admin.Id, first, [b], token);
        Assert.IsType<FeedbackCurationStore.TopicAction.Done>(split);
        // Split off into an open topic, so its decision clears; both halves are rewritten.
        Assert.True(await ScalarAsync<bool>(scene.Cs, "SELECT resolution IS NULL FROM feedback WHERE id=@b", ("b", b)));
        scene.Model.Fallback = request => Calls((FeedbackCurationOutput.TopicTool, new JsonObject
        {
            ["topic"] = Topic("Rewritten", Prompt(request).Contains($"feedback {a}", StringComparison.Ordinal) ? a : b),
        }));
        Assert.Equal(2, await scene.PassAsync());
        Assert.All(await scene.Store.TopicsAsync(scene.Admin.Id, token), topic => Assert.False(topic.Stale));
        Assert.Equal([a], (await scene.Store.OpenTopicAsync(scene.Admin.Id, first, token))!.Members.Select(member => member.FeedbackId));
        Assert.Equal([b], (await scene.Store.OpenTopicAsync(scene.Admin.Id, created!.Value, token))!.Members.Select(member => member.FeedbackId));
        Assert.Equal(1L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM account_audit_events WHERE action='feedback.topic_split'"));
    }

    // A rewrite drops what comes from no current submission, so those it cannot show in full are still named as current.
    [PostgreSqlFact]
    public async Task ARewriteNamesTheCurrentSubmissionsPastTheOnesItShows()
    {
        await using var scene = await Scene.CreateAsync();
        var ids = Enumerable.Range(0, FeedbackCurator.MaximumRefreshMembers + 2).Select(_ => Guid.NewGuid()).ToArray();
        var topic = Guid.NewGuid();
        await ExecuteAsync(scene.Cs, """
            INSERT INTO feedback (id, owner_user_id, category, body, review_state, admin_direction, created_at)
            SELECT id, @owner, 'bug', 'Report ' || position, 'ready', 'Go', clock_timestamp() + position * interval '1 second'
            FROM unnest(@ids) WITH ORDINALITY AS wanted(id, position);
            INSERT INTO feedback_topics (id) VALUES (@topic);
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin) VALUES (@topic, 1, @content::jsonb, @ids, 'created');
            INSERT INTO feedback_topic_members (feedback_id, topic_id) SELECT unnest(@ids), @topic;
            INSERT INTO feedback_curation_jobs (id, kind, topic_id) VALUES (gen_random_uuid(), 'refresh', @topic);
            """, ("owner", scene.Alice.Id), ("ids", ids), ("topic", topic), ("content", Topic("Many reports", ids[^1]).ToJsonString()));
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains($"feedback {ids[^3]}", Prompt(request), StringComparison.Ordinal);
            Assert.DoesNotContain($"feedback {ids[^2]}", Prompt(request), StringComparison.Ordinal);
            Assert.Contains($"{ids[^2]}, {ids[^1]}.", Prompt(request), StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.TopicTool, new JsonObject { ["topic"] = Topic("Many reports", ids[0], ids[^1]) }));
        });
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal(2, (await scene.Store.OpenTopicAsync(scene.Admin.Id, topic, TestContext.Current.CancellationToken))!.Version);
    }

    [PostgreSqlFact]
    public async Task OnlyAnActiveAdministratorReadsOrWritesCurationData()
    {
        await using var scene = await Scene.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        scene.Model.Fallback = Researcher;
        var a = await scene.SubmitAsync(scene.Alice, "Mine.");
        Assert.Equal(1, await scene.PassAsync());
        Assert.IsType<FeedbackReviewAction.Done>(await scene.ActAsync(revision => scene.Store.PostMessageAsync(scene.Admin.Id, a, "Hi", revision, token), a));
        await ExecuteAsync(scene.Cs, """
            INSERT INTO feedback_topics (id) VALUES (@topic);
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin) VALUES (@topic, 1, '{}', ARRAY[@a], 'created');
            INSERT INTO feedback_topic_members (feedback_id, topic_id) VALUES (@a, @topic);
            """, ("topic", Guid.NewGuid()), ("a", a));
        string[] tables = ["feedback_review_messages", "feedback_curation_jobs", "feedback_topics", "feedback_topic_versions", "feedback_topic_members", "feedback_embeddings"];
        async Task<long> CountAs(Guid owner, string table)
        {
            await using var scope = await OwnerDb.BeginAsync(scene.Cs, owner, token);
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", scope.Connection, scope.Transaction);
            return (long)(await command.ExecuteScalarAsync(token))!;
        }
        foreach (var table in tables)
        {
            Assert.True(await CountAs(scene.Admin.Id, table) > 0, table);
            // The submitter reads none of the curation of their own feedback.
            Assert.Equal(0L, await CountAs(scene.Alice.Id, table));
        }
        await using (var scope = await OwnerDb.BeginAsync(scene.Cs, scene.Alice.Id, token))
        await using (var forge = new NpgsqlCommand("INSERT INTO feedback_review_messages (id, feedback_id, sequence, kind, body) VALUES (gen_random_uuid(), @a, 50, 'administrator', 'Forged')",
            scope.Connection, scope.Transaction))
        {
            forge.Parameters.AddWithValue("a", a);
            await Assert.ThrowsAsync<PostgresException>(() => forge.ExecuteNonQueryAsync(token));
        }
        // A demoted or disabled Administrator's transaction reads none either: the database decides.
        await ExecuteAsync(scene.Cs, "UPDATE users SET role='User' WHERE id=@id", ("id", scene.Admin.Id));
        foreach (var table in tables) Assert.Equal(0L, await CountAs(scene.Admin.Id, table));
        await ExecuteAsync(scene.Cs, "UPDATE users SET role='Administrator', state='disabled' WHERE id=@id", ("id", scene.Admin.Id));
        foreach (var table in tables) Assert.Equal(0L, await CountAs(scene.Admin.Id, table));
        // With no active Administrator to act as, the worker runs nothing.
        Assert.Null(await scene.Store.ActingAdministratorAsync(token));
        Assert.Equal(0, await scene.PassAsync());
        await ExecuteAsync(scene.Cs, "UPDATE users SET state='active' WHERE id=@id", ("id", scene.Admin.Id));
        // And through the API, a User is refused every curation route (EndpointClassificationTests checks them all).
        await using var app = new DatabaseApplicationFactory(scene.Cs, scene.Alice);
        using var client = app.CreateClient();
        using var refused = await client.GetAsync("/api/admin/feedback/topics", token);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [PostgreSqlFact]
    public async Task ScreenshotsReachOnlyAModelThatAcceptsImagesAndWebResearchUsesTheRunsWebFetch()
    {
        await using var server = new WebFetchServiceTests.HttpFixture();
        server.Route("/composer", WebFetchServiceTests.HttpFixture.Ok("text/plain", "Flex rows wrap with flex-wrap."));
        using var fetch = WebFetchServiceTests.FixtureOnly(server);
        await using var scene = await Scene.CreateAsync(webFetch: fetch);
        var png = FeedbackContractTests.Png(6, 3);
        var id = await scene.SubmitAsync(scene.Alice, "See the screenshot.", png);
        scene.Model.Images = true;
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains("view them with view_screenshot", Prompt(request), StringComparison.Ordinal);
            Assert.Contains(FeedbackCurator.ScreenshotTool, ToolNames(request));
            Assert.Contains(WebFetchTool.Name, ToolNames(request));
            Assert.DoesNotContain(WebSearchTool.Name, ToolNames(request));
            return Calls((FeedbackCurator.ScreenshotTool, new { index = 1 }), (WebFetchTool.Name, new { url = $"http://docs.test:{server.Port}/composer" }));
        });
        scene.Model.Script.Enqueue(request =>
        {
            var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(png), results[0].Image!.DataUrl);
            Assert.Contains("Flex rows wrap with flex-wrap.", results[1].Content, StringComparison.Ordinal);
            return Calls((FeedbackCurationOutput.AnalysisTool, Analysis()));
        });
        Assert.Equal(1, await scene.PassAsync());
        Assert.Single(server.Requests);

        // A model without image input is told the screenshots were not viewed, and has no tool to view them.
        scene.Model.Images = false;
        await scene.SubmitAsync(scene.Bob, "Also see mine.", png);
        scene.Model.Script.Enqueue(request =>
        {
            Assert.Contains("Screenshots: 1, not viewed (this model does not accept images)", Prompt(request), StringComparison.Ordinal);
            Assert.DoesNotContain(FeedbackCurator.ScreenshotTool, ToolNames(request));
            return Calls((FeedbackCurationOutput.AnalysisTool, Analysis()));
        });
        Assert.Equal(1, await scene.PassAsync());
        Assert.Equal(2L, await ScalarAsync<long>(scene.Cs, "SELECT count(*) FROM feedback_review_messages WHERE kind='triage'"));
        Assert.NotEqual(Guid.Empty, id);
    }
}
