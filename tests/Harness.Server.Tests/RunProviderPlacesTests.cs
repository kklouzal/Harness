using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Each model server has its own places for runs (RunProviderPlaces): a full one never holds up another, and one that reports
/// how many requests it serves at once gets that many runs.
/// </summary>
public sealed class RunProviderPlacesTests
{
    private const string TensorFoldUrl = "http://tensorfold.invalid/";
    private const string LlamaUrl = "http://llama.invalid/";

    [Fact]
    public async Task AServerThatReportsItsLanesGetsThatManyRunsAndHoldsUpNoOther()
    {
        var server = new Servers { Lanes = 6 };
        var (places, wake) = server.Places();
        var big = Provider(ProviderTypes.TensorFold, TensorFoldUrl + "v1/");
        var held = Take(places, big, 4);
        // The number is read only once it matters, and never waited for.
        Assert.Empty(server.Http.Paths);
        Assert.Equal(RunRoom.None, places.RoomFor(big, Token));
        Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(big, Token));
        held.AddRange(Take(places, big, 2));
        Assert.Equal(RunRoom.None, places.RoomFor(big, Token));
        // Another provider entry for the same server shares its places; another server has its own.
        Assert.Equal(RunRoom.None, places.RoomFor(Provider(ProviderTypes.TensorFold, TensorFoldUrl), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.LlamaCpp, LlamaUrl), Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.Codex, null), Token));
        held[0].Dispose();
        held[0].Dispose(); // A place is given back once.
        Assert.Equal(RunRoom.Any, places.RoomFor(big, Token));
        held.AddRange(Take(places, big, 1));
        Assert.Equal(RunRoom.None, places.RoomFor(big, Token));
        Assert.Single(server.Http.Paths);
    }

    [Fact]
    public async Task AServerThatReportsFewerOrNothingKeepsTheDefaultNumber()
    {
        var server = new Servers { Slots = 1 };
        var (places, _) = server.Places();
        foreach (var provider in new[] { Provider(ProviderTypes.LlamaCpp, LlamaUrl), Provider(ProviderTypes.Vllm, "http://vllm.invalid/"),
                     Provider(ProviderTypes.Codex, null) })
        {
            Take(places, provider, RunProviderPlaces.DefaultPerProvider - 1);
            Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
            Take(places, provider, 1);
            Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
            await places.SettleAsync();
            Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
        }
        Assert.Equal(["/props"], server.Http.Paths);
    }

    [Fact]
    public async Task LlamaCppSlotsCountAsTensorFoldLanesDo()
    {
        var (places, _) = new Servers { Slots = 5 }.Places();
        var provider = Provider(ProviderTypes.LlamaCpp, LlamaUrl);
        Take(places, provider, 4);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 1);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
    }

    [Fact]
    public async Task SubagentsFillAServerButOtherRunsStillStart()
    {
        var (places, _) = new Servers { Lanes = 6 }.Places();
        var provider = Provider(ProviderTypes.TensorFold, TensorFoldUrl);
        Take(places, provider, 4, subagent: true);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        Take(places, provider, 2, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Take(places, provider, 3);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Take(places, provider, 1);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
    }

    [Fact]
    public async Task AFullMemoryHoldsSubagentsBackAndASilentServerKeepsItsNumber()
    {
        var server = new Servers { Lanes = 8, HeldForMemory = true };
        var (places, _) = server.Places();
        var provider = Provider(ProviderTypes.TensorFold, TensorFoldUrl);
        Take(places, provider, 4, subagent: true);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));

        server.HeldForMemory = false;
        await RereadAsync();
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));

        server.Lanes = null; // It no longer answers.
        await RereadAsync();
        Take(places, provider, 3, subagent: true);
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 1, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));

        async Task RereadAsync()
        {
            server.Clock.Advance(RunProviderPlaces.ReadingLifetime);
            places.RoomFor(provider, Token);
            await places.SettleAsync();
        }
    }

    [Fact]
    public async Task OneServerNeverTakesTheInstallationsLastPlaces()
    {
        var (places, _) = new Servers { Lanes = 64 }.Places(("RunWorker:MaxConcurrency", "16"));
        var provider = Provider(ProviderTypes.TensorFold, TensorFoldUrl);
        Take(places, provider, 4);
        places.RoomFor(provider, Token);
        await places.SettleAsync();
        // Subagents stop two places earlier, so a lead whose team fills the server still goes on.
        Take(places, provider, 7, subagent: true);
        Assert.Equal(RunRoom.Any, places.RoomFor(provider, Token));
        Take(places, provider, 1, subagent: true);
        Assert.Equal(RunRoom.Conversations, places.RoomFor(provider, Token));
        Take(places, provider, 2);
        Assert.Equal(RunRoom.None, places.RoomFor(provider, Token));
        Assert.Equal(RunRoom.Any, places.RoomFor(Provider(ProviderTypes.LlamaCpp, LlamaUrl), Token));
    }

    [Theory]
    [InlineData(null, 64, 4)]
    [InlineData("12", 12, 12)]
    public void TheLimitsAreConfigurable(string? value, int maximum, int perProvider)
    {
        var configuration = Configuration(("RunWorker:MaxConcurrency", value), ("RunWorker:ConcurrencyPerProvider", value));
        Assert.Equal(maximum, RunWorker.ReadMaxConcurrency(configuration));
        Assert.Equal(perProvider, RunProviderPlaces.ReadPerProvider(configuration));
        foreach (var invalid in new[] { "0", "65", "many", "" })
            Assert.Contains("RunWorker:ConcurrencyPerProvider", Assert.Throws<InvalidOperationException>(() =>
                RunProviderPlaces.ReadPerProvider(Configuration(("RunWorker:ConcurrencyPerProvider", invalid)))).Message, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task ARunIsClaimedOnlyWhileItsOwnProviderHasRoom()
    {
        await using var scene = await Scene.CreateAsync();
        var (places, _) = new Servers { Lanes = 4 }.Places();
        var settlement = new RunExecutionSettlement();
        var big = new List<Guid>();
        for (var i = 0; i < 5; i++) big.Add(await scene.QueueAsync(scene.TensorFold, subagent: i > 0));
        var small = await scene.QueueAsync(scene.LlamaCpp);

        var claims = new List<(RunExecutionSettlement.Execution Execution, IDisposable Place)>();
        // The full provider's oldest queued run is older than the other provider's, which starts all the same.
        for (var i = 0; i < 5; i++) await ClaimAsync();
        Assert.Equal([.. big.Take(4), small], claims.Select(claim => claim.Execution.Claim.Id));
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        // The team's lead does not wait for its subagents' queue.
        var lead = await scene.QueueAsync(scene.TensorFold);
        Assert.Equal(lead, (await ClaimAsync()).Id);
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        claims[1].Place.Dispose();
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places)); // Four still run: the lead took one.
        claims[^1].Place.Dispose();
        Assert.Equal(big[4], (await ClaimAsync()).Id);
        foreach (var (execution, _) in claims) execution.Dispose();

        async Task<RunWorker.RunClaim> ClaimAsync()
        {
            var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
            claims.Add((execution, places.Take(execution.Claim.Provider, execution.Claim.IsSubagent)));
            return execution.Claim;
        }
    }

    [PostgreSqlFact]
    public async Task AResumedRunWaitsForAPlaceAndAChangedAddressIsAnotherServer()
    {
        await using var scene = await Scene.CreateAsync();
        var (places, _) = new Servers().Places();
        var settlement = new RunExecutionSettlement();
        var held = Take(places, Provider(ProviderTypes.TensorFold, TensorFoldUrl), RunProviderPlaces.DefaultPerProvider);
        var resumed = await scene.QueueAsync(scene.TensorFold);
        await scene.ResumeAsync(resumed);
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        // Runs keep the address they were admitted with, so one provider can have runs for two servers.
        await scene.MoveTensorFoldAsync("http://moved.invalid/");
        var moved = await scene.QueueAsync(scene.TensorFold);
        Assert.Equal(moved, await ClaimAsync());
        Assert.Null(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
        held[0].Dispose();
        // Nothing else waits: the resumed run alone makes its provider one to ask for.
        Assert.Equal(resumed, await ClaimAsync());

        async Task<Guid> ClaimAsync()
        {
            using var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(scene.Cs, () => { }, Token, places: places));
            places.Take(execution.Claim.Provider, execution.Claim.IsSubagent);
            return execution.Claim.Id;
        }
    }

    // The reported fault: with one limit for every provider, four runs on one kept its other lanes idle and every other provider waiting.
    [PostgreSqlFact]
    public async Task TheWorkerFillsEveryProviderAtOnce()
    {
        await using var scene = await Scene.CreateAsync();
        var model = new ConcurrentQueue<string>();
        using var release = new SemaphoreSlim(0);
        var plugins = new[] { new BlockingChat(ProviderTypes.TensorFold, model, release), new BlockingChat(ProviderTypes.LlamaCpp, model, release) };
        var servers = new Servers { Lanes = 7 };
        await using var factory = new DatabaseApplicationFactory(scene.Cs, scene.Owner, scene.Workspace, services =>
        {
            services.RemoveAll<ProviderAdapterCatalog>();
            services.AddSingleton(new ProviderAdapterCatalog(plugins));
            services.RemoveAll<TensorFoldServerStatsReader>();
            services.AddSingleton(new TensorFoldServerStatsReader(servers.Http, NullLogger<TensorFoldServerStatsReader>.Instance));
            services.AddHostedService<RunWorker>();
        });
        for (var i = 0; i < 9; i++) await scene.QueueAsync(scene.TensorFold);
        await scene.QueueAsync(scene.LlamaCpp);
        _ = factory.Services;
        factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
        factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
        try
        {
            await StartedAsync(ProviderTypes.TensorFold, 7);
            await StartedAsync(ProviderTypes.LlamaCpp, 1);
            Assert.Equal(2, await scene.CountAsync("queued"));
            // A run that ends gives its place to the next one.
            release.Release(8);
            await StartedAsync(ProviderTypes.TensorFold, 9);
        }
        finally { release.Release(100); }
        var end = DateTime.UtcNow.AddSeconds(30);
        while (await scene.CountAsync("queued") + await scene.CountAsync("running") > 0)
        {
            Assert.True(DateTime.UtcNow < end, await scene.ErrorsAsync());
            await Task.Delay(50, Token);
        }

        async Task StartedAsync(string type, int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (model.Count(item => item == type) < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"Only {model.Count(item => item == type)} of {count} runs started on {type}; " +
                    await scene.ErrorsAsync());
                await Task.Delay(20, Token);
            }
            Assert.Equal(count, model.Count(item => item == type));
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static List<IDisposable> Take(RunProviderPlaces places, ProviderConfig provider, int count, bool subagent = false) =>
        [.. Enumerable.Range(0, count).Select(_ => places.Take(provider, subagent))];

    private static ProviderConfig Provider(string type, string? url) => new(Guid.NewGuid(), null, type, type,
        url is null ? null : new Uri(url), "test-model", TimeSpan.FromSeconds(30), true, 0);

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.Where(item => item.Value is not null).ToDictionary(item => item.Key, item => item.Value)).Build();

    private sealed class Servers
    {
        internal int? Lanes { get; set; }
        internal int? Slots { get; set; }
        internal bool HeldForMemory { get; set; }
        internal TensorFoldServerStatsTests.ManualClock Clock { get; } = new();
        internal TensorFoldServerStatsTests.Handler Http { get; }

        internal Servers() => Http = new(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/stats" when Lanes is { } lanes => TensorFoldServerStatsTests.Json(
                $$$"""{"object":"tensorfold.stats","schema_version":1,"limits":{"lanes":{{{lanes}}}},"load":{"held_for_memory":{{{(HeldForMemory ? "true" : "false")}}}}}"""),
            "/props" when Slots is { } slots => TensorFoldServerStatsTests.Json($$"""{"total_slots":{{slots}}}"""),
            _ => new(System.Net.HttpStatusCode.ServiceUnavailable)
        });

        internal (RunProviderPlaces Places, RunWorkerWakeSignal Wake) Places(params (string Key, string? Value)[] settings)
        {
            var wake = new RunWorkerWakeSignal();
            return (new(Configuration(settings), new(Http, NullLogger<TensorFoldServerStatsReader>.Instance, Clock),
                new(new OpenAiCompatibleContextService(Http), Clock), wake, NullLogger<RunProviderPlaces>.Instance, Clock), wake);
        }
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly PrivatePostgresSchema _schema = new();
        private readonly Guid _agent = Guid.NewGuid();
        private Guid _root;
        private int _members;
        internal string Cs => _schema.ConnectionString;
        internal CurrentUser Owner { get; private set; } = null!;
        internal string Workspace { get; } = Directory.CreateTempSubdirectory("harness-provider-places-").FullName;
        internal Guid TensorFold { get; } = Guid.NewGuid();
        internal Guid LlamaCpp { get; } = Guid.NewGuid();

        internal static async Task<Scene> CreateAsync()
        {
            var scene = new Scene();
            await scene._schema.InitializeAsync();
            scene.Owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(scene.Cs, $"places-{Guid.NewGuid():N}", "Places"), Token);
            await scene.ExecuteAsync("""
                INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,display_order,configuration) VALUES
                    (@tensorfold,NULL,'Large','tensorfold',@tensorfold_url,'test-model',30,TRUE,80,jsonb_build_object('baseUrl',@tensorfold_url)),
                    (@llama,NULL,'Small','llama.cpp',@llama_url,'test-model',30,TRUE,81,jsonb_build_object('baseUrl',@llama_url,'useFor','conversations'));
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Places','Prompt');
                """, ("tensorfold", scene.TensorFold), ("tensorfold_url", TensorFoldUrl), ("llama", scene.LlamaCpp), ("llama_url", LlamaUrl));
            return scene;
        }

        // A queued run in a conversation of its own; a subagent's conversation belongs to the first queued run's.
        internal async Task<Guid> QueueAsync(Guid provider, bool subagent = false)
        {
            var (run, conversation) = (Guid.NewGuid(), Guid.NewGuid());
            if (_root == Guid.Empty) _root = conversation;
            await ExecuteAsync("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                    VALUES(@conversation,@owner,@agent,'Places',@provider,'test-model');
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Hello');
                """ + (subagent ? """
                INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title)
                    VALUES(gen_random_uuid(),@owner,@root,@root,@conversation,@handle,'Member');
                """ : ""), ("run", run), ("conversation", conversation), ("provider", provider), ("root", _root), ("handle", $"part-{++_members}"));
            return run;
        }

        // The run paused for its provider, which has answered again.
        internal Task ResumeAsync(Guid run) => ExecuteAsync("""
            UPDATE runs SET status='running',started_at=clock_timestamp(),provider_wait_since=clock_timestamp(),provider_wait_state='{}',
                provider_wait_resume_at=clock_timestamp() WHERE id=@run
            """, ("run", run));

        internal Task MoveTensorFoldAsync(string url) => ExecuteAsync(
            "UPDATE providers SET base_url=@url,configuration=jsonb_build_object('baseUrl',@url) WHERE id=@provider",
            ("url", url), ("provider", TensorFold));

        internal async Task<long> CountAsync(string status) => (long)(await ScalarAsync("SELECT count(*) FROM runs WHERE status=@status", ("status", status)))!;

        internal async Task<string> ErrorsAsync() =>
            await ScalarAsync("SELECT string_agg(status || ' ' || COALESCE(error,''), '; ') FROM runs") as string ?? "no runs";

        private async Task ExecuteAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = Command(connection, sql, values);
            await command.ExecuteNonQueryAsync(Token);
        }

        private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync(Token);
            await using var command = Command(connection, sql, values);
            return await command.ExecuteScalarAsync(Token);
        }

        private NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner.Id);
            command.Parameters.AddWithValue("agent", _agent);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return command;
        }

        public async ValueTask DisposeAsync()
        {
            await PostgresTestSupport.DeleteUsers(Cs, Owner.Id);
            await _schema.DisposeAsync();
            Directory.Delete(Workspace, recursive: true);
        }
    }

    /// <summary>A chat provider whose every answer waits for the test.</summary>
    private sealed class BlockingChat(string type, ConcurrentQueue<string> started, SemaphoreSlim release) : IProviderPlugin, IProviderChatCapability,
        IProviderTurnExecutor, IProviderPromptMetricsCapability, IProviderModelCatalogCapability, IProviderDeferredToolExecutionCapability
    {
        public string ProviderType => type;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Blocking chat",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.ModelCatalog
            | ProviderCapabilities.PromptMetrics | ProviderCapabilities.DeferredToolExecution, []);

        public async Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken)
        {
            started.Enqueue(type);
            await release.WaitAsync(cancellationToken);
            return new(null, null, "Done.", null, [], new HarnessTurnUsage(10, 1, null), HarnessFinishReason.Completed);
        }

        private static readonly ProviderMetadata Metadata = new(new(ProviderContextState.Available, 100_000), new(ProviderCompatibilityState.Compatible, null));
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>([new("test-model")]);
    }
}
