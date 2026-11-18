using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// A scripted orchestration against a live model with the real run, wake, subagent and job workers in process:
/// the root creates two subagents in one turn and waits for all; one of them asks its parent a question and waits;
/// the root answers; then the root resumes a finished member with a follow-up. Opt-in (model calls cost provider time):
/// the provider is chosen by environment (<see cref="LiveProvider"/>: TensorFold, or a vLLM provider as production configures
/// Wizards vLLM); exec runs only harmless commands (<see cref="ScenarioRuntime"/>). Prints activations, tool calls and tokens
/// per conversation for the record (review/subagents/implementation-r1.md). The private schema keeps the workers'
/// every-owner passes (interrupted-run recovery among them) away from other tests.
/// </summary>
public sealed class SubagentLiveScenarioTests(ITestOutputHelper output)
{
    private const string Request = """
        Use subagents for this, exactly as follows, and do not do the work yourself.
        1. In one turn, create two subagents with the subagent tool:
           - title "Capital", prompt: "What is the capital of Australia? Reply with the city name only."
           - title "Arithmetic", prompt: "Before you compute anything, ask your parent (team send to parent) whether they want the result in words or in digits, then team wait. When the answer arrives, compute 17*23 in that format and reply with the result only."
           Then call subagent wait with for "all".
        2. When the Arithmetic subagent asks its question, answer it with subagent send: "digits". Then subagent wait for all again.
        3. When both reports have arrived, continue the Arithmetic subagent with subagent send (do not create a new one):
           "Now also compute 19*21, digits only." Then subagent wait.
        4. When its second report arrives, reply to me with one line: the capital, 17*23 and 19*21.
        """;

    [Fact]
    public Task TwoChildrenWaitAllAQuestionAndAResumeAgainstALiveModel() =>
        RunScenarioAsync(output, Request, null, async (cs, token) =>
            Assert.True(await ScalarAsync<long>(cs, "SELECT count(*) FROM team_members", token) >= 2));

    /// <summary>
    /// Runs <paramref name="request"/> as the user's turn in a new chat conversation against the live model, with the real
    /// workers, until nothing can run, then records each conversation's activations, tokens and tool calls (name:action, !
    /// for a failed one), every failed call with its arguments, and the final answer; <paramref name="verify"/> checks the
    /// outcome. <paramref name="settings"/>: subagent settings to set first (an UPDATE's SET list), or null.
    /// </summary>
    internal static async Task RunScenarioAsync(ITestOutputHelper output, string request, string? settings,
        Func<string, CancellationToken, Task> verify)
    {
        var live = LiveProvider.Require();
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = live.Configuration(cs, $"subagent-live-{Guid.NewGuid():N}");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        var workspace = Directory.CreateTempSubdirectory("harness-subagent-live-").FullName;
        var started = DateTime.UtcNow;
        try
        {
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await live.PrepareDatabaseAsync(connection, token);
                if (settings is not null)
                {
                    await using var limits = new NpgsqlCommand($"UPDATE subagent_settings SET {settings}", connection);
                    await limits.ExecuteNonQueryAsync(token);
                }
            }
            var runtime = new ScenarioRuntime(TestWorkspaces.Create(workspace));
            await using var factory = new DatabaseApplicationFactory(cs, owner, workspace, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
                live.ConfigureServices(services);
                services.AddHostedService<RunWorker>();
                services.AddHostedService<ConversationWakeWorker>();
                services.AddHostedService<SubagentWorker>();
                services.AddHostedService<ExecJobWorker>();
            });
            using var client = factory.CreateClient();
            factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
            await live.RegisterAsync(client, token);
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await live.UseAsync(cs, conversation.Id, token);
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = request, requestId = "live-scenario" }, token))
                Assert.Equal(System.Net.HttpStatusCode.Accepted, admitted.StatusCode);

            // Done when nothing is queued or running and no wake can start a run, for a quiet interval.
            var deadline = DateTime.UtcNow.AddMinutes(25);
            var quietSince = (DateTime?)null;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                var busy = await ScalarAsync<bool>(cs, $"""
                    SELECT EXISTS(SELECT 1 FROM runs WHERE status IN ('queued','running'))
                        OR EXISTS(SELECT 1 FROM subagent_tasks WHERE reported_at IS NULL)
                        OR EXISTS(SELECT 1 FROM conversation_wakes wake WHERE wake.delivered_at IS NULL AND wake.wake_at <= clock_timestamp()
                            AND {ConversationWakeStore.AutonomousWakeSql})
                    """, token);
                if (busy) { quietSince = null; continue; }
                quietSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(12)) break;
            }
            await using var read = new NpgsqlConnection(cs);
            await read.OpenAsync(token);
            // Tokens are each run's sum over all its provider calls (one activation repeats the fixed prefix once per call).
            await using var summary = new NpgsqlCommand("""
                SELECT COALESCE(m.handle,'root'),count(DISTINCT r.id),COALESCE(sum(r.prompt_tokens),0),COALESCE(sum(r.completion_tokens),0),
                    COALESCE(sum(extract(epoch FROM r.completed_at-r.started_at)),0)::numeric(10,1),
                    (SELECT string_agg(te.provider_tool_name || ':' || COALESCE(CASE WHEN te.provider_arguments_json IS JSON OBJECT THEN te.provider_arguments_json::jsonb->>'action' ELSE '?' END,'')
                        || CASE WHEN te.status='succeeded' THEN '' ELSE '!' END, ' ' ORDER BY te.sequence)
                        FROM tool_executions te WHERE te.conversation_id=c.id),
                    string_agg(DISTINCT r.status, ','),COALESCE(sum(r.cached_prompt_tokens),0),
                    (SELECT count(DISTINCT te.provider_turn_id) FROM tool_executions te WHERE te.conversation_id=c.id)
                FROM conversations c JOIN runs r ON r.conversation_id=c.id LEFT JOIN team_members m ON m.conversation_id=c.id
                GROUP BY c.id,m.handle,m.created_at ORDER BY m.created_at NULLS FIRST;
                """, read);
            await using (var reader = await summary.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    Record(output, $"{reader.GetString(0)}: runs {reader.GetInt64(1)}, tool turns {reader.GetInt64(8)}, prompt {reader.GetInt64(2)} " +
                        $"(cached {reader.GetInt64(7)}), completion {reader.GetInt64(3)}, " +
                        $"run seconds {reader.GetDecimal(4)}, statuses {reader.GetString(6)}, tools [{(reader.IsDBNull(5) ? "" : reader.GetString(5))}]");
            await using var final = new NpgsqlCommand("""
                SELECT content FROM messages WHERE conversation_id=@c AND role='assistant' ORDER BY created_at DESC LIMIT 1
                """, read);
            final.Parameters.AddWithValue("c", conversation.Id);
            Record(output, "Final answer: " + (await final.ExecuteScalarAsync(token) as string ?? "(none)"));
            Record(output, $"Provider {live.Label}; wall {(DateTime.UtcNow - started).TotalSeconds:F0} s");
            await using (var failed = new NpgsqlCommand("""
                SELECT COALESCE(m.handle,'root'),te.provider_tool_name,COALESCE(te.provider_arguments_json,''),te.status,COALESCE(te.error,'')
                FROM tool_executions te LEFT JOIN team_members m ON m.conversation_id=te.conversation_id
                WHERE te.status<>'succeeded' ORDER BY te.requested_at,te.sequence;
                """, read))
            await using (var reader = await failed.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    Record(output, $"  {reader.GetString(0)} {reader.GetString(1)} {reader.GetString(2)} -> {reader.GetString(3)}: " +
                        TextBounds.Truncate(reader.GetString(4).ReplaceLineEndings(" "), 300));
            await verify(cs, token);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }

    // Test output, and a line in HARNESS_TEST_SUBAGENT_RECORD when set (passing tests' output is not shown by default).
    internal static void Record(ITestOutputHelper output, string line)
    {
        output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("HARNESS_TEST_SUBAGENT_RECORD") is { Length: > 0 } path)
            File.AppendAllText(path, line + Environment.NewLine);
    }

    internal static async Task<T> ScalarAsync<T>(string cs, string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(token))!;
    }
}
