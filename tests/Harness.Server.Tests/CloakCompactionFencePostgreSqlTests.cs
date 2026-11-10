using System.Net.Http.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private static async Task WaitForCloakFenceBlockAsync(NpgsqlConnection monitor, int holder, int waiter, CancellationToken token)
    {
        await using var wait = new NpgsqlCommand("SELECT @holder=ANY(pg_blocking_pids(@waiter))", monitor);
        wait.Parameters.AddWithValue("holder", holder);
        wait.Parameters.AddWithValue("waiter", waiter);
        while (await wait.ExecuteScalarAsync(token) is not true) await Task.Delay(10, token);
    }

    private static async Task<(Guid Owner, Guid Account, Guid Binding, Guid Conversation, Guid Child)> CreateCloakFenceFixtureAsync(string cs)
    {
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
            $"cloak-compaction-fence-{Guid.NewGuid():N}", "Cloak compaction fence"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var response = await client.PostAsJsonAsync($"/api/agents/{conversation.AgentId}/conversations", new { title = "Mapped Cloak child" });
            response.EnsureSuccessStatusCode();
            var child = (await response.Content.ReadFromJsonAsync<ConversationResponse>())!;
            var account = Guid.NewGuid();
            var binding = Guid.NewGuid();
            await InsertRoutingAsync(cs, owner.Id, account, binding, conversation.AgentId, conversation.Id, routingMode: "subconversation");
            var observed = DateTime.UtcNow.AddMinutes(1);
            await ApplyFullVisibilityForFixtureAsync(cs, owner.Id, account, null, true, null, observed);
            await ApplyCloakToolTopologyAsync(cs, owner.Id, account, "subconversation_available", observed.AddSeconds(1), "mapped-child");
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using var mapping = new NpgsqlCommand("""
                INSERT INTO channel_binding_subconversations(id,owner_user_id,binding_id,agent_id,native_subconversation_id,conversation_id)
                VALUES(gen_random_uuid(),@owner,@binding,@agent,'mapped-child',@child);
                """, connection);
            mapping.Parameters.AddWithValue("owner", owner.Id);
            mapping.Parameters.AddWithValue("binding", binding);
            mapping.Parameters.AddWithValue("agent", conversation.AgentId);
            mapping.Parameters.AddWithValue("child", child.Id);
            await mapping.ExecuteNonQueryAsync();
            return (owner.Id, account, binding, conversation.Id, child.Id);
        }
        catch
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            throw;
        }
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CloakCompactionFencePostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task CloakCompactionFenceWaitsBeforeHoldingTheConversationNeededByBindingEdits()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var fixture = await CreateCloakFenceFixtureAsync(cs);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                var token = deadline.Token;
                await using var editor = new NpgsqlConnection(cs);
                await using var publisher = new NpgsqlConnection(cs);
                await using var monitor = new NpgsqlConnection(cs);
                await editor.OpenAsync(token);
                await publisher.OpenAsync(token);
                await monitor.OpenAsync(token);
                await using var edit = await editor.BeginTransactionAsync(token);
                await using var publication = await publisher.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
                await using (var hold = new NpgsqlCommand("""
                    SELECT id FROM users WHERE id=@owner FOR NO KEY UPDATE;
                    SELECT id FROM channel_accounts WHERE id=@account FOR UPDATE;
                    SELECT id FROM channel_bindings WHERE id=@binding FOR UPDATE;
                    """, editor, edit))
                {
                    hold.Parameters.AddWithValue("owner", fixture.Owner);
                    hold.Parameters.AddWithValue("account", fixture.Account);
                    hold.Parameters.AddWithValue("binding", fixture.Binding);
                    await hold.ExecuteNonQueryAsync(token);
                }
                var pending = CompactionPublicationGuard.LockCloakCatalogAsync(publisher, publication,
                    fixture.Owner, fixture.Conversation, token);
                try
                {
                    await WaitForCloakFenceBlockAsync(monitor, editor.ProcessID, publisher.ProcessID, token);
                    Assert.False(pending.IsCompleted);
                    // The management transaction can still acquire its conversation
                    // after account/binding ownership; the publisher cannot invert it.
                    await using (var rename = new NpgsqlCommand("""
                        SET LOCAL lock_timeout='2s';
                        UPDATE conversations SET title='Cloak binding edit completed'
                        WHERE id=@conversation AND owner_user_id=@owner;
                        """, editor, edit))
                    {
                        rename.Parameters.AddWithValue("conversation", fixture.Conversation);
                        rename.Parameters.AddWithValue("owner", fixture.Owner);
                        await rename.ExecuteNonQueryAsync(token);
                    }
                    await edit.CommitAsync(token);
                    await pending;
                    await publication.CommitAsync(token);
                }
                finally
                {
                    await deadline.CancelAsync();
                    try { await pending; }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                }
                Assert.Equal("Cloak binding edit completed",
                    await ScalarAsync<string>(cs, "SELECT title FROM conversations WHERE id=@id", fixture.Conversation));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, fixture.Owner); }
        }

        [PostgreSqlTheory]
        [InlineData("account")]
        [InlineData("binding")]
        [InlineData("child")]
        public async Task CloakCompactionFenceProtectsIneligibleMappedRowsAgainstConcurrentMutation(string target)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var fixture = await CreateCloakFenceFixtureAsync(cs);
            try
            {
                await ExecuteAsync(cs, "UPDATE channel_accounts SET enabled=FALSE WHERE id=@id", fixture.Account);
                await ExecuteAsync(cs, "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", fixture.Binding);
                await ApplyCloakToolTopologyAsync(cs, fixture.Owner, fixture.Account, "subconversation_unavailable",
                    DateTime.UtcNow.AddMinutes(2), "mapped-child");
                Assert.Empty(await CloakToolService.ReadBindingsAsync(cs, fixture.Owner, fixture.Child, TestContext.Current.CancellationToken));

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                var token = deadline.Token;
                await using var publisher = new NpgsqlConnection(cs);
                await using var editor = new NpgsqlConnection(cs);
                await using var monitor = new NpgsqlConnection(cs);
                await publisher.OpenAsync(token);
                await editor.OpenAsync(token);
                await monitor.OpenAsync(token);
                await using var publication = await publisher.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
                await CompactionPublicationGuard.LockCloakCatalogAsync(publisher, publication, fixture.Owner, fixture.Child, token);
                var (sql, id) = target switch
                {
                    "account" => ("UPDATE channel_accounts SET enabled=TRUE WHERE id=@id", fixture.Account),
                    "binding" => ("UPDATE channel_bindings SET enabled=TRUE WHERE id=@id", fixture.Binding),
                    _ => ("DELETE FROM channel_binding_subconversations WHERE conversation_id=@id", fixture.Child)
                };
                await using var update = new NpgsqlCommand(sql, editor);
                update.Parameters.AddWithValue("id", id);
                var pending = update.ExecuteNonQueryAsync(token);
                try
                {
                    await WaitForCloakFenceBlockAsync(monitor, publisher.ProcessID, editor.ProcessID, token);
                    Assert.False(pending.IsCompleted);
                    await publication.CommitAsync(token);
                    Assert.Equal(1, await pending);
                }
                finally
                {
                    await deadline.CancelAsync();
                    try { await pending; }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, fixture.Owner); }
        }
    }
}
