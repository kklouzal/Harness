using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task ExecuteOverlayAsync(Fixture fixture, string sql, Guid project, string pack)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("project", project);
        command.Parameters.AddWithValue("pack", pack);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("agent", fixture.AgentId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerNativePromptChangeCases
    {
        // A native (Codex, Claude Code) coding turn ran on the agent prompt it was given. Project-level
        // overlay changes during the turn (an upstream added, a language pack installed, the project
        // renamed) do not fail its final save; editing the agent's own prompt still does.
        [PostgreSqlTheory]
        [InlineData("upstream")]
        [InlineData("language_pack")]
        [InlineData("rename")]
        [InlineData("agent_prompt")]
        public async Task NativeCodingTurnSurvivesProjectOverlayChangesButNotAnAgentPromptEdit(string change)
        {
            var fixture = await CreateFixture();
            var project = Guid.NewGuid();
            var pack = "audit-" + Guid.NewGuid().ToString("N")[..12];
            try
            {
                await ConfigureCodexProvider(fixture);
                await ExecuteOverlayAsync(fixture, """
                    INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit)
                    VALUES (@project, @owner, 'Overlay project', 'main', 'ready', repeat('a', 40));
                    INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                    VALUES (@conversation, @project, @owner, @agent, 'harness/overlay-run', repeat('a', 40), 'pending');
                    INSERT INTO coding_conversations (conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
                    """, project, pack);
                string? sentPrompt = null;
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    sentPrompt = string.Join("\n", request.Messages.Select(message => message.Content));
                    await ExecuteOverlayAsync(fixture, change switch
                    {
                        "upstream" => """
                            INSERT INTO project_upstreams (project_id, owner_user_id, repository_owner, repository_name,
                                default_branch, branch_prefix)
                            VALUES (@project, @owner, 'example', 'overlay', 'main', 'harness/');
                            """,
                        "language_pack" => """
                            INSERT INTO language_pack_installations (pack_id, active_version, active_manifest_sha256,
                                active_language, active_notes, installed_at)
                            VALUES (@pack, '1.0.0', repeat('b', 64), 'Overlay language', 'Overlay notes.', clock_timestamp());
                            """,
                        "rename" => "UPDATE projects SET name='Renamed overlay project' WHERE id=@project;",
                        _ => "UPDATE agents SET system_prompt='An edited agent prompt' WHERE id=@agent;"
                    }, project, pack);
                    return new HarnessTurnResult("thread", "turn", "Coding answer", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed,
                        [new HarnessOutputItem(false, "Coding answer")]);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Unexpected remote request.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Task Run() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                if (change == "agent_prompt")
                {
                    var failure = await Assert.ThrowsAsync<InvalidOperationException>(Run);
                    Assert.Equal("Agent system prompt changed while the native provider turn was running.", failure.Message);
                }
                else
                {
                    await Run();
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var command = new NpgsqlCommand("""
                        SELECT r.status, scope.provider_continuation_id,
                               (SELECT content FROM messages WHERE run_id=r.id AND role='assistant')
                        FROM runs r JOIN execution_scopes scope ON scope.id=r.execution_scope_id WHERE r.id=@run;
                        """, connection);
                    command.Parameters.AddWithValue("run", claim.Id);
                    await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                    Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                    Assert.Equal("succeeded", reader.GetString(0));
                    Assert.Equal("thread", reader.GetString(1));
                    Assert.Equal("Coding answer", reader.GetString(2));
                }
                // The turn really ran with the coding overlay in its prompt.
                Assert.Contains(CodingOverlay.BlockOpen, sentPrompt, StringComparison.Ordinal);
            }
            finally
            {
                await ExecuteOverlayAsync(fixture, "DELETE FROM language_pack_installations WHERE pack_id=@pack;", project, pack);
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
