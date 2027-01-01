using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;
using static Harness.Server.Tests.ActiveMemoryTestSupport;

namespace Harness.Server.Tests;

/// <summary>
/// Active memory on the test database with deterministic providers (docs/design/active-memory.md): the passage index,
/// task-formatted vectors, transcript exclusions, eligibility, notes and their lifetime, the summarizer's fallbacks and
/// weekly calibration. Each test owns a private schema, because the providers it uses are instance defaults.
/// </summary>
public sealed class ActiveMemoryPostgreSqlTests
{
    private sealed class Scene : IAsyncDisposable
    {
        internal required PrivatePostgresSchema Schema { get; init; }
        internal required string Cs { get; init; }
        internal required Guid Owner { get; init; }
        internal required Guid Agent { get; init; }
        internal required Guid Conversation { get; init; }
        internal required Services Services { get; init; }
        internal required Providers Providers { get; init; }
        internal MemoryWikiStore Wiki => new(Cs);
        public ValueTask DisposeAsync() => Schema.DisposeAsync();

        internal static async Task<Scene> CreateAsync(bool reranker = true, ProviderOutageTracker? outages = null)
        {
            var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            var cs = schema.ConnectionString;
            var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"active-memory-{Guid.NewGuid():N}", "Active memory"))).Id;
            var providers = await ConfigureAsync(cs, reranker);
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            await Execute(cs, """
                INSERT INTO agents (id, owner_user_id, name, system_prompt, active_memory, active_memory_summarize)
                VALUES (@agent, @owner, 'Agent', 'Prompt', TRUE, FALSE);
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Current');
                """, ("agent", agent), ("owner", owner), ("conversation", conversation));
            var services = Create(cs, outages);
            await SetThresholdsAsync(services, cs, owner, agent, Permissive, reranker);
            return new() { Schema = schema, Cs = cs, Owner = owner, Agent = agent, Conversation = conversation, Services = services, Providers = providers };
        }

        internal async Task<Guid> ConversationAsync(string title)
        {
            var id = Guid.NewGuid();
            await Execute(Cs, "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, @title)",
                ("id", id), ("owner", Owner), ("agent", Agent), ("title", title));
            return id;
        }

        // A queued run with its input, claimed (so it is running with its scope), as RunWorker would.
        // Each in a new conversation unless one is named: one conversation has one active run, and the repetition guard
        // compares consecutive messages of a conversation.
        internal async Task<(RunWorker.RunClaim Claim, Guid Scope, Guid Input)> ClaimAsync(string input, Guid? conversation = null)
        {
            conversation ??= await ConversationAsync("Turn");
            var run = Guid.NewGuid();
            var message = Guid.NewGuid();
            await Execute(Cs, """
                INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (@message, @owner, @conversation, @run, 0, 'user', @input);
                """, ("run", run), ("owner", Owner), ("conversation", conversation), ("message", message), ("input", input));
            var claim = (await RunWorker.ClaimAsync(Cs))!;
            Assert.Equal(run, claim.Id);
            var scope = await Scalar<Guid>(Cs, "SELECT execution_scope_id FROM runs WHERE id=@run", ("run", run));
            return (claim, scope, message);
        }

        internal async Task<string?> DeliverAsync(string input, Guid? conversation = null, IReadOnlyList<string>? recent = null)
        {
            var (claim, scope, anchor) = await ClaimAsync(input, conversation);
            var note = await Services.ActiveMemory.DeliverAsync(new(claim, scope, anchor, 0, input, recent ?? []), CancellationToken.None);
            await Execute(Cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", claim.Id));
            return note;
        }

        internal Task<string> OutcomeAsync() => Scalar<string>(Cs, "SELECT outcome FROM active_memory_notes ORDER BY created_at DESC LIMIT 1");
    }

    [PostgreSqlFact]
    public async Task ThePassageIndexFollowsPageEditsKeepsUnchangedVectorsAndDropsDeletedPages()
    {
        await using var scene = await Scene.CreateAsync();
        var page = await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets",
            "# Pets\n## Mochi\nMochi is a grey cat who eats salmon.\n## Neo\nNeo is a beagle born on 2019-04-02.");
        await IndexPassagesAsync(scene.Services.Store);
        var passages = await Rows(scene.Cs, "SELECT header || ' | ' || content FROM memory_wiki_passages WHERE page_id=@page ORDER BY ordinal", ("page", page.Id));
        Assert.Equal(["Page: Pets › Mochi | Mochi is a grey cat who eats salmon.", "Page: Pets › Neo | Neo is a beagle born on 2019-04-02."], passages);
        // Embedded as documents: EmbeddingGemma's document format, the page title, the contextual header.
        Assert.Contains("title: Pets | text: Page: Pets › Neo\nNeo is a beagle born on 2019-04-02.", scene.Services.Embedding.Inputs);
        Assert.Equal(2L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM memory_wiki_passages WHERE embedding IS NOT NULL"));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM memory_wiki_passage_jobs"));

        // Editing one section re-embeds only that passage.
        var before = scene.Services.Embedding.Calls;
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets",
            "# Pets\n## Mochi\nMochi is a grey cat who eats salmon.\n## Neo\nNeo is a beagle born on 2019-04-02 who loves the beach.");
        // Until the indexer runs, the old passages are not current, so recall never returns text the page no longer has.
        var stale = await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["beagle"], null,
            new(false, null, false, false), 20, CancellationToken.None);
        Assert.Empty(stale.Candidates);
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal(before + 1, scene.Services.Embedding.Calls);
        var current = await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["beach"], null,
            new(false, null, false, false), 20, CancellationToken.None);
        Assert.Equal("Neo is a beagle born on 2019-04-02 who loves the beach.", Assert.Single(current.Candidates).Content);

        // memory_search returns the passage under its header, as the page's memory id.
        var recalled = await MemoryRecallTestSupport.RecallAsync(scene.Cs, scene.Owner, scene.Agent, "salmon", 4, CancellationToken.None);
        Assert.Equal((page.Id, "Page: Pets › Mochi\nMochi is a grey cat who eats salmon."), (recalled[0].Id, recalled[0].Content));

        // A deleted page takes its passages and job with it.
        await Execute(scene.Cs, "DELETE FROM agent_memory_wiki_pages WHERE id=@page", ("page", page.Id));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM memory_wiki_passages"));
    }

    // A page whose passages wait for the embedding provider is split again at every attempt: that writes only what changed.
    [PostgreSqlFact]
    public async Task ARepeatedAttemptWritesNoPassageThatIsAlreadyThere()
    {
        await using var scene = await Scene.CreateAsync();
        var page = await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Mochi\nA grey cat.\n## Neo\nA beagle.\n## Rex\nA parrot.");
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal(["A grey cat. current, embedded", "A beagle. current, embedded", "A parrot. current, embedded"], await PassagesAsync());

        scene.Services.Embedding.Failure = new ProviderUnavailableException("The embedding provider is unavailable.");
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Mochi\nA grey cat.\n## Neo\nA corgi.");
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal(["A grey cat. current, embedded", "A corgi. current, waiting"], await PassagesAsync());
        var written = await VersionsAsync();

        var asked = scene.Services.Embedding.Calls;
        await RetryAsync();
        Assert.Equal(asked + 1, scene.Services.Embedding.Calls);
        Assert.Equal(written, await VersionsAsync());

        // The attempt that succeeds writes the one missing vector.
        scene.Services.Embedding.Failure = null;
        await RetryAsync();
        Assert.Equal(["A grey cat. current, embedded", "A corgi. current, embedded"], await PassagesAsync());
        var embedded = await VersionsAsync();
        Assert.Equal(written[0], embedded[0]);
        Assert.NotEqual(written[1], embedded[1]);

        async Task RetryAsync()
        {
            await Execute(scene.Cs, "UPDATE memory_wiki_passage_jobs SET available_at=clock_timestamp() WHERE page_id=@page", ("page", page.Id));
            await IndexPassagesAsync(scene.Services.Store);
        }
        Task<List<string>> PassagesAsync() => Rows(scene.Cs, """
            SELECT passage.content || CASE WHEN passage.page_revision=wiki.revision THEN ' current, ' ELSE ' old, ' END
                || CASE WHEN passage.embedding IS NULL THEN 'waiting' ELSE 'embedded' END
            FROM memory_wiki_passages passage JOIN agent_memory_wiki_pages wiki ON wiki.id=passage.page_id
            WHERE passage.page_id=@page ORDER BY passage.ordinal
            """, ("page", page.Id));
        // A row that is written gets another xmin.
        Task<List<string>> VersionsAsync() => Rows(scene.Cs, "SELECT xmin::text FROM memory_wiki_passages WHERE page_id=@page ORDER BY ordinal", ("page", page.Id));
    }

    // Everything that writes or deletes a page holds the page, then takes its passage job (the trigger re-arms it, the
    // cascade deletes it). The indexer locks in that order too: holding the job while it waited for the page, it and the
    // page's writer waited for each other, and the write that lost failed.
    [PostgreSqlFact]
    public async Task TheIndexerLocksAPageBeforeItsJobSoAPageWriteNeverDeadlocks()
    {
        await using var scene = await Scene.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        await using var writer = new NpgsqlConnection(scene.Cs);
        await writer.OpenAsync(token);
        Task indexing;

        // The passages of a page being edited.
        var page = await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "Neo is a beagle.");
        await using (var edit = await writer.BeginTransactionAsync(token))
        {
            await LockOrderAssertions.ScalarAsync(writer, $"SELECT id FROM agent_memory_wiki_pages WHERE id='{page.Id}' FOR UPDATE");
            indexing = await LockOrderAssertions.StartBlockedAsync(scene.Cs, writer.ProcessID, () => IndexPassagesAsync(scene.Services.Store));
            await LockOrderAssertions.ScalarAsync(writer, $"UPDATE agent_memory_wiki_pages SET markdown='Neo is a corgi.' WHERE id='{page.Id}'");
            await edit.CommitAsync(token);
        }
        await indexing.WaitAsync(TimeSpan.FromSeconds(30), token);
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal(["Neo is a corgi."], await Rows(scene.Cs, "SELECT content FROM memory_wiki_passages WHERE embedding IS NOT NULL"));

        // The vectors of a page being deleted.
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "Neo is a poodle.");
        await using (var deletion = await writer.BeginTransactionAsync(token))
        {
            scene.Services.Embedding.Before = () =>
                LockOrderAssertions.ScalarAsync(writer, $"SELECT id FROM agent_memory_wiki_pages WHERE id='{page.Id}' FOR UPDATE");
            indexing = await LockOrderAssertions.StartBlockedAsync(scene.Cs, writer.ProcessID, () => IndexPassagesAsync(scene.Services.Store));
            await LockOrderAssertions.ScalarAsync(writer, $"DELETE FROM agent_memory_wiki_pages WHERE id='{page.Id}'");
            await deletion.CommitAsync(token);
        }
        await indexing.WaitAsync(TimeSpan.FromSeconds(30), token);
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM memory_wiki_passage_jobs"));
    }

    [PostgreSqlFact]
    public async Task AChangedTaskFormatRebuildsEveryVectorWithoutMixingProfiles()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "Neo is a beagle born on 2019-04-02.");
        await IndexPassagesAsync(scene.Services.Store);
        var old = await Scalar<byte[]>(scene.Cs, "SELECT embedding_fingerprint FROM memory_wiki_passages");
        Assert.Equal(old, EmbeddingIndexProfile.Fingerprint((await scene.Services.Registry.GetDefaultEmbeddingAsync(scene.Owner, CancellationToken.None))!));
        await Execute(scene.Cs, """
            UPDATE providers SET configuration = configuration || '{"embeddingDocumentFormat":"passage: {text}","embeddingQueryFormat":"query: {text}"}'
            WHERE id=@id
            """, ("id", scene.Providers.Embedding));
        var changed = (await scene.Services.Registry.GetDefaultEmbeddingAsync(scene.Owner, CancellationToken.None))!;
        // Search with the new profile ignores the old vectors (lexical matches still come back, unscored).
        var query = await scene.Services.Store.EmbedQueryAsync(scene.Owner, "beagle", CancellationToken.None);
        Assert.Equal("query: beagle", scene.Services.Embedding.Inputs[^1]);
        var before = await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["beagle"], query,
            new(false, null, false, false), 20, CancellationToken.None);
        Assert.Null(Assert.Single(before.Candidates).Cosine);
        Assert.Empty(before.VectorBackground);
        // The backfill sweep sees the new profile and re-queues the page; the rebuild uses the new document format.
        await scene.Services.Store.EnqueueBackfillAsync(CancellationToken.None);
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal("passage: Page: Pets\nNeo is a beagle born on 2019-04-02.", scene.Services.Embedding.Inputs[^1]);
        Assert.Equal(EmbeddingIndexProfile.Fingerprint(changed), await Scalar<byte[]>(scene.Cs, "SELECT embedding_fingerprint FROM memory_wiki_passages"));
        var after = await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["beagle"], query,
            new(false, null, false, false), 20, CancellationToken.None);
        Assert.NotNull(Assert.Single(after.Candidates).Cosine);
    }

    [PostgreSqlFact]
    public async Task PastConversationsExcludeTheCurrentOneOtherPeoplesSubagentsHiddenSuppressedAndPendingRows()
    {
        await using var scene = await Scene.CreateAsync();
        var provider = (await scene.Services.Registry.GetDefaultEmbeddingAsync(scene.Owner, CancellationToken.None))!;
        var eligible = await scene.ConversationAsync("Trip planning");
        var multiUser = await scene.ConversationAsync("Shared channel");
        var child = await scene.ConversationAsync("Delegated");
        var hiddenConversation = await scene.ConversationAsync("Rewound");
        const string text = "We booked the Lisbon apartment near Alfama for the September trip.";
        var kept = await TranscriptAsync(scene, provider, eligible, text + " Kept.");
        await TranscriptAsync(scene, provider, scene.Conversation, text + " Current.");
        await TranscriptAsync(scene, provider, multiUser, text + " Other people.");
        await TranscriptAsync(scene, provider, child, text + " Child.");
        var heartbeat = await scene.ConversationAsync("Heartbeat");
        await TranscriptAsync(scene, provider, heartbeat, text + " A beat.");
        await Execute(scene.Cs, """
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, isolated, next_run_at, kind)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'Look around.', 3600, 600, TRUE, clock_timestamp(), 'heartbeat')
            """, ("owner", scene.Owner), ("agent", scene.Agent), ("conversation", heartbeat));
        var hidden = await TranscriptAsync(scene, provider, hiddenConversation, text + " Hidden.");
        var suppressed = await TranscriptAsync(scene, provider, eligible, text + " Suppressed.");
        var pending = await TranscriptAsync(scene, provider, eligible, text + " Pending.");
        var snapshotted = await TranscriptAsync(scene, provider, eligible, text + " Multi-user run.", multiUserRun: true);
        var account = await Scalar<Guid>(scene.Cs, "INSERT INTO channel_accounts (id, name, type, configuration, enabled, authentication_state) VALUES (gen_random_uuid(), 'Cloak', 'test', '{}', TRUE, 'not_required') RETURNING id");
        var parent = await scene.ClaimAsync("Delegate the research, please.", scene.Conversation);
        var childRun = await Scalar<Guid>(scene.Cs, "SELECT run_id FROM messages WHERE conversation_id=@child", ("child", child));
        await Execute(scene.Cs, """
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name, conversation_kind,
                native_conversation_id, routing_mode, channel_mode, enabled, multi_user)
            VALUES (gen_random_uuid(), @owner, @account, @agent, @conversation, 'Shared', 'group', 'shared', 'single', 'text', TRUE, TRUE);
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                provider_turn_id, provider_tool_name, provider_arguments_json, command, status)
            VALUES (@tool, @owner, @agent, @current, @parent, 1, 1, 'delegate', gen_random_uuid(), 'subagent_create', '{}', 'subagent_create', 'pending');
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@child_run,@owner,@current,@current,@child,'task-1','Child',@tool);
            INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id, child_conversation_id,
                member_id)
            VALUES (@child_run, @owner, @current, @parent, @scope, @child, @child_run);
            UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=(SELECT run_id FROM messages WHERE id=@hidden);
            INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id) VALUES (@owner, @agent, @suppressed, @suppressed);
            INSERT INTO memory_index_jobs (source_message_id) VALUES (@pending);
            """, ("owner", scene.Owner), ("account", account), ("agent", scene.Agent), ("conversation", multiUser), ("current", scene.Conversation),
            ("child", child), ("hidden", hidden), ("suppressed", suppressed), ("pending", pending), ("tool", Guid.NewGuid()),
            ("parent", parent.Claim.Id), ("scope", parent.Scope), ("child_run", childRun));
        var query = await scene.Services.Store.EmbedQueryAsync(scene.Owner, "Lisbon apartment Alfama", CancellationToken.None);
        var found = await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["lisbon", "apartment", "alfama"], query,
            new(true, scene.Conversation, false, false), 20, CancellationToken.None);
        var transcripts = found.Candidates.Where(candidate => !candidate.Wiki).ToArray();
        Assert.Equal(text + " Kept.", Assert.Single(transcripts).Content);
        Assert.Equal(kept, await Scalar<Guid>(scene.Cs, "SELECT source_message_id FROM agent_memories WHERE memory_id=@id", ("id", transcripts[0].SourceId)));
        Assert.NotEqual(Guid.Empty, snapshotted);
        // Off: no transcript at all.
        var wikiOnly = await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["lisbon"], query,
            new(false, scene.Conversation, false, false), 20, CancellationToken.None);
        Assert.Empty(wikiOnly.Candidates);
    }

    // A branch has what it copied in its context, so its past conversations leave the originals of that out, not what the
    // original chat went on with. A copy never becomes a memory source, also not in the sweep after a restart.
    [PostgreSqlFact]
    public async Task ABranchRecallsWhatItsOriginalWentOnWithAndIndexesNoCopy()
    {
        await using var scene = await Scene.CreateAsync();
        var provider = (await scene.Services.Registry.GetDefaultEmbeddingAsync(scene.Owner, CancellationToken.None))!;
        const string text = "We looked at a Lisbon apartment in Alfama.";
        var original = await scene.ConversationAsync("Flats");
        var copied = await TranscriptAsync(scene, provider, original, text);
        var configuration = PostgresTestSupport.Configuration(scene.Cs, "unused", "unused");
        // At a message after it, so the branch has the first message.
        var later = await TranscriptAsync(scene, provider, original, text + " Later.");
        var branch = (await new ConversationBranchService(configuration).BranchAsync(scene.Owner, original, later, null, CancellationToken.None)).ConversationId!.Value;
        Assert.Equal(copied, await Scalar<Guid>(scene.Cs, "SELECT copied_from_id FROM messages WHERE conversation_id=@branch", ("branch", branch)));

        var query = await scene.Services.Store.EmbedQueryAsync(scene.Owner, "Lisbon apartment Alfama", CancellationToken.None);
        async Task<string[]> RecalledAsync(Guid conversation) => [.. (await new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent,
            ["lisbon", "apartment", "alfama"], query, new(true, conversation, false, false), 20, CancellationToken.None))
            .Candidates.Select(candidate => candidate.Content).Order(StringComparer.Ordinal)];
        Assert.Equal([text + " Later."], await RecalledAsync(branch));
        Assert.Equal([text, text + " Later."], await RecalledAsync(scene.Conversation));

        await DatabaseInitializer.MigrateAsync(configuration, CancellationToken.None);
        await scene.Services.Store.EnqueueBackfillAsync(CancellationToken.None);
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM memory_index_jobs job JOIN messages m ON m.id=job.source_message_id WHERE m.conversation_id=@branch", ("branch", branch)));
        Assert.Equal([later, copied], (await scene.Services.Store.SearchLexicalAsync(scene.Owner, scene.Agent, "Lisbon apartment", 20, CancellationToken.None))
            .Select(source => source.SuppressionId));
    }

    private static async Task<Guid> TranscriptAsync(Scene scene, ProviderConfig provider, Guid conversation, string text, bool multiUserRun = false)
    {
        var run = Guid.NewGuid();
        var message = Guid.NewGuid();
        await Execute(scene.Cs, """
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at, multi_user_channel)
            VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), @multi);
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (@message, @owner, @conversation, @run, 0, 'user', @text);
            DELETE FROM memory_index_jobs WHERE source_message_id=@message;
            INSERT INTO agent_memories (memory_id, owner_user_id, agent_id, conversation_id, source_message_id, role, content, content_hash,
                embedding, embedding_provider, embedding_model, embedding_dimensions, index_version, created_at, embedding_provider_fingerprint)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, @message, 'user', @text, sha256(convert_to(@text, 'UTF8')),
                @embedding::public.vector, @provider, @model, @dimensions, @version, (SELECT created_at FROM messages WHERE id=@message), @fingerprint);
            """, ("run", run), ("owner", scene.Owner), ("conversation", conversation), ("multi", multiUserRun), ("message", message), ("text", text),
            ("agent", scene.Agent), ("embedding", MemoryStore.ToVectorLiteral(Embedding.Vector(EmbeddingTaskFormats.Document(provider, null, text)))),
            ("provider", provider.Id.ToString("D")), ("model", provider.Model), ("dimensions", Dimensions), ("version", AttachmentIndexProjection.Version),
            ("fingerprint", EmbeddingIndexProfile.Fingerprint(provider)));
        return message;
    }

    [PostgreSqlFact]
    public async Task EligibilityFollowsTheAgentTheBindingAndRunOrigin()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02.");
        await IndexPassagesAsync(scene.Services.Store);
        const string question = "When was Neo the beagle born?";
        // Web conversation, agent on, summarize off: the strict note, the passage under its section.
        Assert.Equal("[Harness active memory]\nPets › Neo: Neo the beagle was born on 2019-04-02.\n[/Harness active memory]",
            await scene.DeliverAsync(question));
        // Agent off: nothing, and nothing recorded.
        await Execute(scene.Cs, "UPDATE agents SET active_memory=FALSE WHERE id=@agent", ("agent", scene.Agent));
        var before = await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes");
        Assert.Null(await scene.DeliverAsync(question + " Again?"));
        Assert.Equal(before, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes"));
        // A binding overrides the agent: on for its conversation even with the agent off, unless it is multi-user or lacks memory_search.
        var bound = await scene.ConversationAsync("Cloak channel");
        var account = await Scalar<Guid>(scene.Cs, "INSERT INTO channel_accounts (id, name, type, configuration, enabled, authentication_state) VALUES (gen_random_uuid(), 'Cloak', 'test', '{}', TRUE, 'not_required') RETURNING id");
        var binding = await Scalar<Guid>(scene.Cs, """
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name, conversation_kind,
                native_conversation_id, routing_mode, channel_mode, enabled, active_memory)
            VALUES (gen_random_uuid(), @owner, @account, @agent, @conversation, 'Bound', 'group', 'bound', 'single', 'text', TRUE, TRUE)
            RETURNING id
            """, ("owner", scene.Owner), ("account", account), ("agent", scene.Agent), ("conversation", bound));
        Assert.NotNull(await scene.DeliverAsync("Remind me when Neo the beagle was born", bound));
        await Execute(scene.Cs, "UPDATE channel_bindings SET active_memory=FALSE, multi_user=TRUE WHERE id=@id", ("id", binding));
        Assert.Null(await scene.DeliverAsync("What is the birthday of Neo the beagle", bound));
        // A multi-user binding that allows memory lookups may turn it on (owner decision 2026-11-10, MultiUserMemoryLookups):
        // its runs' claim sets keep memory_search, so they get notes; without the opt-in the database refuses the setting.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Execute(scene.Cs,
            "UPDATE channel_bindings SET active_memory=TRUE WHERE id=@id", ("id", binding)));
        Assert.Equal("channel_bindings_active_memory_check", refused.ConstraintName);
        await Execute(scene.Cs, "UPDATE channel_bindings SET allow_memory_lookups=TRUE, active_memory=TRUE WHERE id=@id", ("id", binding));
        // A fact this conversation was not given a note about yet (a repeated source is not noted again).
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "cats", "Cats", "## Mochi\nMochi the cat eats salmon twice a day.");
        await IndexPassagesAsync(scene.Services.Store);
        Assert.NotNull(await scene.DeliverAsync("What does Mochi the cat eat?", bound));
        // A run claimed while lookups were blocked gets none, even after they are allowed.
        await Execute(scene.Cs, "UPDATE channel_bindings SET allow_memory_lookups=FALSE, active_memory=FALSE WHERE id=@id", ("id", binding));
        var (blockedClaim, blockedScope, blockedAnchor) = await scene.ClaimAsync("Neo the beagle's birthday, again?", bound);
        Assert.Contains(MemoryTools.SearchName, blockedClaim.DisabledTools);
        await Execute(scene.Cs, "UPDATE channel_bindings SET allow_memory_lookups=TRUE, active_memory=TRUE WHERE id=@id", ("id", binding));
        Assert.Null(await scene.Services.ActiveMemory.DeliverAsync(
            new(blockedClaim, blockedScope, blockedAnchor, 0, "Neo the beagle's birthday, again?", []), CancellationToken.None));
        await Execute(scene.Cs, "UPDATE channel_bindings SET allow_memory_lookups=FALSE, active_memory=FALSE WHERE id=@id", ("id", binding));
        // A run that is a subagent's, a wake's or a cron job's never gets one.
        await Execute(scene.Cs, "UPDATE agents SET active_memory=TRUE WHERE id=@agent", ("agent", scene.Agent));
        var (claim, scope, anchor) = await scene.ClaimAsync("When is the beagle Neo's birthday?");
        foreach (var background in new[] { claim with { CronConversation = true }, claim with { ParentConversationId = Guid.NewGuid() },
                     claim with { DisabledToolSet = ChannelToolSwitches.Set([MemoryTools.SearchName]) } })
            Assert.Null(await scene.Services.ActiveMemory.DeliverAsync(new(background, scope, anchor, 0, "When is the beagle Neo's birthday?", []), CancellationToken.None));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes WHERE anchor_message_id=@anchor", ("anchor", anchor)));
        await Execute(scene.Cs, "UPDATE runs SET request_id='wake:test' WHERE id=@run", ("run", claim.Id));
        Assert.Null(await scene.Services.ActiveMemory.DeliverAsync(new(claim, scope, anchor, 0, "When is the beagle Neo's birthday?", []), CancellationToken.None));
        // Trivial messages are not searched.
        Assert.Null(await scene.DeliverAsync("ok thanks"));
        Assert.Equal(ActiveMemoryOutcomes.Trivial, await scene.OutcomeAsync());
    }

    [PostgreSqlFact]
    public async Task ANoteIsRecordedOnceAndLivesExactlyAsLongAsItsMessageRendersVerbatim()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Mochi\nMochi the cat eats salmon twice a day.");
        await IndexPassagesAsync(scene.Services.Store);
        var (claim, scope, anchor) = await scene.ClaimAsync("What does Mochi the cat eat?");
        var note = await scene.Services.ActiveMemory.DeliverAsync(new(claim, scope, anchor, 0, "What does Mochi the cat eat?", []), CancellationToken.None);
        Assert.NotNull(note);
        // Replayed, not re-decided: a changed Wiki does not change what this message carries.
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Mochi\nMochi the cat now eats chicken.");
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal(note, await scene.Services.ActiveMemory.DeliverAsync(new(claim, scope, anchor, 0, "What does Mochi the cat eat?", []), CancellationToken.None));
        // Loaded with every frame of any window, before its message only.
        await using (var connection = new NpgsqlConnection(scene.Cs))
        {
            await connection.OpenAsync();
            var frame = Assert.Single(await RuntimeStatusFrames.LoadAsync(connection, null, scope, "any-window", CancellationToken.None));
            Assert.Equal((anchor, RuntimeFrameKind.ActiveMemory, note), (frame.AnchorMessageId, frame.Kind, frame.Content));
        }
        // Never message content: neither the transcript nor its memory index holds it.
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM messages WHERE content LIKE '%[Harness active memory]%'"));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM agent_memories WHERE content LIKE '%[Harness active memory]%'"));
        // An append keeps it; an edit of the text retires it; deleting the message deletes it.
        await Execute(scene.Cs, "UPDATE messages SET content=content || '\n\n[User steering follow-up]\nand Neo?' WHERE id=@id", ("id", anchor));
        Assert.Equal(1L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes WHERE anchor_message_id=@id", ("id", anchor)));
        await Execute(scene.Cs, "UPDATE messages SET content='What does Neo eat?' WHERE id=@id", ("id", anchor));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes WHERE anchor_message_id=@id", ("id", anchor)));
        var second = await scene.ClaimAsync("Does Mochi the cat eat salmon?");
        Assert.NotNull(await scene.Services.ActiveMemory.DeliverAsync(new(second.Claim, second.Scope, second.Input, 0, "Does Mochi the cat eat chicken?", []), CancellationToken.None));
        // Hidden (rewound) runs render nothing: their messages are not loaded.
        await Execute(scene.Cs, "UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run", ("run", second.Claim.Id));
        await Execute(scene.Cs, "DELETE FROM messages WHERE id=@id", ("id", second.Input));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes WHERE anchor_message_id=@id", ("id", second.Input)));
        // A run without execution authority records nothing.
        var third = await scene.ClaimAsync("What does Mochi the cat eat now?");
        await Execute(scene.Cs, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run", ("run", third.Claim.Id));
        Assert.Null(await scene.Services.ActiveMemory.DeliverAsync(new(third.Claim, third.Scope, third.Input, 0, "What does Mochi the cat eat now?", []), CancellationToken.None));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes WHERE anchor_message_id=@id", ("id", third.Input)));
    }

    // "Try a message": the same query, retrieval, gate and summary as a live message, without a run and without a record.
    [PostgreSqlFact]
    public async Task APreviewDecidesAsALiveMessageWouldAndRecordsNothing()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02 in Lyon.");
        await IndexPassagesAsync(scene.Services.Store);
        var activeMemory = scene.Services.ActiveMemory;
        Task<ActiveMemoryService.Preview> PreviewAsync(string message, bool summarize = false) =>
            activeMemory.PreviewAsync(scene.Owner, scene.Agent, message, summarize, pastConversations: false, CancellationToken.None);

        // Without a summary: the note a live message gets, with the match that passed and its numbers.
        var strict = await PreviewAsync("When was Neo the beagle born?");
        Assert.Equal((ActiveMemoryOutcomes.Injected, "strict", "passed"), (strict.Outcome, strict.Mode, strict.Reason));
        Assert.Equal(ActiveMemoryService.Block(strict.Note!), await scene.DeliverAsync("When was Neo the beagle born?"));
        var match = Assert.Single(strict.Candidates, candidate => candidate.Passed);
        Assert.Equal(("Pets › Neo", true, true), (match.Source, match.Wiki, match.SharesWord));
        Assert.Equal(strict.TopScore, match.Score);
        Assert.NotNull(strict.Thresholds);

        // With a summary: the model's note, NONE, and a rejected note's fallback to the single best match.
        scene.Services.Summarizer.Reply = (_, _) => Task.FromResult("Neo the beagle was born on 2019-04-02 in Lyon.");
        var summarized = await PreviewAsync("When was Neo the beagle born?", summarize: true);
        Assert.Equal((ActiveMemoryOutcomes.Injected, "Neo the beagle was born on 2019-04-02 in Lyon.", null),
            (summarized.Outcome, summarized.Note, summarized.Stage));
        scene.Services.Summarizer.Reply = (_, _) => Task.FromResult("NONE");
        Assert.Equal(ActiveMemoryOutcomes.ModelNone, (await PreviewAsync("When was Neo the beagle born?", summarize: true)).Outcome);
        scene.Services.Summarizer.Reply = (_, _) => Task.FromResult("Hello! Neo is allergic to chicken and loves swimming.");
        var fallback = await PreviewAsync("When was Neo the beagle born?", summarize: true);
        Assert.Equal((ActiveMemoryOutcomes.Injected, "summary_rejected", "Pets › Neo: Neo the beagle was born on 2019-04-02 in Lyon."),
            (fallback.Outcome, fallback.Stage, fallback.Note));

        // Nothing relevant, a trivial message, an unavailable embedding provider and missing thresholds each say so.
        var gated = await PreviewAsync("How do I configure the Kubernetes ingress controller?");
        Assert.Contains(gated.Outcome, new[] { ActiveMemoryOutcomes.Gated, ActiveMemoryOutcomes.NoCandidates });
        Assert.Null(gated.Note);
        Assert.Equal(ActiveMemoryOutcomes.Trivial, (await PreviewAsync("ok thanks")).Outcome);
        scene.Services.Embedding.Failure = new HttpRequestException("down");
        var unavailable = await PreviewAsync("Which city was Neo the beagle born in?");
        Assert.Equal((ActiveMemoryOutcomes.Unavailable, "embedding"), (unavailable.Outcome, unavailable.Stage));
        // A failure the live path does not classify still degrades there (the message gets no note, outcome
        // "unavailable"); the preview reports that same outcome instead of failing the request.
        scene.Services.Embedding.Failure = new InvalidOperationException("unclassified provider failure");
        Assert.Null(await scene.DeliverAsync("What breed is Neo the beagle?"));
        Assert.Equal(ActiveMemoryOutcomes.Unavailable, await scene.OutcomeAsync());
        var degraded = await PreviewAsync("What breed is Neo the beagle?");
        Assert.Equal((ActiveMemoryOutcomes.Unavailable, "error", null), (degraded.Outcome, degraded.Stage, degraded.Note));
        scene.Services.Embedding.Failure = null;
        await Execute(scene.Cs, "DELETE FROM active_memory_thresholds WHERE agent_id=@agent", ("agent", scene.Agent));
        Assert.Equal(ActiveMemoryOutcomes.Uncalibrated, (await PreviewAsync("When was Neo the beagle born?")).Outcome);

        // Only the two live deliveries above left a record: no preview did.
        Assert.Equal(2L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_notes"));
    }

    [PostgreSqlFact]
    public async Task RepetitionGuardsSkipWhatTheConversationSaysAndTheSameMemoryTwiceInARow()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02.");
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Null(await scene.DeliverAsync("When was Neo the beagle born?", scene.Conversation, recent: ["Neo the beagle was born on 2019-04-02, you told me."]));
        Assert.Equal(ActiveMemoryOutcomes.Repeated, await scene.OutcomeAsync());
        Assert.NotNull(await scene.DeliverAsync("Tell me about Neo the beagle's birth", scene.Conversation));
        Assert.Null(await scene.DeliverAsync("And when was the beagle Neo born again?", scene.Conversation));
        Assert.Equal(ActiveMemoryOutcomes.Repeated, await scene.OutcomeAsync());

        // An edited and resent message hides the first one with its note, and a cleared context drops it: the memory is new to the model.
        var edited = await scene.ConversationAsync("Edited");
        Assert.NotNull(await scene.DeliverAsync("When was Neo the beagle born?", edited));
        await Execute(scene.Cs, "UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE conversation_id=@id", ("id", edited));
        Assert.NotNull(await scene.DeliverAsync("When was Neo the beagle born, in which year?", edited));
        await Execute(scene.Cs, "UPDATE execution_scopes SET context_reset_at=clock_timestamp() WHERE conversation_id=@id", ("id", edited));
        Assert.NotNull(await scene.DeliverAsync("Which year was Neo the beagle born?", edited));
    }

    // The report promises the worker's own schedule (ActiveMemoryCalibrationWorker.DueAgentsAsync).
    [PostgreSqlFact]
    public async Task TheNextCalibrationIsWhenTheWorkerRunsIt()
    {
        await using var scene = await Scene.CreateAsync();
        var configuration = PostgresTestSupport.Configuration(scene.Cs, "unused", "unused");
        async Task<DateTime?> NextAsync() => (await ActiveMemoryEndpoints.ReadAsync(configuration, scene.Services.Registry, scene.Owner, scene.Agent,
            TestContext.Current.CancellationToken))!.NextCalibrationAt;

        // A failed run ("Calibrate now" without a provider) after a completed one does not bring the weekly run forward.
        await Execute(scene.Cs, """
            INSERT INTO active_memory_calibrations (id, owner_user_id, agent_id, profile_key, status, started_at) VALUES
                (gen_random_uuid(), @owner, @agent, @profile, 'unchanged', now() - interval '2 days'),
                (gen_random_uuid(), @owner, @agent, 'none', 'failed', now() - interval '1 hour')
            """, ("owner", scene.Owner), ("agent", scene.Agent),
            ("profile", (await ActiveMemoryEndpoints.CurrentProfileAsync(scene.Services.Registry, scene.Owner, CancellationToken.None))!));
        Assert.InRange((await NextAsync())!.Value, DateTime.UtcNow.AddDays(4.9), DateTime.UtcNow.AddDays(5.1));
        // Another reranker has no calibration yet: it is due now, and the old one keeps its date for when it comes back.
        await Execute(scene.Cs, "UPDATE providers SET model='another-reranker' WHERE id=@id", ("id", scene.Providers.Reranker));
        Assert.InRange((await NextAsync())!.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        await Execute(scene.Cs, "UPDATE providers SET model='test-reranker' WHERE id=@id", ("id", scene.Providers.Reranker));
        Assert.InRange((await NextAsync())!.Value, DateTime.UtcNow.AddDays(4.9), DateTime.UtcNow.AddDays(5.1));

        // Only a voice device has it on: calibration keeps running for it.
        await Execute(scene.Cs, "UPDATE agents SET active_memory=FALSE WHERE id=@agent", ("agent", scene.Agent));
        Assert.Null(await NextAsync());
        await Execute(scene.Cs, """
            INSERT INTO esphome_voice_devices (id, owner_user_id, name, host, port, agent_id, conversation_id,
                enabled, disabled_tools, active_memory, active_memory_summarize, stop_phrases, encryption_key, revision)
            VALUES (gen_random_uuid(), @owner, 'Kitchen', '192.0.2.10', 6053, @agent, @conversation,
                TRUE, '{}', TRUE, 'agent', '{stop}', decode('00','hex'), gen_random_uuid());
            """, ("owner", scene.Owner), ("agent", scene.Agent), ("conversation", scene.Conversation));
        Assert.NotNull(await NextAsync());
    }

    [PostgreSqlFact]
    public async Task SummariesAreValidatedAndEveryFailureFallsBackToTheStrictPickWithoutPausingAnything()
    {
        var probe = new ProviderOutageTests.ScriptedProbe();
        await using var tracker = new ProviderOutageTracker(probe, new ProviderOutageTests.RecordingOutageStore(),
            NullLogger<ProviderOutageTracker>.Instance);
        await using var scene = await Scene.CreateAsync(outages: tracker);
        await Execute(scene.Cs, "UPDATE agents SET active_memory_summarize=TRUE WHERE id=@agent", ("agent", scene.Agent));
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02 in Lyon.");
        await IndexPassagesAsync(scene.Services.Store);
        var summarizer = scene.Services.Summarizer;

        summarizer.Reply = (_, _) => Task.FromResult("Neo the beagle was born on 2019-04-02 in Lyon.");
        Assert.Equal(ActiveMemoryService.Block("Neo the beagle was born on 2019-04-02 in Lyon."), await scene.DeliverAsync("When was Neo the beagle born?"));
        var (messages, maxTokens, thinking) = Assert.Single(summarizer.Calls);
        Assert.Equal(ActiveMemoryService.SummaryInstructions, messages[0].Content);
        Assert.Contains("Neo the beagle was born on 2019-04-02 in Lyon.", messages[1].Content, StringComparison.Ordinal);
        Assert.Equal((ActiveMemoryService.SummarizerCompletionTokens, false), (maxTokens, thinking));

        summarizer.Reply = (_, _) => Task.FromResult("NONE");
        Assert.Null(await scene.DeliverAsync("Where was Neo the beagle born?"));
        Assert.Equal(ActiveMemoryOutcomes.ModelNone, await scene.OutcomeAsync());

        // Invented or chatty text is rejected; the strict pick (the passage itself) stands in when it passes.
        summarizer.Reply = (_, _) => Task.FromResult("Hello! Neo is allergic to chicken and loves swimming.");
        Assert.Equal(ActiveMemoryService.Block("Pets › Neo: Neo the beagle was born on 2019-04-02 in Lyon."),
            await scene.DeliverAsync("Remind me of the beagle Neo's birth date"));
        // A slow summarizer runs out of its time budget; an unreachable one is not reported as an outage.
        summarizer.Reply = async (_, token) => { await Task.Delay(TimeSpan.FromSeconds(30), token); return "late"; };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotNull(await scene.DeliverAsync("When exactly was Neo the beagle born in Lyon?"));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, ActiveMemoryService.TextBudget + TimeSpan.FromSeconds(5));
        summarizer.Reply = (_, _) => throw new HttpRequestException("refused", new System.Net.Sockets.SocketException(111));
        Assert.NotNull(await scene.DeliverAsync("Which city was Neo the beagle born in?"));
        Assert.Empty(tracker.Current());
        // The embedding provider failing makes the input go without a note, and the run goes on.
        scene.Services.Embedding.Failure = new HttpRequestException("down");
        Assert.Null(await scene.DeliverAsync("What breed is Neo the dog?"));
        Assert.Equal(ActiveMemoryOutcomes.Unavailable, await scene.OutcomeAsync());
        Assert.Empty(tracker.Current());
    }

    // R12: embedding, search, rerank and summary share one deadline (3 s in text), so a slow embedding leaves the summary
    // only what is left; before, each stage had its own budget and the two together took about 4.8 s.
    [PostgreSqlFact]
    public async Task TheStagesShareOneDeadlineSoTheFirstRequestWaitsAtMostTheBudget()
    {
        await using var scene = await Scene.CreateAsync();
        await Execute(scene.Cs, "UPDATE agents SET active_memory_summarize=TRUE WHERE id=@agent", ("agent", scene.Agent));
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02 in Lyon.");
        await IndexPassagesAsync(scene.Services.Store);
        scene.Services.Embedding.Delay = TimeSpan.FromMilliseconds(1_800);
        var summaryBudget = TimeSpan.Zero;
        scene.Services.Summarizer.Reply = async (_, token) =>
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            try { await Task.Delay(TimeSpan.FromSeconds(30), token); }
            finally { summaryBudget = waited.Elapsed; }
            return "late";
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // The strict no-model pick stands in for the summary that ran out of time.
        Assert.Equal(ActiveMemoryService.Block("Pets › Neo: Neo the beagle was born on 2019-04-02 in Lyon."),
            await scene.DeliverAsync("When was Neo the beagle born in Lyon?"));
        Assert.InRange(watch.Elapsed, ActiveMemoryService.TextBudget, ActiveMemoryService.TextBudget + TimeSpan.FromSeconds(1));
        // The summary gets what the 1.8 s embedding left of the 3 s budget (at most 1.2 s), plus scheduling slack: a loaded
        // full suite overran a 50 ms margin. Separate per-stage budgets, the regression guarded here, would give it far more.
        Assert.InRange(summaryBudget, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1_700));

        // A budget spent entirely on the embedding is an unavailable embedding: no note, the run goes on.
        scene.Services.Embedding.Delay = TimeSpan.FromSeconds(30);
        watch.Restart();
        Assert.Null(await scene.DeliverAsync("Where was Neo the beagle born?"));
        Assert.InRange(watch.Elapsed, ActiveMemoryService.EmbeddingBudget, ActiveMemoryService.EmbeddingBudget + TimeSpan.FromSeconds(1));
        Assert.Equal(ActiveMemoryOutcomes.Unavailable, await scene.OutcomeAsync());
        Assert.Equal("embedding", await Scalar<string>(scene.Cs, "SELECT scores->>'stage' FROM active_memory_notes ORDER BY created_at DESC LIMIT 1"));
    }

    // R10: English full text drops stop words at both ends, so a query of only stop words (a person named Will or May)
    // matched nothing lexically; memory_search then matches its words as written.
    [PostgreSqlFact]
    public async Task MemorySearchMatchesAQueryOfOnlyStopWordsAsWritten()
    {
        await using var scene = await Scene.CreateAsync();
        var will = await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "people/will", "Will", "## Phone\nHis number is 555-0100.");
        var garden = await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "garden", "Garden", "## Roses\nThe roses need water every week.");
        await IndexPassagesAsync(scene.Services.Store);
        var recalled = Assert.Single(await MemoryRecallTestSupport.RecallAsync(scene.Cs, scene.Owner, scene.Agent, "Will?", 4, CancellationToken.None));
        Assert.Equal((will.Id, "Page: Will › Phone\nHis number is 555-0100."), (recalled.Id, recalled.Content));
        // A page whose passages are not built yet is matched whole, the same way.
        var may = await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "people/may", "May", "May lives in Lyon.");
        Assert.Equal(may.Id, Assert.Single(await MemoryRecallTestSupport.RecallAsync(scene.Cs, scene.Owner, scene.Agent, "may", 4, CancellationToken.None)).Id);
        // Any content word keeps English full text, with its stemming.
        Assert.Equal(garden.Id, Assert.Single(await MemoryRecallTestSupport.RecallAsync(scene.Cs, scene.Owner, scene.Agent, "rose watering", 4, CancellationToken.None)).Id);
        await Assert.ThrowsAsync<ArgumentException>(() => new MemoryRecallSearch(scene.Cs).SearchAsync(scene.Owner, scene.Agent, ["will"], null,
            new(true, null, false, false, LiteralWords: true), 20, CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task WikiRecallReturnsExactlyWhatTheVectorCarryingQueryReturned()
    {
        // WikiSql no longer carries vectors through its materialized
        // CTE. Its rows must equal the former query's, kept here as the oracle, field for field (scores bit for bit).
        await using var scene = await Scene.CreateAsync();
        string[] vocabulary = ["neo", "beagle", "birthday", "mochi", "cat", "salmon", "garden", "roses", "water", "will", "may",
            "lyon", "phone", "number", "week", "train", "ticket", "paris", "dentist", "monday"];
        var random = new Random(7);
        string Sentence() => string.Join(' ', Enumerable.Range(0, 12).Select(_ => vocabulary[random.Next(vocabulary.Length)])) + ".";
        var pages = new List<Guid>();
        for (var page = 0; page < 40; page++)
        {
            var markdown = string.Join("\n", Enumerable.Range(0, 3).Select(section =>
                $"## {vocabulary[random.Next(vocabulary.Length)]} {section}\n" + string.Join(' ', Enumerable.Range(0, 8).Select(_ => Sentence()))));
            pages.Add((await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, $"notes/{page}", $"Notes {vocabulary[page % vocabulary.Length]} {page}", markdown)).Id);
        }
        await IndexPassagesAsync(scene.Services.Store);
        // A suppressed page and a page edited after its passages were built are both left out.
        await Execute(scene.Cs, "INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id) VALUES (@owner, @agent, @page, @page)",
            ("owner", scene.Owner), ("agent", scene.Agent), ("page", pages[0]));
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "notes/1", "Notes edited", "## Neo\nNeo the beagle moved.");
        Assert.True(await Scalar<long>(scene.Cs, "SELECT count(*) FROM memory_wiki_passages WHERE embedding IS NOT NULL") >= 100);
        // Current passages without a vector, or with one from another embedding space, have no distance and rank only by words.
        await Execute(scene.Cs, """
            UPDATE memory_wiki_passages SET embedding=NULL, embedding_fingerprint=NULL, embedding_dimensions=NULL WHERE page_id=@unembedded;
            UPDATE memory_wiki_passages SET embedding_fingerprint=sha256(embedding_fingerprint) WHERE page_id=@foreign;
            """, ("unembedded", pages[2]), ("foreign", pages[3]));

        int compared = 0, withoutDistance = 0;
        foreach (var (query, literal) in new[] { ("neo beagle birthday", false), ("roses water garden", false), ("ticket", false),
                     ("will may", true), ("will", true), ("unmatched words zzz", false) })
        {
            var words = literal ? ActiveMemoryText.SearchWords(query).Words : ActiveMemoryText.ContentWords(query);
            var embedding = await scene.Services.Store.EmbedQueryAsync(scene.Owner, query, CancellationToken.None);
            foreach (var embedded in new[] { embedding, null })
            {
                var expected = await WikiRowsAsync(scene, WikiOracleSql(literal), words, embedded);
                var actual = await WikiRowsAsync(scene, MemoryRecallSearch.WikiSql(literal), words, embedded);
                Assert.Equal(expected, actual);
                compared += expected.Count;
                if (embedded is not null)
                    withoutDistance += expected.Count(row => row.StartsWith($"w:{pages[2]}:", StringComparison.Ordinal)
                        || row.StartsWith($"w:{pages[3]}:", StringComparison.Ordinal));
            }
        }
        Assert.True(compared > 100, $"Only {compared} rows were compared.");
        Assert.True(withoutDistance > 0, "No passage without a comparable vector was returned.");
    }

    private static async Task<List<string>> WikiRowsAsync(Scene scene, string sql, IReadOnlyList<string> words, MemoryStore.QueryEmbedding? embedding)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(scene.Cs, scene.Owner, CancellationToken.None);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", scene.Owner);
        command.Parameters.AddWithValue("agent", scene.Agent);
        command.Parameters.AddWithValue("tsquery", ActiveMemoryText.TsQuery(words));
        command.Parameters.AddWithValue("k", MemoryRecallSearch.ListSize);
        command.Parameters.AddWithValue("embedded", embedding is not null);
        command.Parameters.Add("embedding", NpgsqlDbType.Text).Value = embedding is null ? DBNull.Value : MemoryStore.ToVectorLiteral(embedding.Vector);
        command.Parameters.Add("fingerprint", NpgsqlDbType.Bytea).Value = (object?)embedding?.Fingerprint ?? DBNull.Value;
        command.Parameters.AddWithValue("dimensions", embedding?.Dimensions ?? 0);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(string.Join('|', reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetDateTime(5).Ticks, reader.IsDBNull(6) ? "null" : BitConverter.DoubleToInt64Bits(reader.GetDouble(6)).ToString(),
                reader.IsDBNull(7) ? "null" : reader.GetInt64(7), reader.IsDBNull(8) ? "null" : reader.GetInt64(8), reader.GetBoolean(9)));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    // The former MemoryRecallSearch.WikiSql (master 95ecf20d), which carried each passage's vector and tsvector.
    private static string WikiOracleSql(bool literal)
    {
        var configuration = literal ? "'simple'::regconfig" : "'english'::regconfig";
        return $"""
            WITH q AS (SELECT CASE WHEN @tsquery = '' THEN NULL ELSE to_tsquery({configuration}, @tsquery) END AS query),
            current_passages AS (
                SELECT p.page_id, p.ordinal, p.header, p.content,
                       {(literal ? "to_tsvector('simple'::regconfig, p.header || E'\\n' || p.content)" : "p.search_vector")} AS search_vector,
                       p.embedding, p.embedding_fingerprint,
                       p.embedding_dimensions, w.title, w.updated_at
                FROM memory_wiki_passages p
                JOIN agent_memory_wiki_pages w ON w.id = p.page_id AND w.revision = p.page_revision
                    AND w.owner_user_id = @owner AND w.agent_id = @agent
                WHERE p.owner_user_id = @owner AND p.agent_id = @agent
                  AND NOT EXISTS (SELECT 1 FROM agent_memory_recall_suppressions suppression
                      WHERE suppression.owner_user_id = @owner AND suppression.agent_id = @agent
                        AND suppression.memory_id = p.page_id)
            ), vec AS (
                SELECT page_id, ordinal, row_number() OVER (ORDER BY distance, page_id, ordinal) AS rank
                FROM (SELECT page_id, ordinal, embedding OPERATOR(public.<=>) @embedding::public.vector AS distance
                      FROM current_passages
                      WHERE @embedded AND embedding_fingerprint = @fingerprint AND embedding_dimensions = @dimensions
                      ORDER BY distance, page_id, ordinal LIMIT @k) nearest
            ), lex AS (
                SELECT page_id, ordinal, row_number() OVER (ORDER BY topic DESC, relevance DESC, page_id, ordinal) AS rank
                FROM (SELECT c.page_id, c.ordinal, to_tsvector({configuration}, c.header) @@ q.query AS topic,
                             ts_rank_cd(c.search_vector, q.query) AS relevance
                      FROM current_passages c CROSS JOIN q
                      WHERE q.query IS NOT NULL AND c.search_vector @@ q.query
                      ORDER BY topic DESC, relevance DESC, c.page_id, c.ordinal LIMIT @k) matched
            )
            SELECT 'w:' || c.page_id || ':' || c.ordinal, c.page_id, c.title, c.header, c.content, c.updated_at,
                   CASE WHEN @embedded AND c.embedding_fingerprint = @fingerprint AND c.embedding_dimensions = @dimensions
                       THEN 1 - (c.embedding OPERATOR(public.<=>) @embedding::public.vector) END,
                   vec.rank, lex.rank, COALESCE(c.search_vector @@ q.query, FALSE)
            FROM current_passages c CROSS JOIN q
            LEFT JOIN vec ON vec.page_id = c.page_id AND vec.ordinal = c.ordinal
            LEFT JOIN lex ON lex.page_id = c.page_id AND lex.ordinal = c.ordinal
            WHERE vec.rank IS NOT NULL OR lex.rank IS NOT NULL;
            """;
    }

    [PostgreSqlFact]
    public async Task AFailedRerankerFallsBackToTheEmbeddingOnlyThresholdsOrNothing()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02.");
        await IndexPassagesAsync(scene.Services.Store);
        scene.Services.Reranker.Failure = new HttpRequestException("reranker down");
        Assert.Null(await scene.DeliverAsync("When was Neo the beagle born?"));
        Assert.Equal(ActiveMemoryOutcomes.Unavailable, await scene.OutcomeAsync());
        await SetThresholdsAsync(scene.Services, scene.Cs, scene.Owner, scene.Agent, Permissive, reranked: false);
        Assert.NotNull(await scene.DeliverAsync("What is the birth date of Neo the beagle?"));
        // Without any thresholds for the profile nothing is injected (and no provider is called).
        await Execute(scene.Cs, "DELETE FROM active_memory_thresholds");
        var calls = scene.Services.Embedding.Calls;
        Assert.Null(await scene.DeliverAsync("When is the birthday of Neo the beagle?"));
        Assert.Equal(ActiveMemoryOutcomes.Uncalibrated, await scene.OutcomeAsync());
        Assert.Equal(calls, scene.Services.Embedding.Calls);
    }

    [PostgreSqlFact]
    public async Task WeeklyCalibrationNeedsEnoughSamplesKeepsAPinnedOverrideAndRecordsItsReport()
    {
        await using var scene = await Scene.CreateAsync();
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets",
            "## Neo\nNeo the beagle was born on 2019-04-02.\n## Mochi\nMochi the cat eats salmon.");
        await IndexPassagesAsync(scene.Services.Store);
        // Not TensorFold, so the gate reads no statistics and admits.
        var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(
            new TensorFoldServerStatsTests.Handler(_ => throw new InvalidOperationException("No statistics are read.")),
            NullLogger<TensorFoldServerStatsReader>.Instance, new TensorFoldServerStatsTests.ManualClock()), NullLogger<BackgroundProviderLoadGate>.Instance);
        var worker = new ActiveMemoryCalibrationWorker(PostgresTestSupport.Configuration(scene.Cs, "unused", "unused"), scene.Services.ActiveMemory,
            scene.Services.Registry, new ProviderAdapterCatalog([scene.Services.Embedding, scene.Services.Reranker, scene.Services.Summarizer]),
            gate, new DatabaseInitializationReadiness(), NullLogger<ActiveMemoryCalibrationWorker>.Instance);
        scene.Services.Summarizer.Reply = (messages, _) => Task.FromResult(
            messages[1].Content!.Contains("Neo", StringComparison.Ordinal) && messages[1].Content!.Split("Passage:")[1].Contains("Neo", StringComparison.Ordinal) ? "YES" : "NO");
        // Too few messages: nothing changes.
        for (var index = 0; index < 5; index++) await scene.DeliverAsync($"When was Neo the beagle born, question {index}?");
        var (embeddings, judgements) = (scene.Services.Embedding.Calls, scene.Services.Summarizer.Calls.Count);
        Assert.Equal("insufficient", await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None));
        Assert.Equal(1L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_thresholds"));
        // Five messages can never make the minimum of 40, so the run spends no provider call on them.
        Assert.Equal((embeddings, judgements), (scene.Services.Embedding.Calls, scene.Services.Summarizer.Calls.Count));
        // Enough: the pinned override stays, and the report still says what calibration found.
        for (var index = 0; index < 60; index++)
            await scene.DeliverAsync(index % 2 == 0 ? $"When was Neo the beagle born, take {index}?" : $"What does Mochi the cat eat, take {index}?");
        Assert.Equal("unchanged", await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None));
        Assert.Equal(1L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_thresholds"));
        Assert.Equal("override_pinned", await Scalar<string>(scene.Cs, "SELECT report->>'reason' FROM active_memory_calibrations WHERE status='unchanged'"));
        Assert.True(await Scalar<int>(scene.Cs, "SELECT (report->>'judged')::integer FROM active_memory_calibrations WHERE status='unchanged'") > 0);
        // Calibration stores numbers only.
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_calibrations WHERE report::text LIKE '%beagle%'"));
        // Unpinned (a reset), a run applies its fit as a new version, which revert can undo.
        await Execute(scene.Cs, "UPDATE active_memory_thresholds SET pinned=FALSE");
        var outcome = await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None);
        Assert.Contains(outcome, new[] { "applied", "unchanged" });
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_calibrations WHERE status='running'"));

        // A message the reranker fails on has cosine scores, so it is no sample of the reranker profile. The agent has messages
        // enough, so the run failed (again in a day) and did not find too few (again in a week).
        Task<string> LastAsync() => Scalar<string>(scene.Cs,
            "SELECT status || ' ' || (report->>'reason') || ' ' || (report->>'sampleSize') FROM active_memory_calibrations ORDER BY started_at DESC LIMIT 1");
        scene.Services.Reranker.Failure = new HttpRequestException("reranker down");
        var reranks = scene.Services.Reranker.Calls;
        Assert.Equal("failed", await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None));
        Assert.Equal("failed search_unavailable 0", await LastAsync());
        // Each skipped message counts against the minimum: of 65 messages, retrieval stops once fewer than 40 remain, so
        // exactly 65 - 40 + 1 are tried (the 26th still could have made 40 with all the rest).
        Assert.Equal(reranks + 65 - ActiveMemoryCalibration.MinimumMessages + 1, scene.Services.Reranker.Calls);
        scene.Services.Reranker.Failure = null;
        // So it is with a judge that never says yes or no; it is not asked about all the messages.
        scene.Services.Summarizer.Reply = (_, _) => Task.FromResult("Perhaps.");
        Assert.Equal("failed", await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None));
        Assert.Equal($"failed no_verdicts {ActiveMemoryCalibrationWorker.SilentJudgeMessages}", await LastAsync());
        // A run ends within its lease: past its budget it fails, to be retried a day later.
        var clock = new TensorFoldServerStatsTests.ManualClock();
        var bounded = new ActiveMemoryCalibrationWorker(PostgresTestSupport.Configuration(scene.Cs, "unused", "unused"), scene.Services.ActiveMemory,
            scene.Services.Registry, new ProviderAdapterCatalog([scene.Services.Embedding, scene.Services.Reranker, scene.Services.Summarizer]),
            gate, new DatabaseInitializationReadiness(), NullLogger<ActiveMemoryCalibrationWorker>.Instance, clock);
        scene.Services.Summarizer.Reply = (_, _) =>
        {
            clock.Advance(ActiveMemoryCalibrationWorker.RunBudget);
            return Task.FromResult("YES");
        };
        var judged = scene.Services.Summarizer.Calls.Count;
        Assert.Equal("failed", await bounded.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None));
        Assert.Equal(nameof(TimeoutException), await Scalar<string>(scene.Cs,
            "SELECT error FROM active_memory_calibrations ORDER BY started_at DESC LIMIT 1"));
        Assert.Equal(judged + 1, scene.Services.Summarizer.Calls.Count);
    }

    // Calibration belongs to the models: others are calibrated at once, and a server that is down is no other model.
    [PostgreSqlFact]
    public async Task OtherModelsAreCalibratedAtOnceAndAnOutageOnlyPutsCalibrationOff()
    {
        await using var tracker = new ProviderOutageTracker(new ProviderOutageTests.ScriptedProbe(), new ProviderOutageTests.RecordingOutageStore(),
            NullLogger<ProviderOutageTracker>.Instance);
        await using var scene = await Scene.CreateAsync(outages: tracker);
        var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(
            new TensorFoldServerStatsTests.Handler(_ => throw new InvalidOperationException("No statistics are read.")),
            NullLogger<TensorFoldServerStatsReader>.Instance, new TensorFoldServerStatsTests.ManualClock()), NullLogger<BackgroundProviderLoadGate>.Instance);
        var worker = new ActiveMemoryCalibrationWorker(PostgresTestSupport.Configuration(scene.Cs, "unused", "unused"), scene.Services.ActiveMemory,
            scene.Services.Registry, new ProviderAdapterCatalog([scene.Services.Embedding, scene.Services.Reranker, scene.Services.Summarizer]),
            gate, new DatabaseInitializationReadiness(), NullLogger<ActiveMemoryCalibrationWorker>.Instance, outages: tracker);
        async Task<List<string>> RunsAsync()
        {
            Assert.False(await worker.RunDueAsync(CancellationToken.None));
            return await Rows(scene.Cs, "SELECT status || ' ' || split_part(profile_key, '|', 2) FROM active_memory_calibrations ORDER BY started_at");
        }
        Assert.Equal(["insufficient reranker:test-reranker"], await RunsAsync());
        Assert.Single(await RunsAsync());
        await Execute(scene.Cs, "UPDATE providers SET model='another-reranker' WHERE id=@id", ("id", scene.Providers.Reranker));
        Assert.Equal(["insufficient reranker:test-reranker", "insufficient reranker:another-reranker"], await RunsAsync());
        // Back to the first one within its week, and another usual name of a model: both are known.
        await Execute(scene.Cs, "UPDATE providers SET model='test-reranker' WHERE id=@id", ("id", scene.Providers.Reranker));
        Assert.Equal(2, (await RunsAsync()).Count);
        await Execute(scene.Cs, "UPDATE providers SET model='qwen3-reranker' WHERE id=@id", ("id", scene.Providers.Reranker));
        Assert.Equal(3, (await RunsAsync()).Count);
        await Execute(scene.Cs, "UPDATE providers SET model='Qwen3-Reranker-0.6B-Q8_0.gguf' WHERE id=@id", ("id", scene.Providers.Reranker));
        Assert.Equal(3, (await RunsAsync()).Count);

        // Due, but the reranker is down: no run, for the embeddings alone neither. A request waits too.
        await Execute(scene.Cs, "DELETE FROM active_memory_calibrations");
        var reranker = (await scene.Services.Registry.GetDefaultRerankingAsync(scene.Owner, CancellationToken.None))!;
        await tracker.ReportAsync(reranker, scene.Owner, new(ProviderTransientRetry.FailureKind.Connection, null, null), CancellationToken.None);
        Assert.Empty(await RunsAsync());
        await Execute(scene.Cs, "UPDATE agents SET active_memory_calibration_requested_at=clock_timestamp() WHERE id=@agent", ("agent", scene.Agent));
        Assert.True(await worker.RunDueAsync(CancellationToken.None));
        Assert.Equal(0L, await Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_calibrations"));
        Assert.Equal("deferred", await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None, requested: true));
        // Without the reranker the embeddings are what counts, until their server is down as well.
        await Execute(scene.Cs, "UPDATE provider_defaults SET default_reranking_provider_id=NULL WHERE owner_user_id IS NULL");
        Assert.Equal(["insufficient reranker:none"], await RunsAsync());
        await Execute(scene.Cs, "DELETE FROM active_memory_calibrations");
        var embedding = (await scene.Services.Registry.GetDefaultEmbeddingAsync(scene.Owner, CancellationToken.None))!;
        await tracker.ReportAsync(embedding, scene.Owner, new(ProviderTransientRetry.FailureKind.Connection, null, null), CancellationToken.None);
        Assert.Empty(await RunsAsync());
    }

    [PostgreSqlFact]
    public async Task ThresholdsOutliveAnotherUsualNameOfTheSameModels()
    {
        await using var scene = await Scene.CreateAsync();
        Task NamesAsync(string embedding, string reranker) => Execute(scene.Cs,
            "UPDATE providers SET model=CASE WHEN id=@embedding THEN @embedding_model ELSE @reranker_model END WHERE id IN (@embedding, @reranker)",
            ("embedding", scene.Providers.Embedding), ("reranker", scene.Providers.Reranker), ("embedding_model", embedding), ("reranker_model", reranker));
        await NamesAsync("embeddinggemma2", "qwen3-reranker");
        await SetThresholdsAsync(scene.Services, scene.Cs, scene.Owner, scene.Agent, Permissive);
        await NamesAsync("embeddinggemma-2", "qwen3-reranker-0.6b");
        await scene.Wiki.UpsertAsync(scene.Owner, scene.Agent, "pets", "Pets", "## Neo\nNeo the beagle was born on 2019-04-02.");
        await IndexPassagesAsync(scene.Services.Store);
        Assert.Equal(ActiveMemoryService.Block("Pets › Neo: Neo the beagle was born on 2019-04-02."), await scene.DeliverAsync("When was Neo the beagle born?"));
        Assert.Equal(1, scene.Services.Reranker.Calls);
        var view = (await ActiveMemoryEndpoints.ReadAsync(PostgresTestSupport.Configuration(scene.Cs, "unused", "unused"), scene.Services.Registry, scene.Owner,
            scene.Agent, CancellationToken.None))!;
        Assert.Equal(("override", 1, true), (view.Profile!.Source, view.Profile.Version, view.Profile.Pinned));

        // Another model has none of them, and nobody is asked.
        await NamesAsync("embeddinggemma-2", "qwen3-reranker-4b");
        await Execute(scene.Cs, "DELETE FROM active_memory_thresholds WHERE profile_key LIKE '%none'");
        await NamesAsync("embeddinggemma-300m", "qwen3-reranker-4b");
        var calls = scene.Services.Embedding.Calls;
        Assert.Null(await scene.DeliverAsync("When was the beagle Neo born?"));
        Assert.Equal(ActiveMemoryOutcomes.Uncalibrated, await scene.OutcomeAsync());
        Assert.Equal((calls, 1), (scene.Services.Embedding.Calls, scene.Services.Reranker.Calls));
    }

    [PostgreSqlFact]
    public async Task ThresholdsStoredUnderAnotherUsualNameFollowTheUsualOnes()
    {
        await using var scene = await Scene.CreateAsync();
        const string usual = "embedding:embeddinggemma2#0123456789ab|reranker:qwen3-reranker", variant = "embedding:embeddinggemma-2#0123456789ab|reranker:qwen3-reranker-0.6b",
            file = "embedding:embeddinggemma2.gguf#0123456789ab|reranker:qwen3-reranker", other = "embedding:other#0123456789ab|reranker:bge";
        await Execute(scene.Cs, "DELETE FROM active_memory_thresholds");
        async Task AgentAsync(string name, params (string Key, int Version, int Day, bool Pinned)[] rows)
        {
            var agent = Guid.NewGuid();
            await Execute(scene.Cs, "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, @name, 'Prompt')",
                ("agent", agent), ("owner", scene.Owner), ("name", name));
            foreach (var (key, version, day, pinned) in rows)
                await Execute(scene.Cs, """
                    INSERT INTO active_memory_thresholds (owner_user_id, agent_id, profile_key, version, source, pinned, thresholds, created_at)
                    VALUES (@owner, @agent, @key, @version, 'calibration', @pinned, @thresholds::jsonb, make_timestamptz(2026, 12, @day, 12, 0, 0))
                    """, ("owner", scene.Owner), ("agent", agent), ("key", key), ("version", version), ("pinned", pinned),
                    ("thresholds", Permissive.ToJson()), ("day", day));
        }
        await AgentAsync("variant only", (variant, 1, 1, false), (variant, 2, 2, true), (other, 1, 1, false));
        await AgentAsync("both", (usual, 1, 1, false), (usual, 2, 3, true), (usual, 3, 5, false), (variant, 1, 4, false), (variant, 2, 6, false), (file, 1, 7, true));
        await AgentAsync("pinned", (usual, 1, 1, true), (variant, 1, 6, false));
        await AgentAsync("older", (usual, 1, 9, false), (variant, 1, 6, true));
        Task<List<string>> StoredAsync() => Rows(scene.Cs, """
            SELECT a.name || ': ' || CASE t.profile_key WHEN @usual THEN 'usual' WHEN @variant THEN 'variant' WHEN @other THEN 'other' ELSE t.profile_key END
                || ' ' || string_agg(t.version || '=' || extract(day FROM t.created_at) || CASE WHEN t.pinned THEN '!' ELSE '' END, ' ' ORDER BY t.version)
            FROM active_memory_thresholds t JOIN agents a ON a.id=t.agent_id GROUP BY a.name, t.profile_key ORDER BY 1
            """, ("usual", usual), ("variant", variant), ("other", other));
        string[] expected = ["both: usual 1=1 2=3! 3=5 5=6 6=7!", "both: variant 1=4", "older: usual 1=9", "older: variant 1=6!",
            "pinned: usual 1=1!", "pinned: variant 1=6", "variant only: other 1=1", "variant only: usual 1=1 2=2!"];
        for (var start = 0; start < 2; start++)
        {
            // Every start of the migration does it; the second one finds nothing to do.
            await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(scene.Cs, $"active-memory-{Guid.NewGuid():N}", "Another"));
            Assert.Equal(expected, await StoredAsync());
        }
    }

    // "Calibrate now": a request makes the agent due at once, also while active memory is off; the run that starts
    // clears it; without a usable provider the request is answered with a failed run instead of waiting for ever.
    [PostgreSqlFact]
    public async Task ARequestedCalibrationRunsOutsideTheScheduleAndIsAnsweredEvenWithoutAProvider()
    {
        await using var scene = await Scene.CreateAsync();
        var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(
            new TensorFoldServerStatsTests.Handler(_ => throw new InvalidOperationException("No statistics are read.")),
            NullLogger<TensorFoldServerStatsReader>.Instance, new TensorFoldServerStatsTests.ManualClock()), NullLogger<BackgroundProviderLoadGate>.Instance);
        ActiveMemoryCalibrationWorker Worker(params IProviderPlugin[] plugins) => new(PostgresTestSupport.Configuration(scene.Cs, "unused", "unused"),
            scene.Services.ActiveMemory, scene.Services.Registry, new ProviderAdapterCatalog(plugins), gate, new DatabaseInitializationReadiness(),
            NullLogger<ActiveMemoryCalibrationWorker>.Instance);
        var worker = Worker(scene.Services.Embedding, scene.Services.Reranker, scene.Services.Summarizer);
        Task<long> RunsAsync() => Scalar<long>(scene.Cs, "SELECT count(*) FROM active_memory_calibrations");
        Task<bool> RequestedAsync() => Scalar<bool>(scene.Cs, "SELECT active_memory_calibration_requested_at IS NOT NULL FROM agents WHERE id=@agent", ("agent", scene.Agent));

        // Off everywhere and not requested: the weekly schedule does not apply and nothing runs.
        await Execute(scene.Cs, "UPDATE agents SET active_memory=FALSE WHERE id=@agent", ("agent", scene.Agent));
        Assert.False(await worker.RunDueAsync(CancellationToken.None));
        Assert.Equal(0L, await RunsAsync());

        // Requested: it runs now (too few messages here, which is itself the answer) and the request is cleared.
        await Execute(scene.Cs, "UPDATE agents SET active_memory_calibration_requested_at=clock_timestamp() WHERE id=@agent", ("agent", scene.Agent));
        Assert.False(await worker.RunDueAsync(CancellationToken.None));
        Assert.Equal("insufficient", await Scalar<string>(scene.Cs, "SELECT status FROM active_memory_calibrations"));
        Assert.False(await RequestedAsync());
        Assert.False(await worker.RunDueAsync(CancellationToken.None));
        Assert.Equal(1L, await RunsAsync());

        // A request inside the weekly interval still runs: the schedule only limits unrequested runs.
        await Execute(scene.Cs, "UPDATE agents SET active_memory=TRUE, active_memory_calibration_requested_at=clock_timestamp() WHERE id=@agent", ("agent", scene.Agent));
        Assert.False(await worker.RunDueAsync(CancellationToken.None));
        Assert.Equal(2L, await RunsAsync());
        Assert.False(await worker.RunDueAsync(CancellationToken.None));
        Assert.Equal(2L, await RunsAsync());

        // No usable compaction provider: the request gets a failed run that says so and is not left pending.
        await Execute(scene.Cs, "UPDATE agents SET active_memory_calibration_requested_at=clock_timestamp() WHERE id=@agent", ("agent", scene.Agent));
        Assert.False(await Worker(scene.Services.Embedding, scene.Services.Reranker).RunDueAsync(CancellationToken.None));
        Assert.Equal(("failed", "unavailable"), (
            await Scalar<string>(scene.Cs, "SELECT status FROM active_memory_calibrations ORDER BY started_at DESC LIMIT 1"),
            await Scalar<string>(scene.Cs, "SELECT report->>'reason' FROM active_memory_calibrations ORDER BY started_at DESC LIMIT 1")));
        Assert.False(await RequestedAsync());
        // An unrequested run without a provider leaves no row, as before.
        await Execute(scene.Cs, "DELETE FROM active_memory_calibrations");
        Assert.Equal("unavailable", await Worker(scene.Services.Embedding, scene.Services.Reranker).CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None));
        Assert.Equal(0L, await RunsAsync());

        // Over HTTP: the route marks the agent, wakes the worker, and the view shows the request until its run starts.
        await using var factory = new DatabaseApplicationFactory(scene.Cs, new CurrentUser(scene.Owner, "Owner", AccountRoles.Administrator));
        using var client = factory.CreateClient();
        using var accepted = await client.PostAsync($"/api/agents/{scene.Agent}/active-memory/calibrate", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, accepted.StatusCode);
        // The test host runs no background workers: the request is visible until a worker pass answers it.
        Task<System.Text.Json.JsonElement> ViewAsync() =>
            System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<System.Text.Json.JsonElement>(client, $"/api/agents/{scene.Agent}/active-memory");
        Assert.Equal(System.Text.Json.JsonValueKind.String, (await ViewAsync()).GetProperty("calibrationRequestedAt").ValueKind);
        // One request at a time: a second one is answered with what is waiting, and the first keeps its time.
        async Task<string?> CodeAsync(HttpResponseMessage response) =>
            (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<System.Text.Json.JsonElement>(response.Content)).GetProperty("code").GetString();
        var requestedAt = await Scalar<DateTime>(scene.Cs, "SELECT active_memory_calibration_requested_at FROM agents WHERE id=@agent", ("agent", scene.Agent));
        using (var again = await client.PostAsync($"/api/agents/{scene.Agent}/active-memory/calibrate", null))
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, again.StatusCode);
            Assert.Equal("calibration_requested", await CodeAsync(again));
        }
        Assert.Equal(requestedAt, await Scalar<DateTime>(scene.Cs, "SELECT active_memory_calibration_requested_at FROM agents WHERE id=@agent", ("agent", scene.Agent)));
        // Withdrawn: nothing waits, a pass that had already listed the agent as requested starts nothing, and there is
        // nothing more to withdraw.
        using (var withdrawn = await client.DeleteAsync($"/api/agents/{scene.Agent}/active-memory/calibrate"))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, withdrawn.StatusCode);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, (await System.Net.Http.Json.HttpContentJsonExtensions
                .ReadFromJsonAsync<System.Text.Json.JsonElement>(withdrawn.Content)).GetProperty("calibrationRequestedAt").ValueKind);
        }
        Assert.False(await RequestedAsync());
        Assert.Equal("running", await worker.CalibrateAsync(scene.Owner, scene.Agent, CancellationToken.None, requested: true));
        Assert.Equal(0L, await RunsAsync());
        using (var nothing = await client.DeleteAsync($"/api/agents/{scene.Agent}/active-memory/calibrate"))
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, nothing.StatusCode);
            Assert.Equal("no_calibration_request", await CodeAsync(nothing));
        }
        using (var other = await client.DeleteAsync($"/api/agents/{Guid.NewGuid()}/active-memory/calibrate"))
            Assert.Equal(System.Net.HttpStatusCode.NotFound, other.StatusCode);
        using (var renewed = await client.PostAsync($"/api/agents/{scene.Agent}/active-memory/calibrate", null))
            Assert.Equal(System.Net.HttpStatusCode.Accepted, renewed.StatusCode);
        Assert.False(await Worker(scene.Services.Embedding, scene.Services.Reranker).RunDueAsync(CancellationToken.None));
        var view = await ViewAsync();
        Assert.Equal(System.Text.Json.JsonValueKind.Null, view.GetProperty("calibrationRequestedAt").ValueKind);
        Assert.Equal("failed", view.GetProperty("calibrations")[0].GetProperty("status").GetString());
        Assert.Equal("unavailable", view.GetProperty("calibrations")[0].GetProperty("report").GetProperty("reason").GetString());
        using var missing = await client.PostAsync($"/api/agents/{Guid.NewGuid()}/active-memory/calibrate", null);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        // While a run is in progress another request is refused.
        await Execute(scene.Cs, """
            INSERT INTO active_memory_calibrations (id, owner_user_id, agent_id, profile_key, status, lease_until)
            VALUES (gen_random_uuid(), @owner, @agent, 'p', 'running', clock_timestamp() + interval '1 hour')
            """, ("owner", scene.Owner), ("agent", scene.Agent));
        using var busy = await client.PostAsync($"/api/agents/{scene.Agent}/active-memory/calibrate", null);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, busy.StatusCode);
        Assert.False(await RequestedAsync());
        Assert.Equal("calibration_running", await CodeAsync(busy));
        // A run in progress is not a request: there is nothing to withdraw.
        using var started = await client.DeleteAsync($"/api/agents/{scene.Agent}/active-memory/calibrate");
        Assert.Equal(System.Net.HttpStatusCode.Conflict, started.StatusCode);
        Assert.Equal("calibration_running", await CodeAsync(started));
    }

    // ---- helpers ----

    private static async Task Execute(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<string>> Rows(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }
}
