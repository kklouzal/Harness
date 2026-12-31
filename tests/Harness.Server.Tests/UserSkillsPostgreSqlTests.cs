using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Skills the owner writes (origin 'user', schema 27) and skills attached to a message: the Library routes, the
/// inactivity sweep and learning leaving them alone, Keep, and attachments carried by turns, the server queue,
/// steering and edit-and-resend.
/// </summary>
public sealed class UserSkillsPostgreSqlTests
{
    private static readonly object Document = new
    {
        title = "Rotate the build logs",
        summary = "Keeps the build disk from filling up.",
        useWhen = "The build disk passes 80 percent.",
        requires = Array.Empty<string>(),
        procedure = new[] { "Run `logrotate -f /etc/logrotate.conf`.", "Check `df -h`." },
        avoid = new[] { "Deleting logs a build still writes." },
        verify = new[] { "Disk use is below 70 percent." },
        capabilityRequirements = Array.Empty<string>()
    };

    [PostgreSqlFact]
    public async Task OwnSkillsAreWrittenRevisedRetiredRestoredAndDeletedOnlyByTheirOwner()
    {
        await using var fixture = await Fixture.CreateAsync("user-skills-routes");
        await using var stranger = await Fixture.CreateAsync("user-skills-stranger");
        var client = fixture.Client;

        // The same rules as a learned skill, named by the part they concern.
        using (var invalid = await client.PostAsJsonAsync("/api/skills", new
        {
            document = new
            {
                title = "",
                summary = "s",
                useWhen = "u",
                requires = Array.Empty<string>(),
                procedure = new[] { "p" },
                avoid = Array.Empty<string>(),
                verify = new[] { "v" },
                capabilityRequirements = Array.Empty<string>()
            }
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("$.title", (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString());
        }
        // Up to 64 KiB of text, in letters of three bytes here; one byte more is refused.
        var full = SkillFormsTests.Sized(65_536);
        foreach (var (document, status) in new[] { (full, HttpStatusCode.Created),
            (full with { Procedure = [.. full.Procedure[..^1], full.Procedure[^1] + "z"] }, HttpStatusCode.BadRequest) })
        {
            using var response = await client.PostAsJsonAsync("/api/skills", new { document });
            Assert.Equal(status, response.StatusCode);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (status == HttpStatusCode.BadRequest) Assert.Contains("64 KiB", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
            else Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/skills/{answer.GetProperty("id").GetGuid()}")).StatusCode);
        }
        var id = await CreateAsync(client);
        Assert.Equal("user:user_authored:active:true", await Text(fixture.ConnectionString, """
            SELECT s.origin || ':' || r.validation || ':' || s.status || ':' || (s.agent_id IS NULL)::text
            FROM skills s JOIN skill_revisions r ON r.skill_id=s.id WHERE s.id=@id
            """, id));

        // Mine lists it with no removal date; Learned does not list it; both totals come with either tab.
        var mine = await client.GetFromJsonAsync<JsonElement>("/api/skills?origin=user");
        var row = Assert.Single(mine.GetProperty("skills").EnumerateArray());
        Assert.Equal(("user", JsonValueKind.Null), (row.GetProperty("origin").GetString(), row.GetProperty("expiresAt").ValueKind));
        Assert.Equal((1, 0), (mine.GetProperty("originCounts").GetProperty("user").GetInt32(), mine.GetProperty("originCounts").GetProperty("learned").GetInt32()));
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/skills?origin=learned")).GetProperty("skills").EnumerateArray());
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/skills/{id}");
        Assert.Equal(("user", "user_authored"), (detail.GetProperty("origin").GetString(), detail.GetProperty("validation").GetString()));
        // The list says what one delivery occupies of the run's window: exactly the delivered text's bytes.
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(SkillContextSession.Render(new StoredSkill(id, 1, "", SkillContractTests.Example,
            detail.GetProperty("body").GetString()!, "user_authored"))), row.GetProperty("deliveredBytes").GetInt32());

        // Editing saves a new revision from the one the editor started at; a stale one is refused, the same text saves nothing.
        var revised = new { document = Revised("Rotate and compress the build logs"), expectedRevision = 1 };
        using (var save = await client.PutAsJsonAsync($"/api/skills/{id}", revised))
            Assert.Equal(2, (await save.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt32());
        await ConflictAsync(client.PutAsJsonAsync($"/api/skills/{id}", revised), "skill_revision_conflict");
        using (var same = await client.PutAsJsonAsync($"/api/skills/{id}", revised with { expectedRevision = 2 }))
            Assert.False((await same.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("changed").GetBoolean());
        Assert.Equal("1:true,2:false", await Text(fixture.ConnectionString,
            "SELECT string_agg(revision || ':' || (superseded_at IS NOT NULL)::text, ',' ORDER BY revision) FROM skill_revisions WHERE skill_id=@id", id));

        // Another owner can neither read, change, keep, restore nor attach it.
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.GetAsync($"/api/skills/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PutAsJsonAsync($"/api/skills/{id}", revised with { expectedRevision = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PostAsync($"/api/skills/{id}/keep", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await stranger.Client.PostAsync($"/api/skills/{id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.DeleteAsync($"/api/skills/{id}")).StatusCode);
        await ConflictAsync(stranger.Client.PostAsJsonAsync($"/api/conversations/{stranger.Conversation.Id}/turns",
            new { content = "Use theirs", requestId = "stranger-1", skillIds = new[] { id } }), "skill_unavailable");
        Assert.Empty((await stranger.Client.GetFromJsonAsync<JsonElement>("/api/skills?attachable=true")).GetProperty("skills").EnumerateArray());

        // Retire: not attachable, not editable; Restore brings back its latest revision; Delete removes it.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/skills/{id}/retire", null)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/skills?attachable=true")).GetProperty("skills").EnumerateArray());
        await ConflictAsync(client.PutAsJsonAsync($"/api/skills/{id}", revised with { expectedRevision = 2 }), "skill_revision_conflict");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/skills/{id}/restore", null)).StatusCode);
        Assert.Equal("active:2", await Text(fixture.ConnectionString, "SELECT status || ':' || active_revision FROM skills WHERE id=@id", id));
        Assert.Single((await client.GetFromJsonAsync<JsonElement>("/api/skills?attachable=true")).GetProperty("skills").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/skills/{id}")).StatusCode);
        Assert.Equal(0L, await Scalar<long>(fixture.ConnectionString, "SELECT count(*) FROM skills WHERE id=@id", id));
    }

    [PostgreSqlFact]
    public async Task OfTwoEditsSavedAtOnceTheSecondIsAConflict()
    {
        await using var fixture = await Fixture.CreateAsync("user-skills-concurrent");
        var id = await CreateAsync(fixture.Client);
        await using var holder = new NpgsqlConnection(fixture.ConnectionString);
        await holder.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using (var fence = new NpgsqlCommand("SELECT 1 FROM skills WHERE id=@id FOR UPDATE", holder, hold))
        { fence.Parameters.AddWithValue("id", id); await fence.ExecuteScalarAsync(); }
        Task<HttpResponseMessage> SaveAsync(string title) => fixture.Client.PutAsJsonAsync($"/api/skills/{id}", new { document = Revised(title), expectedRevision = 1 });
        var saves = new[] { SaveAsync("Rotate the build logs"), SaveAsync("Compress the build logs") };
        await PostgresTestSupport.WaitForLockWaitersAsync(fixture.ConnectionString, holder.ProcessID, saves.Length, TestContext.Current.CancellationToken);
        await hold.CommitAsync();
        var responses = await Task.WhenAll(saves);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(response => response.StatusCode).Order());
        foreach (var response in responses) response.Dispose();
        Assert.Equal(2L, await Scalar<long>(fixture.ConnectionString, "SELECT count(*) FROM skill_revisions WHERE skill_id=@id", id));
    }

    [PostgreSqlFact]
    public async Task KeepCopiesALearnedSkillOnceAndOwnSkillsOutliveTheSweepWhileLearningCannotTouchThem()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"user-skills-keep-{Guid.NewGuid():N}", "Keep"));
        var ct = TestContext.Current.CancellationToken;
        var (agent, conversation, message) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string evidence = "List zebra archive members before extraction; all extracted paths remained beneath the destination.";
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await Execute(connection, """
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'skills','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill source');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user',@content);
                """, ("agent", agent), ("owner", owner.Id), ("conversation", conversation), ("message", message), ("content", evidence));
            var store = new SkillStore(cs);
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            StoredSkill learned;
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                learned = (await store.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example,
                    [new SkillSourceProof("message", message, SkillContract.HashContent(evidence))], false, ct))!;
                await transaction.CommitAsync(ct);
            }

            // Keep makes one copy of the learned text; keeping again names that copy.
            var kept = Assert.IsType<(Guid Id, bool Created)>(await store.KeepAsync(owner.Id, learned.Id, ct));
            Assert.True(kept.Created);
            Assert.Equal<(Guid, bool)?>((kept.Id, false), await store.KeepAsync(owner.Id, learned.Id, ct));
            Assert.Null(await store.KeepAsync(owner.Id, kept.Id, ct));
            Assert.Null(await store.KeepAsync(Guid.NewGuid(), learned.Id, ct));
            Assert.Equal(learned.Body, await Text(cs, "SELECT body FROM skill_revisions WHERE skill_id=@id", kept.Id));
            var written = await store.CreateUserSkillAsync(owner.Id, SkillContractTests.Example with { Title = "Zebra archive checklist", Summary = "Mine." }, ct);

            // Learning neither sees nor revises them.
            Assert.Equal([learned.Id], (await store.SearchForLearningAsync(owner.Id, agent, "zebra archive", ct)).Select(skill => skill.Id));
            await using (var refine = await connection.BeginTransactionAsync(ct))
            {
                Assert.Null(await store.PublishAsync(connection, refine, owner.Id, agent, SkillContractTests.Example with { Summary = "Changed by learning." },
                    [new SkillSourceProof("message", message, SkillContract.HashContent(evidence))], false, ct, written.Id, 1));
                await refine.RollbackAsync(ct);
            }

            // 200 days without use: the sweep removes the learned skill and leaves both of the owner's.
            await Execute(connection, "UPDATE skills SET activated_at=clock_timestamp()-interval '200 days',last_used_at=NULL WHERE owner_user_id=@owner", ("owner", owner.Id));
            Assert.Equal(1, await store.RetireInactiveAsync(ct));
            Assert.Equal(2L, await Scalar<long>(cs, "SELECT count(*) FROM skills WHERE owner_user_id=@id AND origin='user'", owner.Id));
            Assert.Equal(0L, await Scalar<long>(cs, "SELECT count(*) FROM skills WHERE id=@id", learned.Id));
            // Automatic selection still picks them in Active mode, however long unused.
            Assert.Contains(written.Id, (await store.LookupAsync(owner.Id, agent, "zebra archive", ct)).Select(skill => skill.Id));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task AttachedSkillsTravelWithTurnsTheQueueSteeringAndEditAndResend()
    {
        await using var fixture = await Fixture.CreateAsync("user-skills-attach");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var a = await CreateAsync(client, "Skill A");
        var b = await CreateAsync(client, "Skill B");
        var c = await CreateAsync(client, "Skill C");
        var d = await CreateAsync(client, "Skill D");

        // A turn carries its skills; the response, the transcript and the live state show them in order.
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
            new { content = "Too many", requestId = "many", skillIds = new[] { a, b, c, d } }), "skill_unavailable");
        Guid first;
        using (var turn = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "Start", requestId = "turn-1", skillIds = new[] { b, a } }))
        {
            var body = await turn.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(turn.StatusCode == HttpStatusCode.Accepted, body.ToString());
            Assert.Equal(["Skill B", "Skill A"], body.GetProperty("message").GetProperty("skills").EnumerateArray().Select(skill => skill.GetProperty("title").GetString()!));
            first = body.GetProperty("run").GetProperty("id").GetGuid();
        }
        // A replay with other skills is not the same request.
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
            new { content = "Start", requestId = "turn-1", skillIds = new[] { a } }), "skill_unavailable");
        var listed = await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/messages");
        Assert.Equal(["user"], listed.EnumerateArray().Where(m => m.TryGetProperty("skills", out _)).Select(m => m.GetProperty("role").GetString()!));
        var state = await fixture.LiveStateAsync();
        Assert.Equal(2, state.GetProperty("messages")[0].GetProperty("skills").GetArrayLength());

        // Queued behind the run, the entry shows its skills; the run's end makes it a turn that carries them.
        await fixture.SetRunningAsync(first);
        string originalVersion;
        using (var queued = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = "Then this", requestId = "queue-1", skillIds = new[] { c } }))
        {
            var body = await queued.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("queued", body.GetProperty("disposition").GetString());
            Assert.Equal(c, Assert.Single(body.GetProperty("entry").GetProperty("skills").EnumerateArray()).GetProperty("id").GetGuid());
            originalVersion = body.GetProperty("entry").GetProperty("queueVersion").GetString()!;
        }
        // A queued entry's skills can be replaced.
        var entry = await Scalar<Guid>(cs, "SELECT id FROM run_steering_requests WHERE conversation_id=@id AND request_id='queue-1'", conversation.Id);
        var path = $"/api/conversations/{conversation.Id}/queue/{entry}?expectedQueueVersion={originalVersion}";
        using (var edit = await client.PutAsJsonAsync(path, new { content = "Then this", skillIds = new[] { c, d } }))
            Assert.Equal(2, (await edit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("skills").GetArrayLength());
        await ConflictAsync(client.PutAsJsonAsync(path, new { content = "Stale change" }), "queue_entry_changed");
        await ConflictAsync(client.PostAsJsonAsync($"/api/runs/{first}/steer",
            new { content = "Then this", requestId = "queue-1", expectedQueueVersion = originalVersion }), "queue_entry_changed");
        await Run(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", first);
        var second = await Scalar<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal($"{c},{d}", await AttachedAsync(cs, second));

        // Steering at a tool boundary: the steering request's skills join the run's input message after its own.
        await fixture.SetRunningAsync(second);
        using (var queued = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = "Also this", requestId = "queue-2", skillIds = new[] { a } }))
            Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        using (var steer = await client.PostAsJsonAsync($"/api/runs/{second}/steer", new { content = "Also this", requestId = "queue-2" }))
            Assert.Equal("pending", (await steer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString());
        var claim = new RunWorker.RunClaim(second, fixture.Owner, conversation.Id, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
            null, "model", null, TimeSpan.FromSeconds(30));
        Assert.NotNull(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, TestContext.Current.CancellationToken));
        Assert.Equal($"{c},{d},{a}", await AttachedAsync(cs, second));
        // Steering sent directly (a message the web had not yet queued) carries its own skills the same way.
        await ConflictAsync(client.PostAsJsonAsync($"/api/runs/{second}/steer",
            new { content = "Unknown skill", requestId = "steer-0", skillIds = new[] { Guid.NewGuid() } }), "skill_unavailable");
        using (var steer = await client.PostAsJsonAsync($"/api/runs/{second}/steer", new { content = "And this", requestId = "steer-1", skillIds = new[] { b } }))
            Assert.Equal("pending", (await steer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString());
        Assert.NotNull(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, TestContext.Current.CancellationToken));
        Assert.Equal($"{c},{d},{a},{b}", await AttachedAsync(cs, second));
        await using (var scope = await OwnerDb.ScopeAsync(cs, fixture.Owner, TestContext.Current.CancellationToken))
            Assert.Equal([c, d, a, b], (await SkillStore.AttachedForRunAsync(scope.Connection, fixture.Owner, second, TestContext.Current.CancellationToken))
                .Select(skill => skill.Id));

        // Edit and resend: the new message carries the skills the edit sends, not the old message's.
        await Run(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", second);
        using (var edited = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/edit-turn",
                   new { runId = first, content = "Start again", requestId = "edit-1", skillIds = new[] { d } }))
        {
            var body = await edited.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(edited.StatusCode == HttpStatusCode.Accepted, body.ToString());
            Assert.Equal($"{d}", await AttachedAsync(cs, body.GetProperty("run").GetProperty("id").GetGuid()));
        }

        // A skill retired meanwhile cannot be attached, and the refusal names it; one deleted leaves the messages that
        // carried it and is refused as a skill that no longer exists (no title is left to name).
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/skills/{b}/retire", null)).StatusCode);
        await Run(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id);
        var refused = await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
            new { content = "Retired", requestId = "retired", skillIds = new[] { b } }), "skill_unavailable");
        Assert.Equal("“Skill B” can no longer be attached (retired or deleted in the Skill Library). Remove it and send again.",
            refused.GetProperty("error").GetString());
        Assert.Equal((b, "Skill B"), Unavailable(refused).Single());
        // The transcript's chip of the retired skill says it can no longer be attached; the others still can.
        var chips = (await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/messages")).EnumerateArray()
            .Where(m => m.TryGetProperty("skills", out _)).SelectMany(m => m.GetProperty("skills").EnumerateArray())
            .Select(chip => (chip.GetProperty("id").GetGuid(), chip.GetProperty("attachable").GetBoolean())).ToArray();
        Assert.Contains((b, false), chips);
        Assert.DoesNotContain((b, true), chips);
        Assert.Contains((a, true), chips);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/skills/{a}")).StatusCode);
        Assert.Equal($"{b}", await AttachedAsync(cs, first));
        // Every path names them: the queue (behind a run), Steer, and a deleted one with no title.
        var third = await Scalar<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id ORDER BY created_at DESC LIMIT 1", conversation.Id);
        await fixture.SetRunningAsync(third);
        refused = await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
            new { content = "Queued with both", requestId = "queue-refused", skillIds = new[] { b, a } }), "skill_unavailable");
        Assert.Equal("“Skill B” and a skill that was deleted can no longer be attached (retired or deleted in the Skill Library). Remove them and send again.",
            refused.GetProperty("error").GetString());
        Assert.Equal([(b, (string?)"Skill B"), (a, null)], Unavailable(refused));
        refused = await ConflictAsync(client.PostAsJsonAsync($"/api/runs/{third}/steer",
            new { content = "Steer with it", requestId = "steer-refused", skillIds = new[] { b } }), "skill_unavailable");
        Assert.Equal((b, "Skill B"), Unavailable(refused).Single());
    }

    // A lost response's retry is the same request when it sends what the original sent, whatever joined or left the
    // message since: steering adds its skills to the run's message, and deleting a skill removes its attachment.
    [PostgreSqlFact]
    public async Task AReplayIsComparedWithTheSkillsItSentNotWithWhatJoinedOrLeftTheMessage()
    {
        await using var fixture = await Fixture.CreateAsync("user-skills-replay");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var a = await CreateAsync(client, "Skill A");
        var b = await CreateAsync(client, "Skill B");
        var c = await CreateAsync(client, "Skill C");
        var d = await CreateAsync(client, "Skill D");
        var turnsPath = $"/api/conversations/{conversation.Id}/turns";
        async Task<Guid> AcceptedRunAsync(Task<HttpResponseMessage> request)
        {
            using var response = await request;
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, body.ToString());
            return body.GetProperty("run").GetProperty("id").GetGuid();
        }
        async Task SteerAndDeliverAsync(Guid run, string requestId, Guid skill)
        {
            await fixture.SetRunningAsync(run);
            using (var steer = await client.PostAsJsonAsync($"/api/runs/{run}/steer", new { content = "More", requestId, skillIds = new[] { skill } }))
                Assert.Equal("pending", (await steer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString());
            var claim = new RunWorker.RunClaim(run, fixture.Owner, conversation.Id, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                null, "model", null, TimeSpan.FromSeconds(30));
            Assert.NotNull(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, TestContext.Current.CancellationToken));
        }

        var first = await AcceptedRunAsync(client.PostAsJsonAsync(turnsPath, new { content = "Start", requestId = "turn-1", skillIds = new[] { a, b } }));
        await SteerAndDeliverAsync(first, "steer-1", c);
        Assert.Equal($"{a},{b},{c}", await AttachedAsync(cs, first));
        // Steering joined a skill: the retry is still the same request.
        Assert.Equal(first, await AcceptedRunAsync(client.PostAsJsonAsync(turnsPath, new { content = "Start", requestId = "turn-1", skillIds = new[] { a, b } })));
        // One of the skills it sent was deleted since: still the same request (its retry sends the deleted ID).
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/skills/{b}")).StatusCode);
        Assert.Equal($"{a},{c}", await AttachedAsync(cs, first));
        Assert.Equal(first, await AcceptedRunAsync(client.PostAsJsonAsync(turnsPath, new { content = "Start", requestId = "turn-1", skillIds = new[] { a, b } })));
        // Other skills with the same ID are another request: fewer, the message's current ones, another order, none.
        foreach (var other in new[] { new[] { a }, new[] { a, c }, new[] { a, b, c }, new[] { b, a }, Array.Empty<Guid>() })
            await ConflictAsync(client.PostAsJsonAsync(turnsPath, new { content = "Start", requestId = "turn-1", skillIds = other }), "skill_unavailable");

        // Edit and resend replays the same way.
        await Run(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", first);
        var editPath = $"/api/conversations/{conversation.Id}/edit-turn";
        var edited = await AcceptedRunAsync(client.PostAsJsonAsync(editPath, new { runId = first, content = "Start again", requestId = "edit-1", skillIds = new[] { d } }));
        await SteerAndDeliverAsync(edited, "steer-2", a);
        Assert.Equal($"{d},{a}", await AttachedAsync(cs, edited));
        Assert.Equal(edited, await AcceptedRunAsync(client.PostAsJsonAsync(editPath, new { runId = first, content = "Start again", requestId = "edit-1", skillIds = new[] { d } })));
        await ConflictAsync(client.PostAsJsonAsync(editPath, new { runId = first, content = "Start again", requestId = "edit-1", skillIds = new[] { d, a } }), "skill_unavailable");
        Assert.Equal(1L, await Scalar<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id AND request_id='edit-1'", conversation.Id));

        // A queued message promoted to a turn records what it sent on its queue entry: a retry of it as a turn (the web
        // sends a failed queued message to /turns when nothing runs) is the same request after steering joined a skill.
        using (var queued = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = "Queued", requestId = "queue-1", skillIds = new[] { c } }))
            Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        await Run(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", edited);
        var promoted = await Scalar<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND request_id='queue-1'", conversation.Id);
        Assert.True(await Scalar<bool>(cs, "SELECT request_skill_ids IS NULL FROM runs WHERE id=@id", promoted));
        await SteerAndDeliverAsync(promoted, "steer-3", a);
        Assert.Equal($"{c},{a}", await AttachedAsync(cs, promoted));
        Assert.Equal(promoted, await AcceptedRunAsync(client.PostAsJsonAsync(turnsPath, new { content = "Queued", requestId = "queue-1", skillIds = new[] { c } })));
        await ConflictAsync(client.PostAsJsonAsync(turnsPath, new { content = "Queued", requestId = "queue-1", skillIds = new[] { c, a } }), "skill_unavailable");
    }

    private static object Revised(string title) => new
    {
        title,
        summary = "Keeps the build disk from filling up.",
        useWhen = "The build disk passes 80 percent.",
        requires = Array.Empty<string>(),
        procedure = new[] { "Run `logrotate -f /etc/logrotate.conf`.", "Compress with `gzip`." },
        avoid = Array.Empty<string>(),
        verify = new[] { "Disk use is below 70 percent." },
        capabilityRequirements = Array.Empty<string>()
    };

    private static async Task<Guid> CreateAsync(HttpClient client, string? title = null)
    {
        using var response = await client.PostAsJsonAsync("/api/skills", new { document = title is null ? Document : Revised(title) });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        Assert.Equal(1, body.GetProperty("revision").GetInt32());
        return body.GetProperty("id").GetGuid();
    }

    private static Task<string> AttachedAsync(string cs, Guid run) => Text(cs, """
        SELECT COALESCE(string_agg(a.skill_id::text, ',' ORDER BY a.ordinal), '') FROM message_skill_attachments a
        JOIN messages m ON m.id=a.message_id WHERE m.run_id=@id AND m.role='user' AND m.run_sequence=0
        """, run);

    private static async Task<JsonElement> ConflictAsync(Task<HttpResponseMessage> request, string code)
    {
        using var response = await request;
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, body.ToString());
        Assert.Equal(code, body.GetProperty("code").GetString());
        return body;
    }

    private static (Guid Id, string? Title)[] Unavailable(JsonElement refusal) => [.. refusal.GetProperty("unavailableSkills").EnumerateArray()
        .Select(skill => (skill.GetProperty("id").GetGuid(), skill.GetProperty("title").ValueKind == JsonValueKind.Null ? null : skill.GetProperty("title").GetString()))];

    private static async Task Execute(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task Run(string cs, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await Execute(connection, sql, ("id", id));
    }

    private static async Task<T> Scalar<T>(string cs, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private static Task<string> Text(string cs, string sql, Guid id) => Scalar<string>(cs, sql, id);

    private sealed class Fixture : IAsyncDisposable
    {
        // Edit and resend resolves the conversation's workspace (a coding conversation restores files there).
        private readonly string _workspace;

        private Fixture(string connectionString, DatabaseApplicationFactory factory, HttpClient client, Guid owner, ConversationResponse conversation,
            string workspace) =>
            (ConnectionString, Factory, Client, Owner, Conversation, _workspace) = (connectionString, factory, client, owner, conversation, workspace);

        internal string ConnectionString { get; }
        internal DatabaseApplicationFactory Factory { get; }
        internal HttpClient Client { get; }
        internal Guid Owner { get; }
        internal ConversationResponse Conversation { get; }

        internal static async Task<Fixture> CreateAsync(string name)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"{name}-{Guid.NewGuid():N}", "User Skills"));
            var workspace = Path.Combine(Path.GetTempPath(), $"harness-user-skills-{Guid.NewGuid():N}");
            var factory = new DatabaseApplicationFactory(cs, owner, workspace);
            var client = factory.CreateClient();
            return new(cs, factory, client, owner.Id, await PostgresTestSupport.CreateConversation(client), workspace);
        }

        internal Task SetRunningAsync(Guid run) =>
            Run(ConnectionString, $"UPDATE runs SET status='running', started_at=clock_timestamp(), provider_type='{ProviderTypes.LlamaCpp}' WHERE id=@id", run);

        internal async Task<JsonElement> LiveStateAsync()
        {
            using var stream = await Client.GetAsync($"/api/conversations/{Conversation.Id}/events", HttpCompletionOption.ResponseHeadersRead);
            stream.EnsureSuccessStatusCode();
            await using var body = await stream.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(body);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return (await SseFrames.NextAsync(reader, "conversation-state", limit.Token)).Data;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
            if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true);
        }
    }
}
