using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLookupDeliveryTests
{
    [PostgreSqlFact]
    public async Task CompletionAndUseAreAtomicAndDeliveryRechecksModeAndSource()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
            $"skill-lookup-delivery-{Guid.NewGuid():N}", "Skill delivery tests"));
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var source = Guid.NewGuid(); var run = Guid.NewGuid();
        var tools = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'delivery','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill lookup');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@source,@owner,@conversation,'user','zebra evidence');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                    VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("source", source);
                seed.Parameters.AddWithValue("run", run); await seed.ExecuteNonQueryAsync(ct);
            }
            for (var index = 0; index < tools.Length; index++)
            {
                await using var tool = new NpgsqlCommand("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,started_at)
                    VALUES(@id,@owner,@agent,@conversation,@run,@sequence,@sequence,@call,gen_random_uuid(),'skill_lookup','{}','skill_lookup','running',clock_timestamp());
                    """, connection);
                tool.Parameters.AddWithValue("id", tools[index]); tool.Parameters.AddWithValue("owner", owner.Id);
                tool.Parameters.AddWithValue("agent", agent); tool.Parameters.AddWithValue("conversation", conversation);
                tool.Parameters.AddWithValue("run", run); tool.Parameters.AddWithValue("sequence", index + 1);
                tool.Parameters.AddWithValue("call", $"lookup-{index}"); await tool.ExecuteNonQueryAsync(ct);
            }
            var store = new SkillStore(cs);
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            StoredSkill skill;
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                skill = (await store.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example,
                    [new("message", source, SkillContract.HashContent("zebra evidence"))], false, ct))!;
                Assert.NotNull(skill); await transaction.CommitAsync(ct);
            }
            var claim = new RunWorker.RunClaim(run, owner.Id, conversation, Guid.NewGuid(), "test", ProviderTypes.Vllm,
                new Uri("https://provider.test/"), "model", null, TimeSpan.FromSeconds(30));
            var accepted = await SkillLookupDelivery.CompleteAsync(cs, claim, agent, tools[0], store, [skill], ct);
            using (var result = JsonDocument.Parse(accepted))
            {
                Assert.Equal("matched", result.RootElement.GetProperty("status").GetString());
                Assert.Equal(skill.Body, result.RootElement.GetProperty("skills")[0].GetProperty("body").GetString());
            }
            var repeated = await SkillLookupDelivery.CompleteAsync(cs, claim, agent, tools[4], store, [skill], ct,
                currentPrompt: [HarnessMessage.Assistant(null, [new HarnessToolCall("known", SkillLookupTool.Name, "{}")]),
                    HarnessMessage.ToolResult("known", accepted)]);
            using (var result = JsonDocument.Parse(repeated))
            {
                var entry = result.RootElement.GetProperty("skills")[0];
                Assert.Equal("already_available", entry.GetProperty("delivery").GetString());
                Assert.False(entry.TryGetProperty("body", out _));
            }
            await using (var uses = new NpgsqlCommand("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@id", connection))
            { uses.Parameters.AddWithValue("id", skill.Id); Assert.Equal(2L, await uses.ExecuteScalarAsync(ct)); }
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SkillLookupDelivery.CompleteAsync(cs, claim, agent, tools[4], store, [skill], ct));
            // Force the final qualifying-use write to reject after completion SQL.
            // The tool result must roll back with it, rather than remain succeeded.
            await using (var conflict = new NpgsqlCommand("INSERT INTO skill_use_receipts(skill_id,receipt) VALUES(@id,@receipt)", connection))
            {
                conflict.Parameters.AddWithValue("id", skill.Id);
                conflict.Parameters.AddWithValue("receipt", $"lookup:{tools[1]}:{skill.Id}");
                await conflict.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => SkillLookupDelivery.CompleteAsync(cs, claim, agent, tools[1], store, [skill], ct));
            await using (var verify = new NpgsqlCommand("SELECT status,provider_result_content FROM tool_executions WHERE id=@id", connection))
            {
                verify.Parameters.AddWithValue("id", tools[1]);
                await using var reader = await verify.ExecuteReaderAsync(ct); Assert.True(await reader.ReadAsync(ct));
                Assert.Equal("running", reader.GetString(0)); Assert.True(reader.IsDBNull(1));
            }
            await store.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            var disabled = await SkillLookupDelivery.CompleteAsync(cs, claim, agent, tools[2], store, [skill], ct);
            using (var result = JsonDocument.Parse(disabled))
            {
                Assert.Equal("disabled", result.RootElement.GetProperty("status").GetString());
                Assert.Empty(result.RootElement.GetProperty("skills").EnumerateArray());
            }
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            await using (var correction = new NpgsqlCommand("UPDATE messages SET content='Correction: the zebra method was not reliable.' WHERE id=@id", connection))
            { correction.Parameters.AddWithValue("id", source); await correction.ExecuteNonQueryAsync(ct); }
            await Assert.ThrowsAsync<InvalidOperationException>(() => SkillLookupDelivery.CompleteAsync(cs, claim, agent, tools[3], store, [skill], ct));
            var nativeCompletion = typeof(RunWorker).GetMethod("PersistInlineSuccessAsync",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var persistInlineSuccess = nativeCompletion.CreateDelegate<Func<string, RunWorker.RunClaim,
                string?, string?, int, string?, string, IReadOnlyList<HarnessOutputItem>?, string?, string,
                Guid?, CancellationToken, ChannelVoiceOutboxWakeSignal?, bool, Guid[], Task>>();
            var completionTask = persistInlineSuccess(cs, claim, "obsolete-native-thread", "obsolete-native-turn", 6,
                null, "Stale completion", null, new string('a', 64), "", null, ct, null, true, []);
            await Assert.ThrowsAsync<InvalidOperationException>(() => completionTask);
            await using (var verify = new NpgsqlCommand("""
                SELECT r.status,s.provider_continuation_id,s.autonomous_epoch,t.status,t.provider_result_content
                FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id
                JOIN tool_executions t ON t.run_id=r.id AND t.id=@tool WHERE r.id=@run;
                """, connection))
            {
                verify.Parameters.AddWithValue("run", run); verify.Parameters.AddWithValue("tool", tools[3]);
                await using var reader = await verify.ExecuteReaderAsync(ct); Assert.True(await reader.ReadAsync(ct));
                Assert.Equal("cancelled", reader.GetString(0)); Assert.True(reader.IsDBNull(1)); Assert.Equal(1L, reader.GetInt64(2));
                Assert.Equal("execution_failed", reader.GetString(3)); Assert.DoesNotContain(skill.Body, reader.GetString(4));
            }
            await using (var receipts = new NpgsqlCommand("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@id", connection))
            { receipts.Parameters.AddWithValue("id", skill.Id); Assert.Equal(3L, await receipts.ExecuteScalarAsync(ct)); }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
