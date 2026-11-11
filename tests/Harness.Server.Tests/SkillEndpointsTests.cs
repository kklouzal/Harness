using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillEndpointsTests
{
    [PostgreSqlFact]
    public Task DeletePurgesGuidanceAndCancelsAffectedRunAfterCommit() => WithdrawAsync(false, false);

    [PostgreSqlFact]
    public Task DeleteAfterCompactionRedactsArchivedLookupWithoutCancellingCurrentRun() => WithdrawAsync(true, false);

    [PostgreSqlFact]
    public Task CorrectionAfterCompactionRedactsArchivedLookupWithoutCancellingCurrentRun() => WithdrawAsync(true, true);

    private static async Task WithdrawAsync(bool compacted, bool correction)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skill-delete-{Guid.NewGuid():N}", "Skill delete"));
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var missing = Guid.NewGuid();
            using (var response = await client.GetAsync($"/api/agents/{missing}/skills/mining", ct))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await client.PostAsync($"/api/agents/{missing}/skills/mine", null, ct))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await client.PostAsync($"/api/agents/{missing}/skills/mining/retry", null, ct))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var message = Guid.NewGuid(); var run = Guid.NewGuid(); var tool = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','zebra evidence');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                """, connection))
            {
                seed.Parameters.AddWithValue("message", message); seed.Parameters.AddWithValue("conversation", conversation.Id);
                seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("owner", owner.Id); await seed.ExecuteNonQueryAsync(ct);
            }
            var evidenceMessage = message;
            if (correction)
            {
                // Correct a source in another conversation so the ordinary source
                // edit's own context invalidation cannot mask skill withdrawal.
                evidenceMessage = Guid.NewGuid();
                await using var source = new NpgsqlCommand("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Independent skill evidence');
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','zebra evidence');
                    """, connection);
                source.Parameters.AddWithValue("conversation", Guid.NewGuid()); source.Parameters.AddWithValue("owner", owner.Id);
                source.Parameters.AddWithValue("agent", conversation.AgentId); source.Parameters.AddWithValue("message", evidenceMessage);
                await source.ExecuteNonQueryAsync(ct);
            }
            var store = new SkillStore(cs); await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            StoredSkill skill;
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                skill = (await store.PublishAsync(connection, transaction, owner.Id, conversation.AgentId, SkillContractTests.Example,
                    [new("message", evidenceMessage, SkillContract.HashContent("zebra evidence"))], false, ct))!;
                Assert.NotNull(skill); await transaction.CommitAsync(ct);
            }
            await using (var delivery = new NpgsqlCommand("""
                INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status)
                  SELECT execution_scope_id,'test-window',@skill,1,@message,id,'accepted' FROM runs WHERE id=@run;
                UPDATE execution_scopes SET provider_continuation_id='retained-test',provider_continuation_fingerprint=repeat('a',64)
                  WHERE conversation_id=@conversation;
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                  provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,provider_result_content,command,status,exit_code,
                  requested_at,started_at,completed_at)
                VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'lookup',gen_random_uuid(),'skill_lookup','{}',@body,'skill_lookup','succeeded',0,
                  clock_timestamp(),clock_timestamp(),clock_timestamp());
                """, connection))
            {
                delivery.Parameters.AddWithValue("skill", skill.Id); delivery.Parameters.AddWithValue("message", message); delivery.Parameters.AddWithValue("run", run);
                delivery.Parameters.AddWithValue("conversation", conversation.Id); delivery.Parameters.AddWithValue("tool", tool); delivery.Parameters.AddWithValue("owner", owner.Id);
                delivery.Parameters.AddWithValue("agent", conversation.AgentId); delivery.Parameters.AddWithValue("body", $"{{\"skills\":[{{\"id\":\"{skill.Id:D}\",\"body\":\"PRIVATE_PROCEDURE_COPY\"}}]}}");
                await delivery.ExecuteNonQueryAsync(ct);
            }
            if (compacted)
            {
                await using var rebuild = new NpgsqlCommand($"""
                    INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,trigger_run_id,status,
                        cutoff_kind,cutoff_source_id,cutoff_created_at,source_unit_count,source_rendered_tokens,source_digest,
                        output_rendered_tokens,model,content,recent_content,completed_at,{PostgresTestSupport.CompactionProviderColumns})
                    VALUES(@compaction,@owner,@conversation,@run,'succeeded','ordinary_turn',@message,clock_timestamp(),
                        1,100,repeat('b',64),50,'test-model','Earlier work summarized without procedural bodies.','',clock_timestamp(),
                        {PostgresTestSupport.CompactionProviderValues});
                    UPDATE execution_scopes SET active_compaction_id=@compaction,provider_continuation_id='post-compaction-thread'
                        WHERE conversation_id=@conversation AND owner_user_id=@owner;
                    DELETE FROM skill_context_deliveries WHERE skill_id=@skill;
                    """, connection);
                rebuild.Parameters.AddWithValue("compaction", Guid.NewGuid()); rebuild.Parameters.AddWithValue("owner", owner.Id);
                rebuild.Parameters.AddWithValue("conversation", conversation.Id); rebuild.Parameters.AddWithValue("run", run);
                rebuild.Parameters.AddWithValue("message", message); rebuild.Parameters.AddWithValue("skill", skill.Id);
                await rebuild.ExecuteNonQueryAsync(ct);
            }
            if (correction)
            {
                await using var changed = new NpgsqlCommand("UPDATE messages SET content='Correction: the earlier technique was incomplete.' WHERE id=@id", connection);
                changed.Parameters.AddWithValue("id", evidenceMessage);
                await changed.ExecuteNonQueryAsync(ct);
            }
            else
            {
                var coordinator = factory.Services.GetRequiredService<RunCancellationCoordinator>();
                using var registration = coordinator.Register(run, ct);
                // Hold the skill as a concurrent source correction would. Deletion
                // must wait here before acquiring the affected run, avoiding inversion.
                await using var blocker = await connection.BeginTransactionAsync(ct);
                int blockerPid;
                await using (var lockSkill = new NpgsqlCommand("SELECT pg_backend_pid() FROM skills WHERE id=@id FOR UPDATE", connection, blocker))
                { lockSkill.Parameters.AddWithValue("id", skill.Id); blockerPid = (int)(await lockSkill.ExecuteScalarAsync(ct))!; }
                var deletion = client.DeleteAsync($"/api/agents/{conversation.AgentId}/skills/{skill.Id}", ct);
                var observedWait = false;
                var runWasLocked = false;
                HttpResponseMessage deletedResponse;
                try
                {
                    await using var observer = new NpgsqlConnection(cs);
                    await observer.OpenAsync(ct);
                    var deadline = System.Diagnostics.Stopwatch.StartNew();
                    while (!observedWait && deadline.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        await using var waiting = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE @blocker=ANY(pg_blocking_pids(pid)))", observer);
                        waiting.Parameters.AddWithValue("blocker", blockerPid);
                        observedWait = (bool)(await waiting.ExecuteScalarAsync(ct))!;
                        if (!observedWait) await Task.Delay(10, ct);
                    }
                    if (observedWait)
                    {
                        await using var runProbe = new NpgsqlCommand("SELECT id FROM runs WHERE id=@id FOR UPDATE NOWAIT", observer);
                        runProbe.Parameters.AddWithValue("id", run);
                        try { await runProbe.ExecuteScalarAsync(ct); }
                        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
                        { runWasLocked = true; }
                    }
                }
                finally
                {
                    await blocker.RollbackAsync(ct);
                    deletedResponse = await deletion;
                }
                using var deleted = deletedResponse;
                Assert.True(observedWait, "The deletion request never reached the held skill lock.");
                Assert.False(runWasLocked, "Deletion acquired the run before the held skill, opposing source correction lock order.");
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                Assert.Equal(!compacted, registration.Token.IsCancellationRequested);
            }
            await using var verify = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM skills WHERE id=@skill),
                  (SELECT count(*) FROM skill_revisions WHERE skill_id=@skill),
                  (SELECT count(*) FROM skill_context_deliveries WHERE skill_id=@skill),
                  (SELECT provider_result_content FROM tool_executions WHERE id=@tool),
                  (SELECT status FROM runs WHERE id=@run),
                  (SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id=@conversation),
                  (SELECT count(*) FROM skill_source_tombstones WHERE owner_user_id=@owner AND agent_id=@agent),
                  (SELECT error FROM runs WHERE id=@run);
                """, connection);
            verify.Parameters.AddWithValue("skill", skill.Id); verify.Parameters.AddWithValue("tool", tool); verify.Parameters.AddWithValue("run", run);
            verify.Parameters.AddWithValue("conversation", conversation.Id); verify.Parameters.AddWithValue("owner", owner.Id); verify.Parameters.AddWithValue("agent", conversation.AgentId);
            await using var reader = await verify.ExecuteReaderAsync(ct); Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(correction ? 1L : 0L, reader.GetInt64(0));
            Assert.Equal(correction ? 1L : 0L, reader.GetInt64(1));
            Assert.Equal(0L, reader.GetInt64(2));
            Assert.DoesNotContain("PRIVATE_PROCEDURE_COPY", reader.GetString(3)); Assert.Contains("withdrawn", reader.GetString(3));
            Assert.Equal(compacted ? "running" : "cancelled", reader.GetString(4));
            if (compacted) Assert.Equal("post-compaction-thread", reader.GetString(5));
            else Assert.True(reader.IsDBNull(5));
            Assert.Equal(1L, reader.GetInt64(6));
            // Nobody asked for the cancelled run to stop, so it says why, naming the skill as the Library did;
            // a run the deletion left running has nothing to say.
            if (compacted) Assert.True(reader.IsDBNull(7));
            else
            {
                const string reason = "Stopped because the learned skill \"Validate a zebra archive\" this run was using was deleted from the Skill Library. Send a message to continue without it.";
                Assert.Equal(reason, reader.GetString(7));
                await reader.CloseAsync();
                // What Chat reads for the run.
                using var shown = JsonDocument.Parse(await client.GetStringAsync($"/api/runs/{run}", ct));
                Assert.Equal("cancelled", shown.RootElement.GetProperty("status").GetString());
                Assert.Equal(reason, shown.RootElement.GetProperty("error").GetString());
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
