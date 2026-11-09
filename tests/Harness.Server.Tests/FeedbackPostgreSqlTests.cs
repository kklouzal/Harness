using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.FeedbackContractTests;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Feedback through the API and the database (docs/design/feedback.md): ownership and Administrator access under row-level
// security, the submission limits, status changes and duplicate links, the per-account rate limit and account deletion.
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
        Assert.Equal("new", created.GetProperty("summary").GetProperty("status").GetString());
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
        // Nobody but an Administrator changes a status, not even the submitter; and no owner deletes a row.
        Assert.Equal(0, await ExecuteAsAsync(cs, bob.Id, "UPDATE feedback SET status='done'"));
        Assert.Equal(0, await ExecuteAsAsync(cs, alice.Id, "UPDATE feedback SET status='done'"));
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
        Assert.Equal(1, all.GetProperty("newCount").GetInt32());
        Assert.Equal(1, (await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback/summary", token)).GetProperty("newCount").GetInt32());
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
        Assert.Single((await adminClient.GetFromJsonAsync<JsonElement>("/api/admin/feedback?category=enhancement&status=new", token))
            .GetProperty("items").EnumerateArray());
        using (var invalid = await adminClient.GetAsync("/api/admin/feedback?status=closed", token))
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
    public async Task AnAdministratorChangesStatusAndLinksDuplicatesAgainstTheRevisionTheyRead()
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
        var (original, _) = await SubmitAsync(aliceClient, "The send button is hidden on phones.");
        var (copy, _) = await SubmitAsync(bobClient, "Can't find send on mobile.");
        var (third, _) = await SubmitAsync(bobClient, "Also this.");

        async Task<(HttpStatusCode Status, JsonElement Body)> Put(HttpClient client, Guid id, object request)
        {
            using var response = await client.PutAsJsonAsync($"/api/admin/feedback/{id}", request, token);
            return (response.StatusCode, await JsonAsync(response));
        }
        void Code((HttpStatusCode Status, JsonElement Body) result, HttpStatusCode status, string code)
        {
            Assert.Equal(status, result.Status);
            Assert.Equal(code, result.Body.GetProperty("code").GetString());
        }

        // A User, even the submitter, cannot reach the route.
        using (var refused = await aliceClient.PutAsJsonAsync($"/api/admin/feedback/{original}",
            new { status = "done", expectedRevision = 1 }, token))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var triaged = await Put(adminClient, original, new { status = "triaged", adminNote = "  Reproduced on Android.  ", expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.OK, triaged.Status);
        Assert.Equal("Reproduced on Android.", triaged.Body.GetProperty("adminNote").GetString());
        Assert.Equal("Ada Admin", triaged.Body.GetProperty("statusChangedBy").GetString());
        Assert.Equal(2L, triaged.Body.GetProperty("summary").GetProperty("revision").GetInt64());
        Code(await Put(adminClient, original, new { status = "planned", expectedRevision = 1 }), HttpStatusCode.Conflict, "revision_conflict");
        Code(await Put(adminClient, original, new { status = "closed", expectedRevision = 2 }), HttpStatusCode.BadRequest, "invalid_status");
        Code(await Put(adminClient, Guid.NewGuid(), new { status = "done", expectedRevision = 1 }), HttpStatusCode.NotFound, "not_found");

        Code(await Put(adminClient, copy, new { status = "duplicate", expectedRevision = 1 }), HttpStatusCode.BadRequest, "duplicate_target_required");
        Code(await Put(adminClient, copy, new { status = "duplicate", duplicateOf = copy, expectedRevision = 1 }), HttpStatusCode.BadRequest, "duplicate_target_self");
        Code(await Put(adminClient, copy, new { status = "duplicate", duplicateOf = Guid.NewGuid(), expectedRevision = 1 }), HttpStatusCode.BadRequest, "duplicate_target_missing");
        Code(await Put(adminClient, copy, new { status = "triaged", duplicateOf = original, expectedRevision = 1 }), HttpStatusCode.BadRequest, "duplicate_target_unexpected");
        var linked = await Put(adminClient, copy, new { status = "duplicate", duplicateOf = original, expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.OK, linked.Status);
        Assert.Equal(original, linked.Body.GetProperty("summary").GetProperty("duplicateOf").GetGuid());
        // No chains, so no cycles: the original cannot now point at its duplicate, nor a third at the duplicate.
        Code(await Put(adminClient, third, new { status = "duplicate", duplicateOf = copy, expectedRevision = 1 }), HttpStatusCode.BadRequest, "duplicate_target_is_duplicate");
        Code(await Put(adminClient, original, new { status = "duplicate", duplicateOf = copy, expectedRevision = 2 }), HttpStatusCode.BadRequest, "duplicate_target_is_duplicate");

        // The submitter sees the status, not the note, the link or who changed it.
        var seen = await bobClient.GetFromJsonAsync<JsonElement>($"/api/feedback/{copy}", token);
        Assert.Equal("duplicate", seen.GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("summary").GetProperty("duplicateOf").ValueKind);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("adminNote").ValueKind);
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("statusChangedBy").ValueKind);
        // Leaving duplicate clears the link; the change is audited.
        var reopened = await Put(adminClient, copy, new { status = "new", expectedRevision = 2 });
        Assert.Equal(JsonValueKind.Null, reopened.Body.GetProperty("summary").GetProperty("duplicateOf").ValueKind);
        Assert.Equal(3L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM account_audit_events WHERE action='feedback.update' AND actor_user_id=@admin", ("admin", admin.Id)));
        // The database holds the link rule on its own.
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs, "UPDATE feedback SET duplicate_of=@id WHERE id=@id", ("id", third)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
            "UPDATE feedback SET status='done', duplicate_of=@original WHERE id=@id", ("id", third), ("original", original)));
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
    public async Task DeletingAnAccountDeletesItsFeedbackAndUnlinksDuplicatesOfIt()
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
        var (copy, _) = await SubmitAsync(bobClient, "Copy");
        using (var linked = await adminClient.PutAsJsonAsync($"/api/admin/feedback/{copy}",
            new { status = "duplicate", duplicateOf = original, expectedRevision = 1 }, token))
            Assert.Equal(HttpStatusCode.OK, linked.StatusCode);

        await ExecuteAsync(cs, "UPDATE users SET state='deleting' WHERE id=@id", ("id", alice.Id));
        await ExecuteAsAsync(schema.RuntimeConnectionString, alice.Id,
            PurgeAccountRowSql, ("owner", alice.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users WHERE id=@id", ("id", alice.Id)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback WHERE owner_user_id=@id", ("id", alice.Id)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback_screenshots"));
        Assert.True(await ScalarAsync<bool>(cs,
            "SELECT status='duplicate' AND duplicate_of IS NULL AND status_changed_by=@admin FROM feedback WHERE id=@copy",
            ("copy", copy), ("admin", admin.Id)));
        // The orphaned duplicate's note can still be edited without choosing a new original.
        using (var noted = await adminClient.PutAsJsonAsync($"/api/admin/feedback/{copy}",
            new { status = "duplicate", adminNote = "Original was deleted.", expectedRevision = 2 }, token))
            Assert.Equal(HttpStatusCode.OK, noted.StatusCode);

        await ExecuteAsync(cs, "UPDATE users SET state='deleting' WHERE id=@id", ("id", admin.Id));
        await ExecuteAsAsync(schema.RuntimeConnectionString, admin.Id,
            PurgeAccountRowSql, ("owner", admin.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users WHERE id=@id", ("id", admin.Id)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT status_changed_by IS NULL AND status='duplicate' FROM feedback WHERE id=@copy", ("copy", copy)));
    }
}
