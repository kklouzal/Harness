using System.Net;
using System.Net.Http.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiEndpointTests
{
    [Theory]
    [InlineData("%00")]
    [InlineData("before%00after")]
    [InlineData("%20%00%20")]
    public async Task WikiQueryNulIsRejectedBeforeDatabaseAccess(string query)
    {
        await using var factory = new ApiErrorFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            $"/api/agents/{Guid.NewGuid():D}/memory-wiki?query={query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>();
        Assert.Contains("without NUL", error!.Error, StringComparison.Ordinal);
        Assert.True(TextBounds.IsPersistable(error.Error));
    }

    // The Wiki view's own requests (Memory status, "Correct or forget something on this page") enter the
    // explicit queue memory_edit writes to, with its bounds, and the owner can read what became of them.
    [PostgreSqlFact]
    public async Task WikiEditRequests_AreValidatedQueuedListedAndOwnerScoped()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-edit-a-{Guid.NewGuid():N}", "Wiki Edit Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-edit-b-{Guid.NewGuid():N}", "Wiki Edit Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var edits = $"/api/agents/{conversation.AgentId}/memory-wiki/edits";

            foreach (var invalid in new object[]
            {
                new { action = "delete", content = "x" }, new { action = "remember", content = "   " },
                new { action = "remember" }, new { action = "forget", content = new string('x', MemoryTools.MaxContentLength + 1) },
                new { action = "remember", content = "nul\0inside" },
            })
            {
                using var rejected = await client.PostAsJsonAsync(edits, invalid);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            using (var hidden = await otherClient.PostAsJsonAsync(edits, new { action = "remember", content = "Not mine." }))
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            using (var hiddenList = await otherClient.GetAsync(edits))
                Assert.Equal(HttpStatusCode.NotFound, hiddenList.StatusCode);

            using var remember = await client.PostAsJsonAsync(edits, new { action = "remember", content = "  Neo is a beagle.  " });
            Assert.Equal(HttpStatusCode.Accepted, remember.StatusCode);
            var receipt = await remember.Content.ReadFromJsonAsync<EditReceipt>();
            Assert.Equal("remember", receipt!.Action);
            Assert.True(receipt.SearchableNow);
            using var forget = await client.PostAsJsonAsync(edits, new { action = "forget", content = new string('é', 300) });
            Assert.Equal(HttpStatusCode.Accepted, forget.StatusCode);
            Assert.False((await forget.Content.ReadFromJsonAsync<EditReceipt>())!.SearchableNow);
            // The same pending request is one request, as for the agent's tool.
            using var repeated = await client.PostAsJsonAsync(edits, new { action = "remember", content = "Neo is a beagle." });
            Assert.Equal(receipt.Id, (await repeated.Content.ReadFromJsonAsync<EditReceipt>())!.Id);

            var listed = await client.GetFromJsonAsync<EditList>(edits);
            Assert.Equal(2, listed!.Edits.Length);
            // Newest first; the text is stored trimmed and listed as a bounded snippet.
            Assert.Equal("forget", listed.Edits[0].Action);
            Assert.Equal(MemoryEditQueue.ExplicitRequestSnippetLength, listed.Edits[0].Snippet.Length);
            Assert.True(listed.Edits[0].Truncated);
            Assert.Equal((receipt.Id, "remember", "Neo is a beagle.", false),
                (listed.Edits[1].Id, listed.Edits[1].Action, listed.Edits[1].Snippet, listed.Edits[1].Truncated));
            Assert.All(listed.Edits, edit => Assert.Contains(edit.Status, new[] { "pending", "processing" }));
            Assert.All(listed.Edits, edit => Assert.Empty(edit.PagePaths));

            // A curated outcome names its pages; the curator's free-text reason is not exposed.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var settle = new NpgsqlCommand("""
                    UPDATE memory_write_candidates SET status='curated', locked_at=NULL, lease_id=NULL,
                        curation_outcome='{"requestId":"00000000-0000-0000-0000-000000000000","status":"applied","reason":"PRIVATE REASON","pagePaths":["pets/neo"]}'::jsonb
                    WHERE id=@id;
                    """, connection);
                settle.Parameters.AddWithValue("id", receipt.Id);
                Assert.Equal(1, await settle.ExecuteNonQueryAsync());
            }
            using var after = await client.GetAsync(edits);
            var body = await after.Content.ReadAsStringAsync();
            Assert.DoesNotContain("PRIVATE REASON", body, StringComparison.Ordinal);
            var curated = Assert.Single(System.Text.Json.JsonSerializer.Deserialize<EditList>(body,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.Edits, edit => edit.Id == receipt.Id);
            Assert.Equal(("curated", "applied"), (curated.Status, curated.Outcome));
            Assert.Equal(["pets/neo"], curated.PagePaths);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private sealed record EditReceipt(Guid Id, string Action, string CurationStatus, bool SearchableNow);
    private sealed record EditList(EditItem[] Edits);
    private sealed record EditItem(Guid Id, string Action, string Snippet, bool Truncated, string Status, string? Outcome,
        string[] PagePaths, string? Error);

    [PostgreSqlFact]
    public async Task WikiReads_AreBoundedSearchableAndOwnerScoped()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-a-{Guid.NewGuid():N}", "Wiki Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-b-{Guid.NewGuid():N}", "Wiki Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var otherAgentConversation = await PostgresTestSupport.CreateConversation(client);
            var pageId = await InsertPage(connectionString, owner.Id, conversation.AgentId);
            var otherAgentPageId = await InsertPage(
                connectionString, owner.Id, otherAgentConversation.AgentId, "isolated/agent", "Other agent",
                "Isolated content");

            var pages = await client.GetFromJsonAsync<WikiPageSummary[]>(
                $"/api/agents/{conversation.AgentId}/memory-wiki?query=postgres&limit=1");
            var page = Assert.Single(pages!);
            Assert.Equal(pageId, page.Id);
            Assert.Equal("architecture/database", page.Path);

            var detail = await client.GetFromJsonAsync<WikiPage>(
                $"/api/agents/{conversation.AgentId}/memory-wiki/pages/{pageId}");
            Assert.Equal("# PostgreSQL\n\nDatabase authority.", detail!.Markdown);

            var byPath = await client.GetFromJsonAsync<WikiPage>(
                $"/api/agents/{conversation.AgentId}/memory-wiki/page?path=architecture%2Fdatabase");
            Assert.Equal(pageId, byPath!.Id);

            using var wrongAgentPage = await client.GetAsync(
                $"/api/agents/{otherAgentConversation.AgentId}/memory-wiki/pages/{pageId}");
            using var wrongAgentPath = await client.GetAsync(
                $"/api/agents/{otherAgentConversation.AgentId}/memory-wiki/page?path=architecture%2Fdatabase");
            using var otherAgentList = await client.GetAsync(
                $"/api/agents/{otherAgentConversation.AgentId}/memory-wiki?query=postgres");
            using var hiddenList = await otherClient.GetAsync($"/api/agents/{conversation.AgentId}/memory-wiki");
            using var hiddenPage = await otherClient.GetAsync($"/api/agents/{conversation.AgentId}/memory-wiki/pages/{pageId}");
            Assert.Equal(HttpStatusCode.NotFound, wrongAgentPage.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, wrongAgentPath.StatusCode);
            Assert.Equal(HttpStatusCode.OK, otherAgentList.StatusCode);
            Assert.Empty((await otherAgentList.Content.ReadFromJsonAsync<WikiPageSummary[]>())!);
            Assert.Equal(HttpStatusCode.NotFound, hiddenList.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, hiddenPage.StatusCode);
            Assert.NotEqual(pageId, otherAgentPageId);

            using var badLimit = await client.GetAsync($"/api/agents/{conversation.AgentId}/memory-wiki?limit=101");
            using var zeroLimit = await client.GetAsync($"/api/agents/{conversation.AgentId}/memory-wiki?limit=0");
            using var badQuery = await client.GetAsync(
                $"/api/agents/{conversation.AgentId}/memory-wiki?query={new string('q', MemoryWikiValidation.MaxQueryLength + 1)}");
            using var blankQuery = await client.GetAsync($"/api/agents/{conversation.AgentId}/memory-wiki?query=%20%20");
            using var badPath = await client.GetAsync(
                $"/api/agents/{conversation.AgentId}/memory-wiki/page?path=..%2Fsecret");
            Assert.Equal(HttpStatusCode.BadRequest, badLimit.StatusCode);
            foreach (var response in new[] { badLimit, zeroLimit, badQuery, blankQuery, badPath })
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.False(string.IsNullOrWhiteSpace(
                    (await response.Content.ReadFromJsonAsync<ErrorResponse>())?.Error));
            }
            foreach (var response in new[] { wrongAgentPage, wrongAgentPath, hiddenList, hiddenPage })
            {
                Assert.False(string.IsNullOrWhiteSpace(
                    (await response.Content.ReadFromJsonAsync<ErrorResponse>())?.Error));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task WikiListQueryMatchesLikeMetacharactersLiterally()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-like-{Guid.NewGuid():N}", "Wiki Like"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var percent = await InsertPage(connectionString, owner.Id, conversation.AgentId,
                "notes/percent", "Fully 100% done", "Body.");
            await InsertPage(connectionString, owner.Id, conversation.AgentId,
                "notes/hundred", "Fully 100x done", "Body.");
            var underscore = await InsertPage(connectionString, owner.Id, conversation.AgentId,
                "notes/snake", "Snake", "Uses max_tokens here.");
            await InsertPage(connectionString, owner.Id, conversation.AgentId,
                "notes/other", "Other", "Uses maxitokens here.");
            var backslash = await InsertPage(connectionString, owner.Id, conversation.AgentId,
                "notes/windows", "Windows", @"Path C:\temp here.");
            await InsertPage(connectionString, owner.Id, conversation.AgentId,
                "notes/unix", "Unix", "Path C:temp here.");

            async Task<Guid[]> Query(string query) => (await client.GetFromJsonAsync<WikiPageSummary[]>(
                $"/api/agents/{conversation.AgentId}/memory-wiki?query={Uri.EscapeDataString(query)}"))!
                .Select(page => page.Id).ToArray();

            Assert.Equal([percent], await Query("100%"));
            Assert.Equal([underscore], await Query("max_tok"));
            Assert.Equal([backslash], await Query(@"C:\temp"));
            Assert.Equal([percent], await Query("%"));
            Assert.Equal([underscore], await Query("_"));
            Assert.Equal(6, (await Query("e")).Length);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static Task<Guid> InsertPage(string connectionString, Guid ownerId, Guid agentId) =>
        InsertPage(connectionString, ownerId, agentId, "architecture/database", "Database architecture", """
            # PostgreSQL

            Database authority.
            """);

    private static async Task<Guid> InsertPage(
        string connectionString, Guid ownerId, Guid agentId, string path, string title, string markdown)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agent_memory_wiki_pages (id, owner_user_id, agent_id, path, title, markdown)
            VALUES (@id, @owner, @agent, @path, @title, @markdown);
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("path", path);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("markdown", markdown);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        return id;
    }

    private sealed record WikiPageSummary(Guid Id, string Path, string Title, DateTime CreatedAt, DateTime UpdatedAt);
    private sealed record WikiPage(Guid Id, string Path, string Title, string Markdown, DateTime CreatedAt, DateTime UpdatedAt);
    private sealed record ErrorResponse(string Error);
}
