using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The conversation's server-side message queue (ConversationTurnQueueService, the 'queued' rows of
/// run_steering_requests and their promotion in promote_pending_run_steering()).
/// </summary>
public sealed class ConversationTurnQueuePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AMessageIsAdmittedAtOnceWithoutAnActiveRunAndHeldBehindOneAndAReplayNeverAdmitsTwice()
    {
        await using var fixture = await Fixture.CreateAsync("queue-enqueue");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);

        // No run is active: the message is a turn, exactly as POST /turns would have made it.
        var first = await EnqueueAsync(client, conversation.Id, "Start the work", "request-1");
        Assert.Equal("turn", first.GetProperty("disposition").GetString());
        var run = first.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
        Assert.Equal("Start the work", first.GetProperty("turn").GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("queued", first.GetProperty("turn").GetProperty("run").GetProperty("status").GetString());
        // The same request again, now with that run active: the same turn, nothing queued.
        var replayed = await EnqueueAsync(client, conversation.Id, "Start the work", "request-1");
        Assert.Equal(run, replayed.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid());
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
            new { content = "Other text", requestId = "request-1" }), "request_content_conflict");
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id", conversation.Id));

        // A run is active: the message waits behind it, and the run is untouched.
        var queued = await EnqueueAsync(client, conversation.Id, "Then check the tests", "request-2");
        Assert.Equal("queued", queued.GetProperty("disposition").GetString());
        var entry = queued.GetProperty("entry");
        Assert.Equal(("request-2", run, "Then check the tests", 0), (entry.GetProperty("requestId").GetString(),
            entry.GetProperty("runId").GetGuid(), entry.GetProperty("content").GetString(), entry.GetProperty("attachments").GetArrayLength()));
        Assert.Equal("queued:pending", await ScalarAsync<string>(cs,
            "SELECT disposition || ':' || delivery_status FROM run_steering_requests WHERE id=@id", entry.GetProperty("id").GetGuid()));
        Assert.Equal("Start the work", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
        // An identical retry answers with the same entry; the same ID with other text or other files conflicts.
        var again = await EnqueueAsync(client, conversation.Id, "Then check the tests", "request-2");
        Assert.Equal(entry.GetProperty("id").GetGuid(), again.GetProperty("entry").GetProperty("id").GetGuid());
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
            new { content = "Changed", requestId = "request-2" }), "request_content_conflict");
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id", conversation.Id));
        // A turn is still refused while the run is active: the queue is the only way to wait for it.
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
            new { content = "Not now", requestId = "request-3" }), "conversation_busy");

        // Bad requests: no request ID, no text and no file, a missing conversation.
        using (var missingId = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = "x" }))
            Assert.Equal(HttpStatusCode.BadRequest, missingId.StatusCode);
        using (var empty = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = " ", requestId = "request-4" }))
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using (var unknown = await client.PostAsJsonAsync($"/api/conversations/{Guid.NewGuid()}/queue", new { content = "x", requestId = "request-5" }))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // The queue is bounded.
        await ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status)
            SELECT gen_random_uuid(), @owner, @conversation, @run, 'fill-' || n, 'fill', 'queued', 'pending'
            FROM generate_series(2, @maximum) n;
            """, ("owner", fixture.Owner), ("conversation", conversation.Id), ("run", run), ("maximum", ConversationTurnQueueService.MaxEntries));
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
            new { content = "One too many", requestId = "request-6" }), "queue_full");
    }

    [PostgreSqlFact]
    public async Task ConditionalActionsNeverOverwriteOrRecreateAQueuedMessageFromAnotherTab()
    {
        await using var fixture = await Fixture.CreateAsync("queue-revision");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = await fixture.StartRunAsync("Original work");
        var entry = (await EnqueueAsync(client, conversation.Id, "First draft", "response")).GetProperty("entry");
        var version = entry.GetProperty("queueVersion").GetString()!;
        Assert.Matches("^[a-f0-9]{64}$", version);
        var path = $"/api/conversations/{conversation.Id}/queue/{entry.GetProperty("id").GetGuid()}";
        var edit = $"{path}?expectedQueueVersion={version}";
        var steer = $"/api/runs/{run}/steer";
        using (var invalid = await client.DeleteAsync($"{path}?expectedQueueVersion=incorrect"))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var invalid = await client.PostAsJsonAsync(steer, new { content = "First draft", requestId = "response", expectedQueueVersion = "" }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var initial = Assert.Single((await fixture.LiveStateAsync()).GetProperty("queuedTurns").EnumerateArray());
        Assert.Equal(version, initial.GetProperty("queueVersion").GetString());

        // Both requests carry exactly what the editors saw. Only the first under the run lock can commit.
        var attempts = await Task.WhenAll(client.PutAsJsonAsync(edit, new { content = "Review the plan" }),
            client.PutAsJsonAsync(edit, new { content = "Review the tests" }));
        using var accepted = Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.OK);
        using var refused = Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal("queue_entry_changed", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var current = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        var updated = current.GetProperty("queueVersion").GetString()!;
        Assert.NotEqual(version, updated);
        var content = current.GetProperty("content").GetString()!;
        await ConflictAsync(client.DeleteAsync(edit), "queue_entry_changed");
        await ConflictAsync(client.PostAsJsonAsync(steer, new { content = "First draft", requestId = "response", expectedQueueVersion = version }),
            "queue_entry_changed");
        Assert.Equal(content, await ScalarAsync<string>(cs, "SELECT content FROM run_steering_requests WHERE run_id=@id", run));

        using (var deleted = await client.DeleteAsync($"{path}?expectedQueueVersion={updated}"))
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        var old = new { content, requestId = "response", expectedQueueVersion = updated };
        using (var gone = await client.PostAsJsonAsync(steer, old))
        {
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            Assert.Equal("queue_entry_gone", (await gone.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE run_id=@id", run));

        // Even reusing the same request ID and text must not let the old tab act on the replacement.
        var replacement = (await EnqueueAsync(client, conversation.Id, content, old.requestId)).GetProperty("entry");
        var fresh = old with { expectedQueueVersion = replacement.GetProperty("queueVersion").GetString()! };
        Assert.NotEqual(updated, fresh.expectedQueueVersion);
        await ConflictAsync(client.PostAsJsonAsync(steer, old), "queue_entry_changed");
        foreach (var expected in new[] { "pending", "pending", "next_turn" })
        {
            if (expected == "next_turn")
                await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
            using var response = await client.PostAsJsonAsync(steer, fresh);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(expected, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString());
        }
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
    }

    [PostgreSqlFact]
    public async Task AMessageCannotBeQueuedBehindAScheduledOccurrence()
    {
        await using var fixture = await Fixture.CreateAsync("queue-isolated");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO execution_scopes (id, owner_user_id, conversation_id, kind, root_run_id)
            VALUES (@run, @owner, @conversation, 'isolated', @run);
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, execution_scope_id)
            VALUES (@run, @owner, @conversation, 'running', clock_timestamp(), @run);
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Scheduled work');
            """, ("run", run), ("owner", fixture.Owner), ("conversation", conversation.Id));
        // The turn that follows would have to continue that occurrence's context, which an ordinary message does not.
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
            new { content = "Afterwards", requestId = "request-1" }), "queue_unavailable");
        // Nor can the answer to the ordinary conversation's question, which stays open and is answered when that work is done.
        var asking = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'succeeded');",
            ("run", asking), ("owner", fixture.Owner), ("conversation", conversation.Id));
        var question = await AskAndEndAsync(cs, asking, 1);
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
            new { content = "Blue", requestId = "answer-1", answerToQuestionId = question }), "queue_unavailable");
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id", conversation.Id));
    }

    [PostgreSqlFact]
    public async Task QueuedMessagesBecomeTurnsOnePerRunEndInOrderAcrossSuccessFailureStopAndRestartRecovery()
    {
        await using var fixture = await Fixture.CreateAsync("queue-promotion");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = await fixture.StartRunAsync("Original work");
        string[] texts = ["First follow-up", "Second follow-up", "Third follow-up", "Fourth follow-up"];
        for (var n = 0; n < texts.Length; n++)
            Assert.Equal("queued", (await EnqueueAsync(client, conversation.Id, texts[n], $"request-{n}")).GetProperty("disposition").GetString());

        // The live state lists the queue in sending order, each entry in full.
        var listed = (await fixture.LiveStateAsync()).GetProperty("queuedTurns").EnumerateArray().ToArray();
        Assert.Equal(texts, listed.Select(entry => entry.GetProperty("content").GetString()!));
        Assert.Equal(["request-0", "request-1", "request-2", "request-3"], listed.Select(entry => entry.GetProperty("requestId").GetString()!));
        Assert.All(listed, entry =>
        {
            Assert.Equal(run, entry.GetProperty("runId").GetGuid());
            Assert.Empty(entry.GetProperty("attachments").EnumerateArray());
            Assert.True(entry.GetProperty("createdAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
        });

        async Task<Guid> PromotedAsync(Guid ended, int index)
        {
            // Exactly one new run: the next message, with its request ID; the rest wait behind it, still in order.
            var next = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id);
            Assert.NotEqual(ended, next);
            Assert.Equal(texts[index], await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user' AND run_sequence=0", next));
            Assert.Equal($"request-{index}", await ScalarAsync<string>(cs, "SELECT request_id FROM runs WHERE id=@id", next));
            Assert.Equal(next, await ScalarAsync<Guid>(cs, """
                SELECT promoted_run_id FROM run_steering_requests
                WHERE run_id=@id AND disposition='next_turn' AND delivery_status='delivered';
                """, ended));
            Assert.Equal(string.Join(",", texts.Skip(index + 1)), await ScalarAsync<string>(cs, """
                SELECT COALESCE(string_agg(content, ',' ORDER BY created_at, id), '') FROM run_steering_requests
                WHERE run_id=@id AND disposition='queued' AND delivery_status='pending';
                """, next));
            Assert.Equal(index + 2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
            var state = await fixture.LiveStateAsync();
            Assert.Equal(texts.Skip(index + 1), state.TryGetProperty("queuedTurns", out var waiting)
                ? waiting.EnumerateArray().Select(entry => entry.GetProperty("content").GetString()!) : []);
            return next;
        }

        // The run answers.
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        var second = await PromotedAsync(run, 0);
        // A client that sends the promoted message again, as a queue request or as a turn, resolves the same run.
        var replay = await EnqueueAsync(client, conversation.Id, texts[0], "request-0");
        Assert.Equal(("turn", second), (replay.GetProperty("disposition").GetString(), replay.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid()));
        using (var turn = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = texts[0], requestId = "request-0" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
            Assert.Equal(second, (await turn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("id").GetGuid());
        }

        // The next run fails.
        await ExecuteAsync(cs, "UPDATE runs SET status='failed', completed_at=clock_timestamp(), error='Provider failed.' WHERE id=@run", ("run", second));
        var third = await PromotedAsync(second, 1);

        // Stop keeps its meaning: it ends the run, and the next queued message follows.
        using (var stop = await client.PostAsync($"/api/runs/{third}/cancel", null))
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", third));
        var fourth = await PromotedAsync(third, 2);

        // The server restarts while that run executes: startup recovery fails it, and the last message follows.
        await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run", ("run", fourth));
        await RunWorker.FailInterruptedRunsAsync(cs, TestContext.Current.CancellationToken);
        Assert.Equal("failed", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", fourth));
        var fifth = await PromotedAsync(fourth, 3);

        // The queue is empty: the last run's end starts nothing.
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", fifth));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id));
        Assert.Equal(5L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id AND delivery_status='pending'", conversation.Id));
    }

    [PostgreSqlFact]
    public async Task PendingSteeringFormsTheNextTurnFirstAndQueuedMessagesFollowIt()
    {
        await using var fixture = await Fixture.CreateAsync("queue-steering");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = await fixture.StartRunAsync("Original work");
        // Queued first, steered afterwards: steering was meant for the run that ended and still goes first.
        await EnqueueAsync(client, conversation.Id, "Queued one", "queue-1");
        await EnqueueAsync(client, conversation.Id, "Queued two", "queue-2");
        Assert.Equal("pending", await SteerAsync(client, run, "Steer one", "steer-1"));
        Assert.Equal("pending", await SteerAsync(client, run, "Steer two", "steer-2"));
        var state = await fixture.LiveStateAsync();
        Assert.Equal(2, state.GetProperty("pendingSteering").GetProperty("count").GetInt32());
        Assert.Equal(2, state.GetProperty("queuedTurns").GetArrayLength());

        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        var next = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Steer one\n\n[User steering follow-up]\nSteer two",
            await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", next));
        Assert.Equal("steer-1", await ScalarAsync<string>(cs, "SELECT request_id FROM runs WHERE id=@id", next));
        Assert.Equal("Queued one,Queued two", await ScalarAsync<string>(cs, """
            SELECT string_agg(content, ',' ORDER BY created_at, id) FROM run_steering_requests
            WHERE run_id=@id AND disposition='queued' AND delivery_status='pending';
            """, next));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));

        // Steering with a queued message's request ID and text takes that message out of the queue: it is the
        // steering request, delivered once.
        await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp(), provider_type=@type WHERE id=@run",
            ("run", next), ("type", ProviderTypes.LlamaCpp));
        Assert.Equal("pending", await SteerAsync(client, next, "Queued one", "queue-1"));
        Assert.Equal("boundary:pending", await ScalarAsync<string>(cs,
            "SELECT disposition || ':' || delivery_status FROM run_steering_requests WHERE run_id=@id AND request_id='queue-1'", next));
        state = await fixture.LiveStateAsync();
        Assert.Equal(["queue-1"], state.GetProperty("pendingSteering").GetProperty("requests").EnumerateArray().Select(request => request.GetProperty("requestId").GetString()!));
        Assert.Equal(["queue-2"], state.GetProperty("queuedTurns").EnumerateArray().Select(entry => entry.GetProperty("requestId").GetString()!));
        // A retry replays the steering receipt; other text under that ID conflicts; the entry is no longer editable.
        Assert.Equal("pending", await SteerAsync(client, next, "Queued one", "queue-1"));
        await ConflictAsync(client.PostAsJsonAsync($"/api/runs/{next}/steer", new { content = "Edited meanwhile", requestId = "queue-2" }), "request_content_conflict");
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = "Queued one", requestId = "queue-1" }), "request_conflict");

        // The run ends first: the steered message forms the next turn, the queued one waits behind it.
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", next));
        var third = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Queued one", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", third));
        Assert.Equal("queue-2", await ScalarAsync<string>(cs,
            "SELECT request_id FROM run_steering_requests WHERE run_id=@id AND disposition='queued' AND delivery_status='pending'", third));
    }

    [PostgreSqlFact]
    public async Task SteeringAQueuedMessageWhereTheRunMustStopKeepsItQueuedAndTheStoppedRunSendsIt()
    {
        await using var fixture = await Fixture.CreateAsync("queue-restart");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        // Native Claude Code takes no message while it works: steering stops the run.
        var run = await fixture.StartRunAsync("Original work", ProviderTypes.ClaudeCode);
        await EnqueueAsync(client, conversation.Id, "Do this instead", "queue-1");
        var later = (await EnqueueAsync(client, conversation.Id, "And this afterwards", "queue-2")).GetProperty("entry");
        Assert.Equal("restart", await SteerAsync(client, run, "Do this instead", "queue-1"));
        Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", run));
        // No client sends anything: the stopped run's commit made the message the next turn.
        var next = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Do this instead", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", next));
        Assert.Equal("queue-1", await ScalarAsync<string>(cs, "SELECT request_id FROM runs WHERE id=@id", next));
        Assert.Equal("queue-2", await ScalarAsync<string>(cs,
            "SELECT request_id FROM run_steering_requests WHERE run_id=@id AND disposition='queued' AND delivery_status='pending'", next));
        // Run promotion does not invalidate a review of the same waiting message.
        var movePath = $"/api/conversations/{conversation.Id}/queue/{later.GetProperty("id").GetGuid()}?expectedQueueVersion={later.GetProperty("queueVersion").GetString()}";
        using (var revised = await client.PutAsJsonAsync(movePath, new { content = "Follow up on this afterwards" }))
        {
            Assert.Equal(HttpStatusCode.OK, revised.StatusCode);
            Assert.Equal(next, (await revised.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetGuid());
        }
        // The client's own follow-up of a restart (the message as a new request) resolves that turn.
        var replay = await EnqueueAsync(client, conversation.Id, "Do this instead", "queue-1");
        Assert.Equal(next, replay.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid());
        Assert.Equal("next_turn", await SteerAsync(client, run, "Do this instead", "queue-1"));

        // A provider with native steering that does not take the message: the entry returns to the queue in the
        // transaction that stops the run, and that commit sends it.
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", next));
        var third = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        await fixture.SetRunningAsync(third, "codex");
        var native = (await EnqueueAsync(client, conversation.Id, "Native steering", "queue-3")).GetProperty("entry");
        var coordinator = fixture.Factory.Services.GetRequiredService<RunSteeringCoordinator>();
        using (var registration = coordinator.Register(third))
        {
            var steering = client.PostAsJsonAsync($"/api/runs/{third}/steer", new
            {
                content = "Native steering",
                requestId = "queue-3",
                expectedQueueVersion = native.GetProperty("queueVersion").GetString()
            });
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await using (var instructions = registration.ReadAllAsync(timeout.Token).GetAsyncEnumerator())
            {
                Assert.True(await instructions.MoveNextAsync());
                // Offered to the provider as steering: the row is no longer a queue entry while that is undecided.
                Assert.Equal("steer:pending", await ScalarAsync<string>(cs,
                    "SELECT disposition || ':' || delivery_status FROM run_steering_requests WHERE run_id=@id AND request_id='queue-3'", third));
                instructions.Current.Close();
            }
            using var response = await steering;
            var receipt = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("restart", receipt.GetProperty("disposition").GetString());
            Assert.True(receipt.GetProperty("queueRetained").GetBoolean());
        }
        Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", third));
        var fourth = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Native steering", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", fourth));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM messages WHERE conversation_id=@id AND content LIKE '%Native steering%'", conversation.Id));
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondTabCannotChangeTheOutcomeDuringNativeHandoffEvenAfterRunEnd(bool accept)
    {
        await using var fixture = await Fixture.CreateAsync("queue-late-termination");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = await fixture.StartRunAsync("Original work", "codex");
        var entry = (await EnqueueAsync(client, conversation.Id, "Next message", "follow-up")).GetProperty("entry");
        var request = new { content = "Next message", requestId = "follow-up", expectedQueueVersion = entry.GetProperty("queueVersion").GetString() };
        var url = $"/api/runs/{run}/steer";
        var coordinator = fixture.Factory.Services.GetRequiredService<RunSteeringCoordinator>();
        using var registration = coordinator.Register(run);
        var steering = client.PostAsJsonAsync(url, request);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        await using (var instructions = registration.ReadAllAsync(timeout.Token).GetAsyncEnumerator())
        {
            Assert.True(await instructions.MoveNextAsync());
            await ConflictAsync(client.PostAsJsonAsync(url, request, timeout.Token), "steering_in_progress");
            await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
            await ConflictAsync(client.PostAsJsonAsync(url, request, timeout.Token), "steering_in_progress");
            if (accept) instructions.Current.Accept();
            else instructions.Current.Close();
        }
        using var reply = await steering;
        using var replay = await client.PostAsJsonAsync(url, request);
        foreach (var response in new[] { reply, replay })
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var receipt = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(accept ? "steered" : "restart", receipt.GetProperty("disposition").GetString());
            if (!accept) Assert.False(receipt.GetProperty("queueRetained").GetBoolean());
        }
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
        var sent = await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run);
        if (accept)
        {
            Assert.Equal("Original work\n\n[User steering follow-up]\nNext message", sent);
            return;
        }
        Assert.Equal("Original work", sent);
        var turn = await EnqueueAsync(client, conversation.Id, request.content, request.requestId);
        Assert.Equal("turn", turn.GetProperty("disposition").GetString());
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
    }

    [PostgreSqlFact]
    public async Task AnEditOrDeleteThatRacesTheRunEndNeverChangesWhatWasSentOrSendsItTwice()
    {
        await using var fixture = await Fixture.CreateAsync("queue-race", scoped: true);
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var token = TestContext.Current.CancellationToken;
        var run = await fixture.StartRunAsync("Original work");
        var head = (await EnqueueAsync(client, conversation.Id, "Head as sent", "queue-1")).GetProperty("entry").GetProperty("id").GetGuid();
        var second = (await EnqueueAsync(client, conversation.Id, "Second", "queue-2")).GetProperty("entry").GetProperty("id").GetGuid();
        var third = (await EnqueueAsync(client, conversation.Id, "Third", "queue-3")).GetProperty("entry").GetProperty("id").GetGuid();

        // The terminal transition has written the run's status and not yet committed; it holds the run row lock.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        Task<HttpResponseMessage> edit, delete, editLater;
        await using (var ending = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!))
        {
            await ending.OpenAsync(token);
            await using var transaction = await ending.BeginTransactionAsync(token);
            await using (var finish = new NpgsqlCommand("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ending, transaction))
            {
                finish.Parameters.AddWithValue("run", run);
                Assert.Equal(1, await finish.ExecuteNonQueryAsync(token));
            }
            // An edit of the head, a delete of the second and an edit of the third arrive now.
            edit = client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/queue/{head}", new { content = "Head edited too late" }, limit.Token);
            delete = client.DeleteAsync($"/api/conversations/{conversation.Id}/queue/{second}", limit.Token);
            editLater = client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/queue/{third}", new { content = "Third, edited" }, limit.Token);
            await fixture.WaitForBlockedAsync(3, "SELECT 1 FROM runs WHERE id=%FOR UPDATE", limit.Token);
            Assert.False(edit.IsCompleted || delete.IsCompleted || editLater.IsCompleted);
            await transaction.CommitAsync(token);
        }
        // The head was sent as it stood, once; its edit finds it gone.
        using (var response = await edit)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("queue_entry_gone", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        var next = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Head as sent", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", next));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
        // The others moved to the next run and are still waiting: their changes apply there.
        using (var response = await delete) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var response = await editLater)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var entry = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(("Third, edited", next), (entry.GetProperty("content").GetString(), entry.GetProperty("runId").GetGuid()));
        }
        Assert.Equal("Third, edited", await ScalarAsync<string>(cs, """
            SELECT string_agg(content, ',' ORDER BY created_at, id) FROM run_steering_requests
            WHERE run_id=@id AND disposition='queued' AND delivery_status='pending';
            """, next));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE id=@id", second));

        // The other order: an edit holds the run row lock and has not committed when Stop arrives. Stop waits, and the
        // message is sent as edited.
        Task<HttpResponseMessage> stop;
        await using (var editing = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!))
        {
            await editing.OpenAsync(token);
            await using var transaction = await editing.BeginTransactionAsync(token);
            await using (var change = new NpgsqlCommand("""
                SELECT 1 FROM runs WHERE id=@run AND status IN ('queued','running') FOR UPDATE;
                UPDATE run_steering_requests SET content='Third, edited again' WHERE id=@entry AND run_id=@run AND disposition='queued';
                """, editing, transaction))
            {
                change.Parameters.AddWithValue("run", next);
                change.Parameters.AddWithValue("entry", third);
                await change.ExecuteNonQueryAsync(token);
            }
            stop = client.PostAsync($"/api/runs/{next}/cancel", null, limit.Token);
            await fixture.WaitForBlockedAsync(1, "UPDATE runs%SET status = 'cancelled'", limit.Token);
            Assert.False(stop.IsCompleted);
            await transaction.CommitAsync(token);
        }
        using (var response = await stop) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var last = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Third, edited again", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", last));
        // The request ID answers for the text that was sent, not the one first queued.
        await ConflictAsync(client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue", new { content = "Third", requestId = "queue-3" }),
            "request_content_conflict");
        Assert.Equal(last, (await EnqueueAsync(client, conversation.Id, "Third, edited again", "queue-3")).GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid());
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));

        // Nothing waits any more: a change of an entry that was sent or deleted is refused.
        using (var gone = await client.DeleteAsync($"/api/conversations/{conversation.Id}/queue/{third}", token))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        using (var gone = await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/queue/{second}", new { content = "x" }, token))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [PostgreSqlFact]
    public async Task AQueuedMessagesFilesAreItsOwnUntilTheyAreBoundAtPromotionAndARemovedFileIsLeftOut()
    {
        await using var fixture = await Fixture.CreateAsync("queue-files");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = await fixture.StartRunAsync("Original work");
        var files = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        for (var n = 0; n < files.Length; n++)
            await ExecuteAsync(cs, """
                INSERT INTO message_attachments(id, owner_user_id, agent_id, conversation_id, original_file_name, kind, media_type,
                    byte_length, sha256, content, workspace_relative_path)
                VALUES (@id, @owner, @agent, @conversation, @name, 'file', 'text/plain', 2, sha256('hi'::bytea), 'hi'::bytea, 'inbox/' || @name);
                """, ("id", files[n]), ("owner", fixture.Owner), ("agent", conversation.AgentId), ("conversation", conversation.Id), ("name", $"note-{n}.txt"));
        async Task<Guid[]> StagedAsync() => (await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/attachments"))
            .EnumerateArray().Select(file => file.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(files.Order(), (await StagedAsync()).Order());

        // The entry carries its files, in the order given; text is optional with files.
        var entry = (await EnqueueAsync(client, conversation.Id, "Look at these", "queue-1", files[1], files[0], files[2])).GetProperty("entry");
        Assert.Equal(["note-1.txt", "note-0.txt", "note-2.txt"], entry.GetProperty("attachments").EnumerateArray().Select(file => file.GetProperty("fileName").GetString()!));
        var onlyFile = (await EnqueueAsync(client, conversation.Id, "", "queue-2", files[3])).GetProperty("entry");
        Assert.Equal(ConversationTurnQueueService.AttachmentsOnlyContent, onlyFile.GetProperty("content").GetString());
        // They are those messages' files now: not the composer's, not another message's, and still unsent files of the
        // conversation (the six-file limit counts them).
        Assert.Empty(await StagedAsync());
        using (var taken = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
                   new { content = "Mine too", requestId = "queue-3", attachmentIds = new[] { files[2] } }))
            Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        using (var unknown = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
                   new { content = "Unknown file", requestId = "queue-4", attachmentIds = new[] { Guid.NewGuid() } }))
            Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
        // A retry of the first request is the same entry; with other files it conflicts.
        Assert.Equal(entry.GetProperty("id").GetGuid(),
            (await EnqueueAsync(client, conversation.Id, "Look at these", "queue-1", files[1], files[0], files[2])).GetProperty("entry").GetProperty("id").GetGuid());
        using (var differs = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
                   new { content = "Look at these", requestId = "queue-1", attachmentIds = new[] { files[1] } }))
            Assert.Equal(HttpStatusCode.Conflict, differs.StatusCode);
        Assert.Equal(4L, await ScalarAsync<long>(cs, $"""
            SELECT count(*) FROM message_attachments WHERE conversation_id=@id AND message_id IS NULL AND {AttachmentProvenance.WebStaged}
            """, conversation.Id));
        await ExecuteAsync(cs, """
            INSERT INTO message_attachments(id, owner_user_id, agent_id, conversation_id, original_file_name, kind, media_type,
                byte_length, sha256, content, workspace_relative_path)
            SELECT gen_random_uuid(), @owner, @agent, @conversation, 'fill-' || n || '.txt', 'file', 'text/plain', 2,
                sha256('hi'::bytea), 'hi'::bytea, 'inbox/fill-' || n || '.txt' FROM generate_series(1, 2) n;
            """, ("owner", fixture.Owner), ("agent", conversation.AgentId), ("conversation", conversation.Id));
        using (var upload = new MultipartFormDataContent { { new ByteArrayContent("more"u8.ToArray()), "file", "seventh.txt" } })
        using (var refused = await client.PostAsync($"/api/conversations/{conversation.Id}/attachments", upload))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        // Files are sent with a turn, never as steering: the entry stays queued.
        await ConflictAsync(client.PostAsJsonAsync($"/api/runs/{run}/steer", new { content = "Look at these", requestId = "queue-1" }), "queued_with_files");
        // Reordering files alone changes what another tab would remove.
        var path = $"/api/conversations/{conversation.Id}/queue/{entry.GetProperty("id").GetGuid()}";
        var version = entry.GetProperty("queueVersion").GetString();
        using (var reordered = await client.PutAsJsonAsync(path, new { content = "Look at these", attachmentIds = new[] { files[0], files[1], files[2] } }))
            Assert.Equal(HttpStatusCode.OK, reordered.StatusCode);
        await ConflictAsync(client.DeleteAsync($"{path}?expectedQueueVersion={version}"), "queue_entry_changed");
        using (var restored = await client.PutAsJsonAsync(path, new { content = "Look at these", attachmentIds = new[] { files[1], files[0], files[2] } }))
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        // An edit keeps the files; empty text is allowed only where files remain.
        using (var edited = await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/queue/{entry.GetProperty("id").GetGuid()}", new { content = "Look at these two" }))
        {
            Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
            Assert.Equal(3, (await edited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attachments").GetArrayLength());
        }

        // One file is removed while the message waits: the live state no longer lists it, and promotion leaves it out.
        await ExecuteAsync(cs, "DELETE FROM message_attachments WHERE id=@id", ("id", files[0]));
        var waiting = (await fixture.LiveStateAsync()).GetProperty("queuedTurns").EnumerateArray().First();
        Assert.Equal(["note-1.txt", "note-2.txt"], waiting.GetProperty("attachments").EnumerateArray().Select(file => file.GetProperty("fileName").GetString()!));
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        var next = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
        Assert.Equal("Look at these two", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", next));
        Assert.Equal("0:note-1.txt,1:note-2.txt", await ScalarAsync<string>(cs, """
            SELECT string_agg(a.ordinal || ':' || a.original_file_name, ',' ORDER BY a.ordinal)
            FROM message_attachments a JOIN messages m ON m.id=a.message_id WHERE m.run_id=@id AND a.attached_at IS NOT NULL;
            """, next));
        // The second message still holds its file, behind the new run.
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM message_attachments WHERE id=@id AND message_id IS NOT NULL", files[3]));
        // The retried first request resolves the turn it became, though one of its files is gone.
        Assert.Equal(next, (await EnqueueAsync(client, conversation.Id, "Look at these two", "queue-1", files[1], files[0], files[2]))
            .GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid());

        // Deleting an entry gives its files back to the conversation's staged files, for the caller to remove.
        using (var deleted = await client.DeleteAsync($"/api/conversations/{conversation.Id}/queue/{onlyFile.GetProperty("id").GetGuid()}"))
        {
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            Assert.Equal([files[3]], (await deleted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attachmentIds").EnumerateArray().Select(id => id.GetGuid()));
        }
        Assert.Contains(files[3], await StagedAsync());
        // Text without files cannot be emptied.
        var plain = (await EnqueueAsync(client, conversation.Id, "Plain", "queue-5")).GetProperty("entry").GetProperty("id").GetGuid();
        using (var emptied = await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/queue/{plain}", new { content = "  " }))
            Assert.Equal(HttpStatusCode.BadRequest, emptied.StatusCode);
    }

    [PostgreSqlFact]
    public async Task ADeletionThatStopsTheRunExplainsTheHeldQueueUntilCleanupFinishes()
    {
        await using var fixture = await Fixture.CreateAsync("queue-cleanup");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var first = await EnqueueAsync(client, conversation.Id, "First turn", "first");
        var run = first.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
        var settlement = fixture.Factory.Services.GetRequiredService<RunExecutionSettlement>();
        var path = $"/api/conversations/{conversation.Id}?discardQueue=true";
        using (var lease = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(cs, () => { })))
        {
            Assert.Equal(run, lease.Claim.Id);
            await EnqueueAsync(client, conversation.Id, "Review this", "next");
            foreach (var stopped in new[] { true, false })
            {
                using var refused = await client.DeleteAsync(path);
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                var answer = await refused.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("deletion_cleanup_pending", answer.GetProperty("code").GetString());
                Assert.Equal(stopped, answer.GetProperty("stoppedForDeletion").GetBoolean());
                Assert.Contains(stopped ? "queued messages on hold" : "Nothing was deleted", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
                var state = await fixture.LiveStateAsync();
                Assert.Equal("stopped", state.GetProperty("queueHold").GetString());
                Assert.Equal("Review this", Assert.Single(state.GetProperty("queuedTurns").EnumerateArray()).GetProperty("content").GetString());
            }
        }
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
        using var deleted = await client.DeleteAsync(path);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [PostgreSqlFact]
    public async Task AConversationDeletedWithItsRunTakesItsQueueAlong()
    {
        await using var fixture = await Fixture.CreateAsync("queue-delete");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var run = await fixture.StartRunAsync("Original work");
        var entry = (await EnqueueAsync(client, conversation.Id, "Never sent", "queue-1")).GetProperty("entry").GetProperty("id").GetGuid();
        // While the run is active the conversation cannot be deleted, as before.
        using (var refused = await client.DeleteAsync($"/api/conversations/{conversation.Id}"))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE id=@id", entry));
        // The run ends and the conversation goes in one transaction (an owner's removal does this): the deferred
        // promotion finds no run and makes no turn; the queue went with the conversation.
        await ExecuteAsync(cs, """
            UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run;
            DELETE FROM conversations WHERE id=@conversation;
            """, ("run", run), ("conversation", conversation.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE id=@id", entry));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));

        // The ordinary path: delete the entry, stop the run (nothing follows), delete the conversation.
        var other = await PostgresTestSupport.CreateConversation(client);
        var first = (await EnqueueAsync(client, other.Id, "Work", "work-1")).GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
        var waiting = (await EnqueueAsync(client, other.Id, "Follow-up", "work-2")).GetProperty("entry").GetProperty("id").GetGuid();
        using (var deleted = await client.DeleteAsync($"/api/conversations/{other.Id}/queue/{waiting}"))
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        using (var stop = await client.PostAsync($"/api/runs/{first}/cancel", null))
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", other.Id));
        Assert.False((await fixture.LiveStateAsync(other.Id)).TryGetProperty("queuedTurns", out _));
    }

    // Stop alone cannot make a conversation with queued messages idle (the next one follows the stopped run), so its
    // deletion takes the queue along: DELETE …?discardQueue=true stops the run, keeps what waits behind it unsent, and
    // the deletion's own commit discards it. A deletion that is refused loses nothing.
    [PostgreSqlFact]
    public async Task DeletingAConversationWithQueuedMessagesStopsItsRunAndDiscardsTheQueueOnlyByDeleting()
    {
        await using var fixture = await Fixture.CreateAsync("queue-delete-discard");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var working = await fixture.StartRunAsync("Work");
        await EnqueueAsync(client, conversation.Id, "Never sent", "busy-2");
        await EnqueueAsync(client, conversation.Id, "Never sent either", "busy-3");
        // Without the choice an active run refuses, as before, and the queue is untouched.
        using (var refused = await client.DeleteAsync($"/api/conversations/{conversation.Id}"))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id AND delivery_status='pending'", conversation.Id));
        using (var deleted = await client.DeleteAsync($"/api/conversations/{conversation.Id}?discardQueue=true"))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id=@id", conversation.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE id=@id", working));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id", conversation.Id));

        // The choice changes nothing for a run with no queue: it keeps running and the conversation stays.
        var alone = await PostgresTestSupport.CreateConversation(client);
        var only = (await EnqueueAsync(client, alone.Id, "Work", "alone-1")).GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
        using (var refused = await client.DeleteAsync($"/api/conversations/{alone.Id}?discardQueue=true"))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("queued", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", only));

        // When the deletion is refused (here a background job of the conversation is still running), nothing was
        // changed for it: the run keeps working and everything behind it still waits (the queue and undelivered steering).
        var kept = await PostgresTestSupport.CreateConversation(client);
        var working2 = (await EnqueueAsync(client, kept.Id, "Work", "kept-1")).GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
        await EnqueueAsync(client, kept.Id, "Still waiting", "kept-2");
        await ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
            SELECT gen_random_uuid(),owner_user_id,conversation_id,id,'kept-steer','Steering not delivered','boundary','pending' FROM runs WHERE id=@run;
            WITH call AS (
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                    stdout,stderr,exit_code,requested_at,started_at,completed_at)
                SELECT gen_random_uuid(),r.owner_user_id,c.agent_id,r.conversation_id,r.id,1,1,'background-call','sleep 600','succeeded',
                    '','',0,clock_timestamp(),clock_timestamp(),clock_timestamp()
                FROM runs r JOIN conversations c ON c.id=r.conversation_id WHERE r.id=@run
                RETURNING id, owner_user_id, agent_id, conversation_id, run_id)
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,steer_on_complete,status,started_at)
            SELECT gen_random_uuid(),owner_user_id,agent_id,conversation_id,run_id,id,'sleep 600',FALSE,'running',clock_timestamp() FROM call;
            """, ("run", working2));
        using (var refused = await client.DeleteAsync($"/api/conversations/{kept.Id}?discardQueue=true"))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("queued", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", working2));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", kept.Id));
        Assert.Equal("boundary:Steering not delivered,queued:Still waiting", await ScalarAsync<string>(cs, """
            SELECT string_agg(disposition || ':' || content, ',' ORDER BY disposition) FROM run_steering_requests
            WHERE conversation_id=@id AND delivery_status='pending';
            """, kept.Id));
        Assert.Equal(["Still waiting"], (await fixture.LiveStateAsync(kept.Id)).GetProperty("queuedTurns").EnumerateArray()
            .Select(entry => entry.GetProperty("content").GetString()!));

        // The stop itself (what the deletion does once nothing else refuses it) keeps the queue: the run is stopped,
        // nothing follows it, and what waited is listed as held, undelivered steering included.
        var queue = fixture.Factory.Services.GetRequiredService<ConversationTurnQueueService>();
        var cancellation = fixture.Factory.Services.GetRequiredService<RunCancellationCoordinator>();
        Assert.True(await queue.StopAndHoldAsync(fixture.Owner, kept.Id, cancellation, TestContext.Current.CancellationToken));
        Assert.False(await queue.StopAndHoldAsync(fixture.Owner, kept.Id, cancellation, TestContext.Current.CancellationToken));
        Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", working2));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", kept.Id));
        var held = await fixture.LiveStateAsync(kept.Id);
        Assert.Equal("stopped", held.GetProperty("queueHold").GetString());
        Assert.Equal(["Steering not delivered", "Still waiting"], held.GetProperty("queuedTurns").EnumerateArray()
            .Select(entry => entry.GetProperty("content").GetString()!).Order());
        // The deletion is still refused (the job), and without the choice a held queue refuses it by itself.
        using (var refused = await client.DeleteAsync($"/api/conversations/{kept.Id}?discardQueue=true"))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        await ExecuteAsync(cs, "UPDATE exec_jobs SET status='cancelled', completed_at=clock_timestamp(), process_settled_at=clock_timestamp() WHERE conversation_id=@id", ("id", kept.Id));
        await ConflictAsync(client.DeleteAsync($"/api/conversations/{kept.Id}"), "queue_not_empty");
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id AND delivery_status='pending'", kept.Id));

        // Kept after all: the person's next message is a turn, and the held queue follows it in order.
        Guid next;
        using (var turn = await client.PostAsJsonAsync($"/api/conversations/{kept.Id}/turns", new { content = "Go on", requestId = "kept-3" }))
        {
            Assert.True(turn.StatusCode == HttpStatusCode.Accepted, await turn.Content.ReadAsStringAsync());
            next = (await turn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("id").GetGuid();
        }
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", next));
        var followed = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", kept.Id);
        Assert.Equal("Still waiting", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user' AND run_sequence=0", followed));
        var following = await fixture.LiveStateAsync(kept.Id);
        Assert.False(following.TryGetProperty("queueHold", out _));
        Assert.Equal(["Steering not delivered"], following.GetProperty("queuedTurns").EnumerateArray().Select(entry => entry.GetProperty("content").GetString()!));

        // Or deleted after all: the same request stops what works now and takes the rest of the queue with the conversation.
        using (var deleted = await client.DeleteAsync($"/api/conversations/{kept.Id}?discardQueue=true"))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id=@id", kept.Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE conversation_id=@id", kept.Id));
    }

    // A held queue blocks nothing an idle conversation offers (the web enables these while one is held): the context
    // can be cleared or compacted with the queue left as it is, and an edited message is a turn like any other the
    // person sends, which the held messages follow.
    [PostgreSqlFact]
    public async Task AHeldQueueLeavesClearCompactAndEditAndResendWorkingAndFollowsTheEditedTurn()
    {
        // Edit and resend resolves the conversation's workspace (a coding conversation restores files there).
        var workspace = Path.Combine(Path.GetTempPath(), $"harness-queue-held-{Guid.NewGuid():N}");
        try
        {
            await using var fixture = await Fixture.CreateAsync("queue-held-idle-actions", workspaceRoot: workspace);
            await HeldQueueIdleActionsAsync(fixture);
        }
        finally { if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true); }
    }

    private static async Task HeldQueueIdleActionsAsync(Fixture fixture)
    {
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var first = await fixture.StartRunAsync("First question");
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", first));
        var stopped = await fixture.StartRunAsync("Second question");
        await EnqueueAsync(client, conversation.Id, "Typed while it worked", "held-1");
        var queue = fixture.Factory.Services.GetRequiredService<ConversationTurnQueueService>();
        var cancellation = fixture.Factory.Services.GetRequiredService<RunCancellationCoordinator>();
        Assert.True(await queue.StopAndHoldAsync(fixture.Owner, conversation.Id, cancellation, TestContext.Current.CancellationToken));
        Assert.Equal("stopped", (await fixture.LiveStateAsync(conversation.Id)).GetProperty("queueHold").GetString());
        async Task AssertHeldAsync()
        {
            var state = await fixture.LiveStateAsync(conversation.Id);
            Assert.Equal("stopped", state.GetProperty("queueHold").GetString());
            Assert.Equal(["Typed while it worked"], state.GetProperty("queuedTurns").EnumerateArray().Select(entry => entry.GetProperty("content").GetString()!));
            Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id));
        }

        // Compact and Clear are not refused for the queue, start no turn and leave it held.
        using (var compact = await client.PostAsync($"/api/conversations/{conversation.Id}/compactions", null))
            Assert.DoesNotContain("queue", await compact.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await AssertHeldAsync();
        using (var clear = await client.PostAsync($"/api/conversations/{conversation.Id}/context-reset", null))
            Assert.True(clear.IsSuccessStatusCode, await clear.Content.ReadAsStringAsync());
        await AssertHeldAsync();

        // Edit and resend of the first message: its turn starts at once, and the held message is the turn after it.
        Guid edited;
        using (var edit = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/edit-turn",
                   new { runId = first, content = "First question, reworded", requestId = "held-edit" }))
        {
            var text = await edit.Content.ReadAsStringAsync();
            Assert.True(edit.StatusCode == HttpStatusCode.Accepted, text);
            using var body = JsonDocument.Parse(text);
            edited = body.RootElement.GetProperty("run").GetProperty("id").GetGuid();
        }
        var during = await fixture.LiveStateAsync(conversation.Id);
        Assert.False(during.TryGetProperty("queueHold", out _));
        Assert.Equal(["Typed while it worked"], during.GetProperty("queuedTurns").EnumerateArray().Select(entry => entry.GetProperty("content").GetString()!));
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", edited));
        var followed = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id);
        Assert.Equal("Typed while it worked", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user' AND run_sequence=0", followed));
        // Nothing waits any more (the live state omits an empty queue).
        Assert.False((await fixture.LiveStateAsync(conversation.Id)).TryGetProperty("queuedTurns", out _));
    }

    // Messages queued before the run asked are ordinary turns: they are sent in order, and the question stays open. Its answer,
    // given while a run works, is accepted at once and goes before every message that waits, whatever kind of provider works.
    [PostgreSqlTheory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData("codex")]
    public async Task AnOpenQuestionDoesNotHoldTheQueueAndItsAnswerGoesBeforeIt(string providerType)
    {
        await using var fixture = await Fixture.CreateAsync("queue-question");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var asking = await fixture.StartRunAsync("Work", providerType);
        await EnqueueAsync(client, conversation.Id, "First", "held-1");
        await EnqueueAsync(client, conversation.Id, "Second", "held-2");

        async Task<(Guid Run, string Content)> NextAsync()
        {
            var run = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status IN ('queued','running')", conversation.Id);
            return (run, await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user' AND run_sequence=0", run));
        }
        async Task EndAsync(Guid run) =>
            await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        async Task<Guid[]> OpenAsync() => await ScalarAsync<Guid[]>(cs,
            "SELECT COALESCE(array_agg(tool_execution_id), '{}') FROM pending_user_questions WHERE conversation_id=@id", conversation.Id);

        var question = await AskAndEndAsync(cs, asking, 1);
        var first = await NextAsync();
        Assert.Equal("First", first.Content);
        Assert.Equal([question], await OpenAsync());
        await fixture.SetRunningAsync(first.Run, providerType);
        var state = await fixture.LiveStateAsync();
        Assert.False(state.TryGetProperty("queueHold", out _));
        Assert.Equal(["Second"], state.GetProperty("queuedTurns").EnumerateArray().Select(entry => entry.GetProperty("content").GetString()!));

        // Files and skills are not part of an answer, and a question that is not open takes none.
        var queue = $"/api/conversations/{conversation.Id}/queue";
        using (var withFile = await client.PostAsJsonAsync(queue,
                   new { content = "Blue", requestId = "answer-0", answerToQuestionId = question, attachmentIds = new[] { Guid.NewGuid() } }))
            Assert.Equal(HttpStatusCode.BadRequest, withFile.StatusCode);
        await ConflictAsync(client.PostAsJsonAsync(queue, new { content = "Blue", requestId = "answer-0", answerToQuestionId = Guid.NewGuid() }), "stale_question");
        Assert.Equal([question], await OpenAsync());

        // Accepted once, also when the request is repeated; the question is over in the same commit.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var answered = await client.PostAsJsonAsync(queue, new { content = "Blue", requestId = "answer-1", answerToQuestionId = question });
            Assert.True(answered.StatusCode == HttpStatusCode.Accepted, await answered.Content.ReadAsStringAsync());
            Assert.Equal("answered", (await answered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString());
            Assert.Empty(await OpenAsync());
        }
        using (var changed = await client.PostAsJsonAsync(queue, new { content = "Red", requestId = "answer-1", answerToQuestionId = question }))
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        await ConflictAsync(client.PostAsJsonAsync(queue, new { content = "Blue", requestId = "answer-2", answerToQuestionId = question }), "stale_question");
        Assert.Equal(1L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM run_steering_requests WHERE run_id=@id AND disposition='boundary' AND delivery_status='pending' AND content='Blue'", first.Run));

        // The run ends before it took the answer: the answer is the next turn, then the queue goes on.
        await EndAsync(first.Run);
        var answer = await NextAsync();
        Assert.Equal("Blue", answer.Content);
        using (var replay = await client.PostAsJsonAsync(queue, new { content = "Blue", requestId = "answer-1", answerToQuestionId = question }))
            Assert.Equal(answer.Run, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid());
        await EndAsync(answer.Run);
        var second = await NextAsync();
        Assert.Equal("Second", second.Content);
        await EndAsync(second.Run);
        Assert.Equal(4L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));
    }

    // Two questions are open and no run works: each answer is the turn that answers its own question and leaves the other.
    [PostgreSqlFact]
    public async Task EachOfSeveralOpenQuestionsIsAnsweredOnItsOwn()
    {
        await using var fixture = await Fixture.CreateAsync("queue-questions");
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var older = await AskAndEndAsync(cs, await fixture.StartRunAsync("Work"), 1);
        var newer = await AskAndEndAsync(cs, await fixture.StartRunAsync("Go on without it"), 2);
        async Task<Guid> OpenAsync() => await ScalarAsync<Guid>(cs, "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@id", conversation.Id);
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));

        // The queue endpoint admits an answer as its turn when nothing works, the turn endpoint always does.
        using (var answered = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/queue",
                   new { content = "Blue", requestId = "answer-newer", answerToQuestionId = newer }))
        {
            Assert.True(answered.StatusCode == HttpStatusCode.Accepted, await answered.Content.ReadAsStringAsync());
            var body = await answered.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("turn", body.GetProperty("disposition").GetString());
            await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run",
                ("run", body.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid()));
        }
        Assert.Equal(older, await OpenAsync());
        using (var answered = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                   new { content = "Red", requestId = "answer-older", answerToQuestionId = older }))
            Assert.Equal(HttpStatusCode.Accepted, answered.StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));
    }

    // A turn starts while a further message is being queued behind a held queue: the message waited for the ended run's lock,
    // then still read the queue as of before the wait. It joined the ended run and took the turn's later messages back to it.
    [PostgreSqlFact]
    public async Task AMessageQueuedWhileTheHeldQueueIsSentJoinsTheRunThatWasFormed()
    {
        await using var fixture = await Fixture.CreateAsync("queue-send-race", scoped: true);
        var (client, cs, conversation) = (fixture.Client, fixture.ConnectionString, fixture.Conversation);
        var stopped = await fixture.StartRunAsync("Which one?");
        await EnqueueAsync(client, conversation.Id, "Second", "race-2");
        await EnqueueAsync(client, conversation.Id, "Third", "race-3");
        var queue = fixture.Factory.Services.GetRequiredService<ConversationTurnQueueService>();
        var cancellation = fixture.Factory.Services.GetRequiredService<RunCancellationCoordinator>();
        Assert.True(await queue.StopAndHoldAsync(fixture.Owner, conversation.Id, cancellation, TestContext.Current.CancellationToken));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var sending = new NpgsqlConnection(cs);
        await sending.OpenAsync(timeout.Token);
        Task<JsonElement> late;
        var formed = Guid.NewGuid();
        await using (var transaction = await sending.BeginTransactionAsync(timeout.Token))
        {
            // What the promotion does with the first waiting message, under the lock of the run that holds the queue.
            await using (var send = new NpgsqlCommand("""
                SELECT 1 FROM runs WHERE id=@stopped FOR UPDATE;
                INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@formed, @owner, @conversation, 'queued');
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (gen_random_uuid(), @owner, @conversation, @formed, 0, 'user', 'Second');
                DELETE FROM run_steering_requests WHERE run_id=@stopped AND request_id='race-2';
                UPDATE run_steering_requests SET run_id=@formed WHERE run_id=@stopped AND delivery_status='pending';
                """, sending, transaction))
            {
                send.Parameters.AddWithValue("stopped", stopped);
                send.Parameters.AddWithValue("formed", formed);
                send.Parameters.AddWithValue("owner", fixture.Owner);
                send.Parameters.AddWithValue("conversation", conversation.Id);
                await send.ExecuteNonQueryAsync(timeout.Token);
            }
            late = EnqueueAsync(client, conversation.Id, "Fourth", "race-4");
            await fixture.WaitForBlockedAsync(1, "FROM runs", timeout.Token);
            await transaction.CommitAsync(timeout.Token);
        }
        await late.WaitAsync(timeout.Token);
        Assert.Equal("Third,Fourth", await ScalarAsync<string>(cs, """
            SELECT string_agg(content, ',' ORDER BY created_at, id) FROM run_steering_requests
            WHERE run_id=@id AND disposition='queued' AND delivery_status='pending'
            """, formed));
        Assert.Equal(0L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM run_steering_requests WHERE run_id=@id AND delivery_status='pending'", stopped));
    }

    /// <summary>The run's last act is an ask_user question, saved with its end as the run worker saves it.</summary>
    private static async Task<Guid> AskAndEndAsync(string connectionString, Guid run, int sequence)
    {
        var execution = Guid.NewGuid();
        await ExecuteAsync(connectionString, """
            WITH call AS (
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,
                    provider_turn_id,provider_tool_name,provider_arguments_json,provider_result_content,command,status,exit_code,requested_at,completed_at)
                SELECT @execution,r.owner_user_id,c.agent_id,r.conversation_id,r.id,@sequence,1,'ask-' || @sequence,
                    gen_random_uuid(),'ask_user','{"question":"Which one?"}','{"status":"awaiting_user"}','ask_user','succeeded',0,clock_timestamp(),clock_timestamp()
                FROM runs r JOIN conversations c ON c.id=r.conversation_id WHERE r.id=@run
                RETURNING conversation_id, owner_user_id, run_id, id)
            INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
            SELECT conversation_id, owner_user_id, run_id, id FROM call;
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
            """, ("execution", execution), ("run", run), ("sequence", sequence));
        return execution;
    }

    private static async Task<JsonElement> EnqueueAsync(HttpClient client, Guid conversationId, string content, string requestId, params Guid[] attachmentIds)
    {
        using var response = await client.PostAsJsonAsync($"/api/conversations/{conversationId}/queue", new { content, requestId, attachmentIds });
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> SteerAsync(HttpClient client, Guid runId, string content, string requestId)
    {
        using var response = await client.PostAsJsonAsync($"/api/runs/{runId}/steer", new { content, requestId });
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disposition").GetString()!;
    }

    private static async Task ConflictAsync(Task<HttpResponseMessage> request, string code)
    {
        using var response = await request;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _applicationName;

        private Fixture(string connectionString, string applicationName, DatabaseApplicationFactory factory, HttpClient client, Guid owner,
            ConversationResponse conversation)
        {
            (ConnectionString, _applicationName, Factory, Client, Owner, Conversation) = (connectionString, applicationName, factory, client, owner, conversation);
        }

        internal string ConnectionString { get; }
        internal DatabaseApplicationFactory Factory { get; }
        internal HttpClient Client { get; }
        internal Guid Owner { get; }
        internal ConversationResponse Conversation { get; }

        /// <summary><paramref name="scoped"/>: the server's sessions carry a name of this fixture's own, so a barrier
        /// that waits for blocked sessions sees only them.</summary>
        internal static async Task<Fixture> CreateAsync(string name, bool scoped = false, string? workspaceRoot = null)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var applicationName = $"{name}-{Guid.NewGuid():N}";
            var serverCs = scoped ? new NpgsqlConnectionStringBuilder(cs) { ApplicationName = applicationName }.ConnectionString : cs;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(serverCs, applicationName, "Turn Queue"));
            var factory = new DatabaseApplicationFactory(serverCs, owner, workspaceRoot);
            var client = factory.CreateClient();
            return new(cs, applicationName, factory, client, owner.Id, await PostgresTestSupport.CreateConversation(client));
        }

        /// <summary>Admits a turn and marks its run as executing on a provider of the given type.</summary>
        internal async Task<Guid> StartRunAsync(string content, string providerType = ProviderTypes.LlamaCpp)
        {
            using var response = await Client.PostAsJsonAsync($"/api/conversations/{Conversation.Id}/turns", new { content });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var run = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("id").GetGuid();
            await SetRunningAsync(run, providerType);
            return run;
        }

        internal async Task SetRunningAsync(Guid run, string providerType)
        {
            // A natively steerable run needs a conversation provider of that kind (RunSteeringService reads the run's).
            if (providerType == "codex")
                await ExecuteAsync(ConnectionString, """
                    INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                    SELECT gen_random_uuid(), @owner, 'Steerable', 'codex', NULL, 'test-model', 120, TRUE, 0, '{}'::jsonb
                    WHERE NOT EXISTS (SELECT 1 FROM providers WHERE owner_user_id=@owner AND name='Steerable');
                    UPDATE conversations SET provider_id=(SELECT id FROM providers WHERE owner_user_id=@owner AND name='Steerable')
                    WHERE id=@conversation;
                    """, ("owner", Owner), ("conversation", Conversation.Id));
            await ExecuteAsync(ConnectionString, "UPDATE runs SET status='running', started_at=clock_timestamp(), provider_type=@type WHERE id=@run",
                ("run", run), ("type", providerType));
        }

        internal async Task<JsonElement> LiveStateAsync(Guid? conversationId = null)
        {
            using var stream = await Client.GetAsync($"/api/conversations/{conversationId ?? Conversation.Id}/events", HttpCompletionOption.ResponseHeadersRead);
            stream.EnsureSuccessStatusCode();
            await using var body = await stream.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(body);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return (await SseFrames.NextAsync(reader, "conversation-state", limit.Token)).Data;
        }

        /// <summary>Waits until <paramref name="count"/> of the server's sessions wait for a lock in a statement like <paramref name="query"/>.</summary>
        internal async Task WaitForBlockedAsync(int count, string query, CancellationToken cancellationToken)
        {
            await using var monitor = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await monitor.OpenAsync(cancellationToken);
            await using var waiting = new NpgsqlCommand("""
                SELECT count(*) FROM pg_stat_activity
                WHERE application_name=@application AND wait_event_type='Lock' AND query LIKE '%' || @query || '%';
                """, monitor);
            waiting.Parameters.AddWithValue("application", _applicationName);
            waiting.Parameters.AddWithValue("query", query);
            while ((long)(await waiting.ExecuteScalarAsync(cancellationToken))! < count)
                await Task.Delay(10, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
        }
    }
}
