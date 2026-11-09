using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.FeedbackContractTests;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Feedback through the API and the database (docs/design/feedback.md): ownership and Administrator access under row-level
// security, the submission limits and the screenshot storage budget, the review actions against the revision read, the
// per-account rate limit and account deletion. Curation itself is FeedbackCurationPostgreSqlTests'.
// Each test has its own schema, because an Administrator reads every account's feedback.
public sealed class FeedbackPostgreSqlTests
{
    private sealed record Accounts(string Cs, CurrentUser Alice, CurrentUser Bob, CurrentUser Admin);

    private static async Task<Accounts> AccountsAsync(PrivatePostgresSchema schema)
    {
        var cs = schema.ConnectionString;
        var admin = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"feedback-admin-{Guid.NewGuid():N}", "Ada Admin"));
        var alice = await TestDatabase.ProvisionAsync(cs, $"feedback-alice-{Guid.NewGuid():N}", "Alice");
        var bob = await TestDatabase.ProvisionAsync(cs, $"feedback-bob-{Guid.NewGuid():N}", "Bob");
        await ExecuteAsync(cs, "UPDATE users SET role='User' WHERE id IN (@alice, @bob)", ("alice", alice.Id), ("bob", bob.Id));
        return new(cs, alice with { Role = AccountRoles.User }, bob with { Role = AccountRoles.User }, admin);
    }

    private static MultipartFormDataContent Form(string category, string? body, string? context = null, params byte[][] screenshots)
    {
        var form = new MultipartFormDataContent { { new StringContent(category), "category" } };
        if (body is not null) form.Add(new StringContent(body), "body");
        if (context is not null) form.Add(new StringContent(context), "context");
        for (var index = 0; index < screenshots.Length; index++)
        {
            var file = new ByteArrayContent(screenshots[index]);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(file, "screenshots", $"screenshot-{index}.png");
        }
        return form;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();

    private static async Task<(Guid Id, JsonElement Body)> SubmitAsync(HttpClient client, string body, params byte[][] screenshots)
    {
        using var response = await client.PostAsync("/api/feedback", Form("bug", body, null, screenshots), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await JsonAsync(response);
        return (json.GetProperty("summary").GetProperty("id").GetGuid(), json);
    }

    private static Task<int> ExecuteAsAsync(string cs, Guid owner, string sql, params (string Name, object Value)[] values) =>
        AsOwnerAsync(cs, owner, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return await command.ExecuteNonQueryAsync();
        });

    private static async Task<T> AsOwnerAsync<T>(string cs, Guid owner, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work)
    {
        await using var scope = await OwnerDb.BeginAsync(cs, owner, CancellationToken.None);
        var result = await work(scope.Connection, scope.Transaction);
        await scope.CommitAsync(CancellationToken.None);
        return result;
    }

    private static Task<long> CountAsAsync(string cs, Guid owner, string sql, params (string Name, object Value)[] values) =>
        AsOwnerAsync(cs, owner, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return (long)(await command.ExecuteScalarAsync())!;
        });

    [PostgreSqlFact]
    public async Task ASubmitterReadsOnlyTheirOwnAndAnAdministratorReadsAll()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, bob, admin) = await AccountsAsync(schema);
        await using var aliceApp = new DatabaseApplicationFactory(cs, alice);
        await using var bobApp = new DatabaseApplicationFactory(cs, bob);
        await using var adminApp = new DatabaseApplicationFactory(cs, admin);
        using var aliceClient = aliceApp.CreateClient();
        using var bobClient = bobApp.CreateClient();
        using var adminClient = adminApp.CreateClient();

        var tagged = Png(5, 2, GeneratedImageSanitizerTests.PngChunk("tEXt", "Comment\0private"u8.ToArray()));
        using var submitted = await aliceClient.PostAsync("/api/feedback", Form("enhancement", "  Please add dark mode toggles.  ",
            """{"route":"#/chat","view":"chat","viewport":{"width":800,"height":600},"devicePixelRatio":2,"theme":"dark"}""",
            tagged, Png(3, 3)), token);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var created = await JsonAsync(submitted);
        var id = created.GetProperty("summary").GetProperty("id").GetGuid();
        Assert.Equal($"/api/feedback/{id}", submitted.Headers.Location!.OriginalString);
        Assert.Equal("Please add dark mode toggles.", created.GetProperty("body").GetString());
        Assert.Equal("received", created.GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("summary").GetProperty("reviewState").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("summary").GetProperty("submitter").ValueKind);
        Assert.Equal(2, created.GetProperty("context").GetProperty("devicePixelRatio").GetInt32());
        var shots = created.GetProperty("screenshots").EnumerateArray().ToArray();
        Assert.Equal([(5, 2), (3, 3)], shots.Select(shot => (shot.GetProperty("width").GetInt32(), shot.GetProperty("height").GetInt32())));
        var shotUrl = shots[0].GetProperty("url").GetString()!;

        // The submitter's own list and screenshot, stored without the PNG's text chunk.
        var own = await aliceClient.GetFromJsonAsync<JsonElement>("/api/feedback", token);
        Assert.Equal(id, Assert.Single(own.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        using (var image = await aliceClient.GetAsync(shotUrl, token))
        {
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
            Assert.Equal("nosniff", image.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Contains("no-store", image.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.True(image.Headers.CacheControl!.Private);
            Assert.Equal(Png(5, 2), await image.Content.ReadAsByteArrayAsync(token));
        }

        // Another User sees none of it, through the API or the database.
        Assert.Empty((await bobClient.GetFromJsonAsync<JsonElement>("/api/feedback", token)).GetProperty("items").EnumerateArray());
        using (var hidden = await bobClient.GetAsync($"/api/feedback/{id}", token)) Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var hidden = await bobClient.GetAsync(shotUrl, token)) Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var refused = await bobClient.GetAsync("/api/admin/feedback", token)) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var refused = await bobClient.GetAsync("/api/admin/feedback/summary", token)) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(0L, await CountAsAsync(cs, bob.Id, "SELECT count(*) FROM feedback"));
        Assert.Equal(0L, await CountAsAsync(cs, bob.Id, "SELECT count(*) FROM feedback_screenshots"));
        // Nobody but an Administrator changes a review state, not even the submitter; and no owner deletes a row.
        Assert.Equal(0, await ExecuteAsAsync(cs, bob.Id, "UPDATE feedback SET review_state='declined'"));
        Assert.Equal(0, await ExecuteAsAsync(cs, alice.Id, "UPDATE feedback SET review_state='declined'"));
        Assert.Equal(0, await ExecuteAsAsync(cs, alice.Id, "DELETE FROM feedback"));
        Assert.Equal(0, await ExecuteAsAsync(cs, admin.Id, "DELETE FROM feedback_screenshots"));
        // Nor adds a screenshot to someone else's feedback, or feedback in someone else's name.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsAsync(cs, bob.Id, """
            INSERT INTO feedback_screenshots (id, feedback_id, ordinal, width, height, byte_length, content)
            VALUES (gen_random_uuid(), @id, 5, 1, 1, 1, '\x00')
            """, ("id", id)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsAsync(cs, admin.Id, """
            INSERT INTO feedback_screenshots (id, feedback_id, ordinal, width, height, byte_length, content)
            VALUES (gen_random_uuid(), @id, 5, 1, 1, 1, '\x00')
            """, ("id", id)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsAsync(cs, bob.Id,
            "INSERT INTO feedback (id, owner_user_id, category, body) VALUES (gen_random_uuid(), @alice, 'bug', 'Forged')", ("alice", alice.Id)));

        // An Administrator lists everyone's, with the submitter, and opens it and its screenshots.
        var all = await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback", token);
        var listed = Assert.Single(all.GetProperty("items").EnumerateArray());
        Assert.Equal("Alice", listed.GetProperty("submitter").GetProperty("displayName").GetString());
        Assert.Equal("awaiting_review", listed.GetProperty("reviewState").GetString());
        var summary = await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback/summary", token);
        Assert.Equal(1, summary.GetProperty("awaitingReview").GetInt32());
        // No provider is set: curation is not configured, and the page says so.
        Assert.False(summary.GetProperty("curation").GetProperty("configured").GetBoolean());
        Assert.StartsWith("Curation not configured", summary.GetProperty("curation").GetProperty("reason").GetString(), StringComparison.Ordinal);
        var detail = await adminClient.GetFromJsonAsync<JsonElement>($"/api/feedback/{id}", token);
        Assert.False(detail.GetProperty("own").GetBoolean());
        Assert.Equal(1L, detail.GetProperty("summary").GetProperty("revision").GetInt64());
        using (var image = await adminClient.GetAsync(shotUrl, token)) Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        // A demoted or disabled Administrator's own transaction sees no one else's feedback: the database decides.
        await ExecuteAsync(cs, "UPDATE users SET state='disabled' WHERE id=@id", ("id", admin.Id));
        Assert.Equal(0L, await CountAsAsync(cs, admin.Id, "SELECT count(*) FROM feedback"));
        await ExecuteAsync(cs, "UPDATE users SET state='active', role='User' WHERE id=@id", ("id", admin.Id));
        Assert.Equal(0L, await CountAsAsync(cs, admin.Id, "SELECT count(*) FROM feedback_screenshots"));
        await ExecuteAsync(cs, "UPDATE users SET role='Administrator' WHERE id=@id", ("id", admin.Id));
        Assert.Equal(2L, await CountAsAsync(cs, admin.Id, "SELECT count(*) FROM feedback_screenshots"));

        // Filters and pages.
        await SubmitAsync(bobClient, "Second");
        await SubmitAsync(bobClient, "Third");
        var bugs = await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback?category=bug&limit=1", token);
        Assert.Equal("Third", Assert.Single(bugs.GetProperty("items").EnumerateArray()).GetProperty("excerpt").GetString());
        var next = bugs.GetProperty("nextBefore").GetGuid();
        var rest = await adminClient.GetFromJsonAsync<JsonElement>($"/api/admin/feedback?category=bug&limit=1&before={next}", token);
        Assert.Equal("Second", Assert.Single(rest.GetProperty("items").EnumerateArray()).GetProperty("excerpt").GetString());
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextBefore").ValueKind);
        Assert.Single((await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback?category=enhancement&state=awaiting_review", token))
            .GetProperty("items").EnumerateArray());
        using (var invalid = await adminClient.GetAsync("/api/admin/feedback?state=closed", token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var invalid = await adminClient.GetAsync("/api/admin/feedback?limit=101", token))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [PostgreSqlFact]
    public async Task ASubmissionOutsideTheLimitsIsRefusedWithItsReason()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, _, _) = await AccountsAsync(schema);
        await using var app = new DatabaseApplicationFactory(cs, alice);
        using var client = app.CreateClient();
        async Task Refused(HttpContent content, HttpStatusCode status, string code)
        {
            using var response = await client.PostAsync("/api/feedback", content, token);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, (await JsonAsync(response)).GetProperty("code").GetString());
        }
        var oversized = Png(extra: GeneratedImageSanitizerTests.PngChunk("tEXt", new byte[FeedbackContract.MaximumScreenshotBytes]));
        await Refused(Form("bug", "Body", null, "GIF89a"u8.ToArray()), HttpStatusCode.BadRequest, "screenshot_not_png");
        await Refused(Form("bug", "Body", null, oversized), HttpStatusCode.RequestEntityTooLarge, "screenshot_too_large");
        await Refused(Form("bug", "Body", null, [.. Enumerable.Repeat(Png(), 17)]), HttpStatusCode.BadRequest, "too_many_screenshots");
        await Refused(Form("bug", "Body", null, Png()[..30]), HttpStatusCode.BadRequest, "invalid_screenshot");
        await Refused(Form("question", "Body"), HttpStatusCode.BadRequest, "invalid_category");
        await Refused(Form("bug", "   "), HttpStatusCode.BadRequest, "body_required");
        await Refused(Form("bug", new string('x', 20_001)), HttpStatusCode.BadRequest, "body_too_long");
        await Refused(Form("bug", "Body", """{"secret":"x"}"""), HttpStatusCode.BadRequest, "invalid_context");
        var extra = Form("bug", "Body");
        extra.Add(new StringContent("1"), "status");
        await Refused(extra, HttpStatusCode.BadRequest, "invalid_request");
        await Refused(JsonContent.Create(new { category = "bug", body = "Body" }), HttpStatusCode.BadRequest, "invalid_request");
        // A request larger than every screenshot at its limit is refused before it is read.
        var huge = new ByteArrayContent(new byte[16]);
        huge.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
        huge.Headers.ContentLength = FeedbackContract.MaximumRequestBytes + 1;
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/feedback") { Content = huge })
        using (var response = await client.SendAsync(request, token))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        // Sixteen screenshots of the full megabyte together are accepted.
        var full = Png(extra: GeneratedImageSanitizerTests.PngChunk("tEXt", new byte[FeedbackContract.MaximumScreenshotBytes - Png().Length - 12]));
        Assert.Equal(FeedbackContract.MaximumScreenshotBytes, full.Length);
        var (_, accepted) = await SubmitAsync(client, "Sixteen", [.. Enumerable.Repeat(full, 16)]);
        Assert.Equal(16, accepted.GetProperty("screenshots").GetArrayLength());
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback WHERE body <> 'Sixteen'"));
    }

    [PostgreSqlFact]
    public async Task AnAdministratorReviewsAgainstTheRevisionTheyReadAndTheSubmitterSeesOnlyTheStatus()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, _, admin) = await AccountsAsync(schema);
        await using var aliceApp = new DatabaseApplicationFactory(cs, alice);
        await using var adminApp = new DatabaseApplicationFactory(cs, admin);
        using var aliceClient = aliceApp.CreateClient();
        using var adminClient = adminApp.CreateClient();
        var (id, _) = await SubmitAsync(aliceClient, "The send button is hidden on phones.");

        async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, object request)
        {
            using var response = await adminClient.SendAsync(new HttpRequestMessage(method, path) { Content = JsonContent.Create(request) }, token);
            return (response.StatusCode, response.StatusCode == HttpStatusCode.NoContent ? default : await JsonAsync(response));
        }
        void Code((HttpStatusCode Status, JsonElement Body) result, HttpStatusCode status, string code)
        {
            Assert.Equal(status, result.Status);
            Assert.Equal(code, result.Body.GetProperty("code").GetString());
        }
        async Task<string> SubmitterStatus() =>
            (await aliceClient.GetFromJsonAsync<JsonElement>($"/api/feedback/{id}", token)).GetProperty("summary").GetProperty("status").GetString()!;

        // A User, even the submitter, cannot reach the review routes.
        using (var refused = await aliceClient.PostAsJsonAsync($"/api/admin/feedback/{id}/ready", new { direction = "Do it", expectedRevision = 1 }, token))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var noted = await Send(HttpMethod.Put, $"/api/admin/feedback/{id}/note", new { adminNote = "  Reproduced on Android.  ", expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.OK, noted.Status);
        Assert.Equal(2L, noted.Body.GetProperty("revision").GetInt64());
        Code(await Send(HttpMethod.Put, $"/api/admin/feedback/{id}/note", new { adminNote = "Stale", expectedRevision = 1 }), HttpStatusCode.Conflict, "revision_conflict");
        Code(await Send(HttpMethod.Put, $"/api/admin/feedback/{Guid.NewGuid()}/note", new { adminNote = "x", expectedRevision = 1 }), HttpStatusCode.NotFound, "not_found");
        // Without a provider, a message (which asks the curator) is refused; Mark ready and Decline are not.
        Code(await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/messages", new { text = "Look at this", expectedRevision = 2 }), HttpStatusCode.Conflict, "curation_not_configured");
        Code(await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/ready", new { direction = "   ", expectedRevision = 2 }), HttpStatusCode.BadRequest, "direction_required");
        Assert.Equal("received", await SubmitterStatus());

        var ready = await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/ready", new { direction = "Fix the mobile layout first.", expectedRevision = 2 });
        Assert.Equal(HttpStatusCode.OK, ready.Status);
        Assert.Equal("under_review", await SubmitterStatus());
        Code(await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/ready", new { direction = "Again", expectedRevision = 3 }), HttpStatusCode.Conflict, "review_closed");
        Code(await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/messages", new { text = "More", expectedRevision = 3 }), HttpStatusCode.Conflict, "curation_not_configured");
        var reopened = await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/reopen", new { expectedRevision = 3 });
        Assert.Equal(HttpStatusCode.OK, reopened.Status);
        Code(await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/reopen", new { expectedRevision = 4 }), HttpStatusCode.Conflict, "not_closed");
        var declined = await Send(HttpMethod.Post, $"/api/admin/feedback/{id}/decline", new { reason = "Works as designed.", expectedRevision = 4 });
        Assert.Equal(HttpStatusCode.OK, declined.Status);
        Assert.Equal("declined", await SubmitterStatus());

        // The submitter sees the status, never the note, the direction, the reason or who acted; the thread is not theirs.
        var seen = await aliceClient.GetFromJsonAsync<JsonElement>($"/api/feedback/{id}", token);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("adminNote").ValueKind);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("stateChangedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("summary").GetProperty("curation").ValueKind);
        Assert.DoesNotContain("Works as designed", seen.ToString(), StringComparison.Ordinal);
        using (var hidden = await aliceClient.GetAsync($"/api/admin/feedback/{id}/review", token)) Assert.Equal(HttpStatusCode.Forbidden, hidden.StatusCode);

        // The Administrator's thread records every event in order; each state change is audited.
        var review = await adminClient.GetFromJsonAsync<JsonElement>($"/api/admin/feedback/{id}/review", token);
        Assert.Equal(["ready", "reopened", "declined"], review.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("kind").GetString()));
        Assert.Equal("Works as designed.", review.GetProperty("declineReason").GetString());
        Assert.Equal(3L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM account_audit_events WHERE action='feedback.review' AND actor_user_id=@admin", ("admin", admin.Id)));
        Assert.Equal(1L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM account_audit_events WHERE action='feedback.note' AND actor_user_id=@admin", ("admin", admin.Id)));
        // The database holds the workflow's invariants on its own.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, "UPDATE feedback SET review_state='ready' WHERE id=@id", ("id", id)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, "UPDATE feedback SET resolution='done' WHERE id=@id", ("id", id)));
    }

    [PostgreSqlFact]
    public async Task ANonAdministratorsStoredScreenshotsAreBudgeted()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, _, admin) = await AccountsAsync(schema);
        await using var aliceApp = new DatabaseApplicationFactory(cs, alice);
        await using var adminApp = new DatabaseApplicationFactory(cs, admin);
        using var aliceClient = aliceApp.CreateClient();
        using var adminClient = adminApp.CreateClient();
        var png = Png(4, 4);
        // The budget counts each row's recorded length. So that this test does not write 256 MB, this private schema drops the
        // check that the recorded length equals the content's, and records full-size rows holding one byte.
        await ExecuteAsync(cs, """
            DO $drop$ DECLARE name text; BEGIN
                SELECT conname INTO name FROM pg_constraint WHERE conrelid = 'feedback_screenshots'::regclass AND contype = 'c'
                    AND pg_get_constraintdef(oid) LIKE '%octet_length(content)%';
                EXECUTE format('ALTER TABLE feedback_screenshots DROP CONSTRAINT %I', name);
            END $drop$;
            """);
        async Task Store(long total)
        {
            var rows = (int)Math.Ceiling(total / (double)FeedbackContract.MaximumScreenshotBytes);
            for (var start = 0; start < rows; start += 16)
                await ExecuteAsync(cs, """
                    INSERT INTO feedback (id, owner_user_id, category, body, created_at)
                    VALUES (@id, @alice, 'bug', 'Stored', clock_timestamp() - interval '1 day');
                    INSERT INTO feedback_screenshots (id, feedback_id, ordinal, width, height, byte_length, content)
                    SELECT gen_random_uuid(), @id, n, 1, 1,
                        least(@length, @total - (@start + n)::bigint * @length)::integer, '\x00' FROM generate_series(0, least(15, @rows - @start - 1)) n;
                    """, ("id", Guid.NewGuid()), ("alice", alice.Id), ("length", (long)FeedbackContract.MaximumScreenshotBytes),
                    ("total", total), ("start", start), ("rows", rows));
        }
        // Exactly the budget, with this screenshot: accepted.
        await Store(FeedbackContract.ScreenshotBudgetBytes - png.Length);
        var (accepted, _) = await SubmitAsync(aliceClient, "At the budget", png);
        Assert.Equal(FeedbackContract.ScreenshotBudgetBytes, await ScalarAsync<long>(cs,
            "SELECT sum(s.byte_length) FROM feedback_screenshots s JOIN feedback f ON f.id=s.feedback_id WHERE f.owner_user_id=@alice", ("alice", alice.Id)));
        // One byte more is refused with its reason, and nothing is stored.
        using (var response = await aliceClient.PostAsync("/api/feedback", Form("bug", "Over the budget", null, png), token))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            var refused = await JsonAsync(response);
            Assert.Equal("screenshot_storage_full", refused.GetProperty("code").GetString());
            Assert.Contains("256 MB", refused.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback WHERE body = 'Over the budget'"));
        // Text alone still goes through, and an Administrator is exempt.
        await SubmitAsync(aliceClient, "Without screenshots");
        await ExecuteAsync(cs, "UPDATE feedback SET owner_user_id=@admin WHERE owner_user_id=@alice AND body = 'Stored'", ("admin", admin.Id), ("alice", alice.Id));
        await SubmitAsync(adminClient, "An Administrator's own", png);
        Assert.NotEqual(Guid.Empty, accepted);
    }

    [PostgreSqlFact]
    public async Task EachAccountMaySendTenSubmissionsInTenMinutes()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, bob, _) = await AccountsAsync(schema);
        await using var aliceApp = new DatabaseApplicationFactory(cs, alice);
        await using var bobApp = new DatabaseApplicationFactory(cs, bob);
        using var aliceClient = aliceApp.CreateClient();
        using var bobClient = bobApp.CreateClient();
        // Concurrent submissions cannot pass the limit together: the per-account lock serializes the count.
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            using var response = await aliceClient.PostAsync("/api/feedback", Form("other", $"Report {index}"), token);
            return (response.StatusCode, RetryAfter: response.Headers.RetryAfter?.Delta);
        }));
        Assert.Equal(10, results.Count(result => result.StatusCode == HttpStatusCode.Created));
        var limited = results.Where(result => result.StatusCode == HttpStatusCode.TooManyRequests).ToArray();
        Assert.Equal(2, limited.Length);
        Assert.All(limited, result => Assert.InRange(result.RetryAfter!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10)));
        // Another account has its own allowance.
        await SubmitAsync(bobClient, "Mine");
        // Once the oldest leaves the window, one more is accepted.
        await ExecuteAsync(cs, """
            UPDATE feedback SET created_at = clock_timestamp() - interval '11 minutes'
            WHERE id = (SELECT id FROM feedback WHERE owner_user_id=@alice ORDER BY created_at LIMIT 1)
            """, ("alice", alice.Id));
        await SubmitAsync(aliceClient, "After the window");
        using var again = await aliceClient.PostAsync("/api/feedback", Form("other", "Too soon"), token);
        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
        Assert.Equal("feedback_rate_limited", (await JsonAsync(again)).GetProperty("code").GetString());
    }

    // Account deletion's last database step (AccountPurge.DeleteAccountRowAsync): the account row, deleted in its own owner
    // transaction as the serving role. The cascade removes its feedback and screenshots; another account's duplicate of it
    // stays a duplicate without its link, and an Administrator's status record survives the Administrator.
    // AccountPurge.DeleteAccountRowAsync's statements, without its phase update.
    private const string PurgeAccountRowSql = """
        DELETE FROM provider_defaults WHERE owner_user_id=@owner;
        DELETE FROM companion_device_calls WHERE owner_user_id=@owner;
        DELETE FROM conversation_node_state WHERE owner_user_id=@owner;
        DELETE FROM exec_jobs WHERE owner_user_id=@owner;
        DELETE FROM cron_jobs WHERE owner_user_id=@owner;
        DELETE FROM channel_connection_maintenance WHERE owner_user_id=@owner;
        DELETE FROM user_execution_runtimes WHERE owner_user_id=@owner AND state='stopped';
        DELETE FROM users WHERE id=@owner AND state='deleting';
        """;

    [PostgreSqlFact]
    public async Task DeletingAnAccountDeletesItsFeedbackAndItsPlaceInTheOverview()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var (cs, alice, bob, admin) = await AccountsAsync(schema);
        await using var aliceApp = new DatabaseApplicationFactory(cs, alice);
        await using var bobApp = new DatabaseApplicationFactory(cs, bob);
        await using var adminApp = new DatabaseApplicationFactory(cs, admin);
        using var aliceClient = aliceApp.CreateClient();
        using var bobClient = bobApp.CreateClient();
        using var adminClient = adminApp.CreateClient();
        var (original, _) = await SubmitAsync(aliceClient, "Original", Png(), Png(2, 2));
        var (second, _) = await SubmitAsync(aliceClient, "Second");
        var (other, _) = await SubmitAsync(bobClient, "Other");
        using (var ready = await adminClient.PostAsJsonAsync($"/api/admin/feedback/{other}/ready", new { direction = "Plan it.", expectedRevision = 1 }, token))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        // Alice's and Bob's in one topic, as the curator would place them, with a history: version 1 written from Bob's alone,
        // version 2 from both (one finding each and one shared). Alice's second is alone in another topic with a split's copy
        // of it in a third (whose members do not include it, but whose findings cite it).
        static string Content(string title, params (string Text, Guid[] Ids)[] findings) => new JsonObject
        {
            ["title"] = title,
            ["description"] = title + " described",
            ["category"] = "bug",
            ["areas"] = new JsonArray("Chat"),
            ["severity"] = "medium",
            ["impact"] = "high",
            ["size"] = "S",
            ["findings"] = new JsonArray(findings.Select(finding => (JsonNode)new JsonObject
            {
                ["text"] = finding.Text,
                ["feedbackIds"] = new JsonArray(finding.Ids.Select(id => (JsonNode)id.ToString()).ToArray()),
                ["sources"] = new JsonArray(),
                ["links"] = new JsonArray(),
            }).ToArray()),
        }.ToJsonString();
        var (topic, alone, copy) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO feedback_topics (id, current_version) VALUES (@topic, 2), (@alone, 1), (@copy, 1);
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin) VALUES
                (@topic, 1, @v1::jsonb, ARRAY[@b], 'created'), (@topic, 2, @v2::jsonb, ARRAY[@a, @b], 'joined'),
                (@alone, 1, @v3::jsonb, ARRAY[@s], 'created'), (@copy, 1, @v3::jsonb, ARRAY[]::uuid[], 'split');
            INSERT INTO feedback_topic_members (feedback_id, topic_id) VALUES (@a, @topic), (@b, @topic), (@s, @alone);
            INSERT INTO feedback_review_messages (id, feedback_id, sequence, kind, body) VALUES (gen_random_uuid(), @a, 1, 'administrator', 'Hi');
            """, ("topic", topic), ("alone", alone), ("copy", copy), ("a", original), ("b", other), ("s", second),
            ("v1", Content("Bob's", ("Bob saw it", [other]))),
            ("v2", Content("Alice's and Bob's", ("Alice's secret detail", [original]), ("Bob saw it", [other]), ("Both saw it", [original, other]))),
            ("v3", Content("Alice's second", ("Alice's second detail", [second]))));

        await ExecuteAsync(cs, "UPDATE users SET state='deleting' WHERE id=@id", ("id", alice.Id));
        await ExecuteAsAsync(schema.RuntimeConnectionString, alice.Id,
            PurgeAccountRowSql, ("owner", alice.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users WHERE id=@id", ("id", alice.Id)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback WHERE owner_user_id=@id", ("id", alice.Id)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback_screenshots"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback_review_messages WHERE feedback_id=@id", ("id", original)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback_review_messages WHERE feedback_id=@id", ("id", other)));
        // Text derived from Alice's feedback is gone from every topic version, also from earlier ones and from a split's copy;
        // what is attributed to Bob alone stays, and a version Bob's feedback alone wrote is untouched.
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback_topic_versions WHERE content::text LIKE '%Alice%'"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Content("Bob's", ("Bob saw it", [other]))), JsonNode.Parse(
            await ScalarAsync<string>(cs, "SELECT content::text FROM feedback_topic_versions WHERE topic_id=@topic AND version=1", ("topic", topic)))));
        var redacted = JsonNode.Parse(
            await ScalarAsync<string>(cs, "SELECT content::text FROM feedback_topic_versions WHERE topic_id=@topic AND version=2", ("topic", topic)))!;
        Assert.StartsWith("Redacted:", redacted["title"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("Bob saw it", Assert.Single(redacted["findings"]!.AsArray())!["text"]!.GetValue<string>());
        Assert.Equal("medium", redacted["severity"]!.GetValue<string>());
        Assert.Equal(2L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM feedback_topic_versions WHERE topic_id IN (@alone, @copy) AND content->>'title' LIKE 'Redacted:%' AND content->'findings' = '[]'::jsonb",
            ("alone", alone), ("copy", copy)));
        // The topic keeps the other member, and is stale (its version was written from both) until it is rewritten; the
        // topic left without members is retired, as Decline retires one.
        Assert.True(await ScalarAsync<bool>(cs, "SELECT retired_at IS NOT NULL FROM feedback_topics WHERE id=@id", ("id", alone)));
        var overview = await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback/topics", token);
        Assert.Equal(new[] { topic, copy }.Order(), overview.GetProperty("topics").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Order());
        var listed = Assert.Single(overview.GetProperty("topics").EnumerateArray(), item => item.GetProperty("id").GetGuid() == topic);
        Assert.Equal(other, Assert.Single(listed.GetProperty("members").EnumerateArray()).GetProperty("feedbackId").GetGuid());
        Assert.True(listed.GetProperty("stale").GetBoolean());

        await ExecuteAsync(cs, "UPDATE users SET state='deleting' WHERE id=@id", ("id", admin.Id));
        await ExecuteAsAsync(schema.RuntimeConnectionString, admin.Id,
            PurgeAccountRowSql, ("owner", admin.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users WHERE id=@id", ("id", admin.Id)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT state_changed_by IS NULL AND review_state='ready' FROM feedback WHERE id=@id", ("id", other)));
    }
}
