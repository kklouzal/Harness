using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The pages nearest to a nomination's evidence, from stored vectors, lead the curator's pages and its directory; without a
// usable vector, or when the query fails, both are chosen by words as before.
public sealed partial class MemoryWikiEnhancementPostgreSqlTests
{
    private static readonly byte[] Profile = [.. Enumerable.Repeat((byte)7, 32)];
    private static readonly byte[] OtherProfile = [.. Enumerable.Repeat((byte)9, 32)];

    private static Task PassageAsync(Fixture f, Guid page, string vector, byte[]? profile = null, int ordinal = 0) => f.Sql("""
        INSERT INTO memory_wiki_passages (page_id, owner_user_id, agent_id, page_revision, ordinal, header, content,
                embedding, embedding_fingerprint, embedding_dimensions)
            SELECT id, owner_user_id, agent_id, revision, @ordinal, 'Page: ' || title, left(markdown, 700), @vector::public.vector, @profile,
                public.vector_dims(@vector::public.vector)
            FROM agent_memory_wiki_pages WHERE id=@page;
        """, ("page", page), ("vector", vector), ("profile", profile ?? Profile), ("ordinal", ordinal));

    private static Task MessageVectorAsync(Fixture f, Guid message, string vector, string? laterPart = null) => f.Sql("""
        INSERT INTO agent_memories (memory_id, owner_user_id, agent_id, conversation_id, source_message_id, role, content, embedding,
                embedding_model, embedding_dimensions, embedding_provider_fingerprint, created_at)
            SELECT gen_random_uuid(), m.owner_user_id, c.agent_id, m.conversation_id, m.id, m.role, m.content, @vector::public.vector,
                'test-model', public.vector_dims(@vector::public.vector), @profile, m.created_at
            FROM messages m JOIN conversations c ON c.id=m.conversation_id WHERE m.id=@message;
        INSERT INTO agent_memory_embedding_chunks (source_message_id, owner_user_id, agent_id, provider_fingerprint, dimensions, ordinal, embedding)
            SELECT source_message_id, owner_user_id, agent_id, @profile, embedding_dimensions, 1, NULLIF(@later, '')::public.vector
            FROM agent_memories WHERE source_message_id=@message AND @later <> '';
        """, ("message", message), ("vector", vector), ("profile", Profile), ("later", laterPart ?? ""));

    [PostgreSqlFact]
    public async Task ThePageNearestToTheEvidenceLeadsAndWithoutAUsableVectorTheWordsDecide()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        // The oldest page shares no word with the nomination, and more newer pages than the prompt holds follow it.
        var boat = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "vehicles/boat", "Sailing dinghy", "Its hull is varnished every spring.", f.Token);
        var others = new List<MemoryWikiStore.WikiPage>();
        for (var index = 0; index < 62; index++)
            others.Add(await f.Wiki.UpsertAsync(f.Owner, f.Agent, $"places/room-{index:00}", $"Room {index}", $"Shelf number {index}.", f.Token));
        var foreign = await f.Wiki.UpsertAsync(f.Owner, f.OtherAgent, "vehicles/boat", "Another dinghy", "Not this agent's page.", f.Token);
        await PassageAsync(f, others[5].Id, "[0,1,0]");
        // A nearer page of the other agent, whose passages never count.
        await f.Sql("INSERT INTO memory_wiki_passages (page_id, owner_user_id, agent_id, page_revision, ordinal, header, content, embedding, embedding_fingerprint, embedding_dimensions) VALUES (@page,@owner,@other,@revision,0,'Page','x','[1,0,0]',@profile,3);",
            ("page", foreign.Id), ("revision", foreign.Revision), ("profile", Profile));

        string[] supplied = [], directory = [];
        var worker = f.Worker((_, source) =>
        {
            supplied = [.. source.GetProperty("existingPages").EnumerateArray().Select(page => page.GetProperty("path").GetString()!)];
            directory = [.. source.GetProperty("pageDirectory").EnumerateArray().Select(page => page.GetProperty("path").GetString()!)];
            return Task.FromResult<object>(new
            {
                operations = Array.Empty<object>(),
                suppressMemoryIds = Array.Empty<string>(),
                loadPageIds = Array.Empty<string>(),
                outcomes = source.GetProperty("editRequests").EnumerateArray().Select(edit => new
                { requestId = edit.GetProperty("id").GetString(), status = "not_retained", reason = "A passing remark.", pagePaths = Array.Empty<string>() })
            });
        });
        async Task<(string[] Supplied, string[] Directory)> CurateAsync(Guid evidence)
        {
            await NominateAsync(f, "The owner painted the woodwork again.", [evidence]);
            (supplied, directory) = ([], []);
            Assert.Equal(1, await worker.ProcessAvailableAsync(f.Token));
            Assert.Equal(MemoryCuratorWorker.MaxContextPages, supplied.Length);
            Assert.Equal(60, directory.Length);
            return (supplied, directory);
        }
        async Task<Guid> SayAsync(string? vector)
        {
            var message = await n.MessageAsync(n.WebConversation, "user", "I painted the woodwork again.", false, f.Token);
            if (vector is not null) await MessageVectorAsync(f, message, vector);
            return message;
        }

        var said = await SayAsync("[1,0,0]");
        var words = await CurateAsync(await SayAsync(null));
        Assert.DoesNotContain(boat.Path, words.Supplied);
        Assert.DoesNotContain(boat.Path, words.Directory);

        // A passage made with another embedding profile is not compared, however near it looks.
        await PassageAsync(f, boat.Id, "[1,0,0]", OtherProfile);
        await f.Sql("DELETE FROM memory_wiki_passages WHERE page_id=@page", ("page", others[5].Id));
        var mismatched = await CurateAsync(said);
        Assert.Equal(words.Supplied, mismatched.Supplied);
        Assert.Equal(words.Directory, mismatched.Directory);

        await f.Sql("DELETE FROM memory_wiki_passages WHERE page_id=@page", ("page", boat.Id));
        await PassageAsync(f, boat.Id, "[1,0.1,0]");
        await PassageAsync(f, others[5].Id, "[0,1,0]");
        string[] nearest = [boat.Path, others[5].Path];
        var near = await CurateAsync(said);
        Assert.Equal(nearest.Concat(words.Supplied.Except(nearest)).Take(MemoryCuratorWorker.MaxContextPages), near.Supplied);
        Assert.Equal(nearest.Concat(words.Directory.Except(nearest)).Take(60), near.Directory);

        // Evidence the person took back does not choose pages: a hidden turn, a forgotten message.
        var hidden = await SayAsync("[1,0,0]");
        await f.Sql("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=(SELECT run_id FROM messages WHERE id=@id)", ("id", hidden));
        Assert.Equal(words.Supplied, (await CurateAsync(hidden)).Supplied);
        var forgotten = await SayAsync("[1,0,0]");
        await f.Sql("INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id) VALUES (@owner,@agent,@id,gen_random_uuid())", ("id", forgotten));
        Assert.Equal(words.Supplied, (await CurateAsync(forgotten)).Supplied);

        // The query cannot answer in time: the batch is curated with the pages found by words.
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync(f.Token);
        await using (var blocked = await connection.BeginTransactionAsync(f.Token))
        {
            await using (var hold = new NpgsqlCommand("LOCK TABLE memory_wiki_passages IN ACCESS EXCLUSIVE MODE", connection, blocked))
                await hold.ExecuteNonQueryAsync(f.Token);
            var late = await CurateAsync(said);
            Assert.Equal(words.Supplied, late.Supplied);
            Assert.Equal(words.Directory, late.Directory);
        }
    }

    [PostgreSqlFact]
    public async Task EachRequestGetsItsNearestPageBeforeAnyGetsASecond()
    {
        await using var f = await Fixture.Create();
        var n = await MemoryNominationFixture.CreateAsync(f.ConnectionString, f.Owner, f.Token, createAgent: false, agent: f.Agent);
        var pages = new List<MemoryWikiStore.WikiPage>();
        foreach (var (name, vector) in new[] { ("a", "[1,0,0]"), ("b", "[0.8,0.6,0]"), ("c", "[0,0,1]"), ("d", "[0,0.6,0.8]") })
        {
            pages.Add(await f.Wiki.UpsertAsync(f.Owner, f.Agent, "topics/" + name, "Topic " + name, "Text " + name + ".", f.Token));
            await PassageAsync(f, pages[^1].Id, vector);
        }
        // A page counts by its nearest passage, and a long message by its nearest part.
        await PassageAsync(f, pages[3].Id, "[-1,0,0]", ordinal: 1);
        var first = await n.MessageAsync(n.WebConversation, "user", "One.", false, f.Token);
        await MessageVectorAsync(f, first, "[1,0.1,0]");
        var second = await n.MessageAsync(n.WebConversation, "user", "Two.", false, f.Token);
        await MessageVectorAsync(f, second, "[-1,-1,-1]", laterPart: "[0,0.1,1]");
        var nearest = await f.Wiki.NearestPagesAsync(f.Owner, f.Agent, [[first], [], [second]], 2, f.Token);
        Assert.Equal([pages[0].Path, pages[2].Path, pages[1].Path, pages[3].Path], nearest.Select(page => page.Path));
        Assert.Equal(pages[0], nearest[0]);
        // A page edited a moment ago stays where its earlier passages put it, with the text it has now.
        var edited = await f.Wiki.UpsertAsync(f.Owner, f.Agent, pages[0].Path, pages[0].Title, "Text a, corrected.", f.Token);
        Assert.Equal(edited, (await f.Wiki.NearestPagesAsync(f.Owner, f.Agent, [[first]], 1, f.Token)).Single());
        Assert.Empty(await f.Wiki.NearestPagesAsync(f.Owner, f.OtherAgent, [[first]], 2, f.Token));
        Assert.Empty(await f.Wiki.NearestPagesAsync(f.Owner, f.Agent, [[], []], 2, f.Token));
    }
}
