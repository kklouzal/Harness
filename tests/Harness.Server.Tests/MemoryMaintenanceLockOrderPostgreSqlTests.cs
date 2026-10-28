using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Conversation deletion locks the agent (key share) and the conversation, then cascades into the
// conversation's Dream pages, its maintenance runs and its messages; a message's BEFORE DELETE
// trigger deletes its Dream page. The cascade order follows FK trigger names (OIDs) and differs
// between databases, so the messages-first order is exercised explicitly. A Dream transaction holds
// its run row and must never then wait on a row a deleter holds: these barrier tests force the
// interleaving and fail with 40P01 when it does.
public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DreamProgressAndConcurrentConversationDeletionDoNotDeadlock(bool messagesFirst)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"maintenance-progress-delete-{Guid.NewGuid():N}",
            "Maintenance Progress Delete"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var response = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/messages",
                new { content = "I prefer tabs over spaces." });
            var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
            var (run, dreamApplication, dreamStore) = await ClaimConversationDreamAsync(
                connectionString, conversation.Id);
            var batch = (await dreamStore.LoadDreamMessageBatchAsync(run, 10)).Messages;
            Assert.Contains(batch, item => item.Id == message.Id);
            Assert.True(await dreamStore.CreateDreamPageAsync(run, batch, 1, null));
            var page = Assert.IsType<MemoryMaintenanceStore.DreamPage>(
                await dreamStore.LoadDueDreamPageAsync(run));
            const string fact = "The user prefers tabs.";

            await using var monitor = new NpgsqlConnection(connectionString);
            await monitor.OpenAsync(deadline.Token);
            // Barrier: an uncommitted candidate on the page (its FK holds a key share on the page,
            // and it conflicts with progress's own candidate). Progress stops with the run row
            // held, before it writes the receipts whose FKs take key shares on the messages.
            await using var barrier = new NpgsqlConnection(connectionString);
            await barrier.OpenAsync(deadline.Token);
            await using var barrierTransaction = await barrier.BeginTransactionAsync(deadline.Token);
            await using (var hold = new NpgsqlCommand("""
                INSERT INTO memory_write_candidates (
                    id, owner_user_id, agent_id, action, content, content_hash, origin,
                    evidence_message_ids, dream_page_id, dream_stage)
                VALUES (gen_random_uuid(), @owner, @agent, 'remember', @content,
                    sha256(convert_to(@content, 'UTF8')), 'dream', ARRAY[@message], @page, 1);
                """, barrier, barrierTransaction))
            {
                hold.Parameters.AddWithValue("owner", owner.Id);
                hold.Parameters.AddWithValue("agent", run.AgentId);
                hold.Parameters.AddWithValue("content", fact);
                hold.Parameters.AddWithValue("message", message.Id);
                hold.Parameters.AddWithValue("page", page.Id);
                Assert.Equal(1, await hold.ExecuteNonQueryAsync(deadline.Token));
            }
            var progress = dreamStore.RecordDreamProgressAsync(run, page, page.Messages,
                [new MemoryMaintenanceStore.DreamEdit(MemoryEditAction.Remember, fact, [message.Id])],
                page.Messages.Count, 0, stageComplete: true, deadline.Token);
            await WaitForLockWaitAsync(monitor, dreamApplication, barrier.ProcessID, deadline.Token);

            var deletion = StartConversationDeletion(connectionString, owner.Id, conversation.Id,
                messagesFirst, deadline.Token, out var deleteApplication, out var deleter);
            await WaitForLockWaitAsync(monitor, deleteApplication, null, deadline.Token);
            await barrierTransaction.RollbackAsync(deadline.Token);

            // Neither side may become a deadlock victim (40P01).
            Assert.True(await progress);
            await (await deletion).CommitAsync(deadline.Token);
            await deleter.DisposeAsync();
            Assert.Equal(0L, await CountAsync(monitor,
                "SELECT count(*) FROM conversations WHERE id=@id", conversation.Id));
            Assert.Equal(0L, await CountAsync(monitor,
                "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@id", message.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DreamPageCreationAndConcurrentConversationDeletionDoNotDeadlock()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"maintenance-page-delete-{Guid.NewGuid():N}",
            "Maintenance Page Delete"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var response = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/messages",
                new { content = "I deploy on Fridays." });
            var message = (await response.Content.ReadFromJsonAsync<MessageResponse>())!;
            var (run, dreamApplication, dreamStore) = await ClaimConversationDreamAsync(
                connectionString, conversation.Id);
            var batch = (await dreamStore.LoadDreamMessageBatchAsync(run, 10)).Messages;
            Assert.Contains(batch, item => item.Id == message.Id);

            await using var monitor = new NpgsqlConnection(connectionString);
            await monitor.OpenAsync(deadline.Token);
            // Barrier: hold the message so page creation stops at its source lock with the run
            // row held, before it inserts the page whose FK takes a key share on the conversation.
            await using var barrier = new NpgsqlConnection(connectionString);
            await barrier.OpenAsync(deadline.Token);
            await using var barrierTransaction = await barrier.BeginTransactionAsync(deadline.Token);
            await using (var hold = new NpgsqlCommand(
                "SELECT 1 FROM messages WHERE id=@message FOR NO KEY UPDATE",
                barrier, barrierTransaction))
            {
                hold.Parameters.AddWithValue("message", message.Id);
                Assert.Equal(1, await hold.ExecuteScalarAsync(deadline.Token));
            }
            var creation = dreamStore.CreateDreamPageAsync(run, batch, 1, null, deadline.Token);
            await WaitForLockWaitAsync(monitor, dreamApplication, barrier.ProcessID, deadline.Token);

            var deletion = StartConversationDeletion(connectionString, owner.Id, conversation.Id,
                messagesFirst: false, deadline.Token, out var deleteApplication, out var deleter);
            await WaitForLockWaitAsync(monitor, deleteApplication, null, deadline.Token);
            await barrierTransaction.RollbackAsync(deadline.Token);

            Assert.True(await creation);
            await (await deletion).CommitAsync(deadline.Token);
            await deleter.DisposeAsync();
            Assert.Equal(0L, await CountAsync(monitor,
                "SELECT count(*) FROM memory_dream_pages WHERE conversation_id=@id", conversation.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task<(MemoryMaintenanceStore.MaintenanceRun Run, string Application,
        MemoryMaintenanceStore Store)> ClaimConversationDreamAsync(
        string connectionString, Guid conversationId)
    {
        var application = $"maintenance-dream-{Guid.NewGuid():N}";
        var store = new MemoryMaintenanceStore(new NpgsqlConnectionStringBuilder(connectionString)
            { ApplicationName = application }.ConnectionString);
        await store.EnsureDueRunsAsync();
        // The shared test database may hold other scopes' due runs; settle them first.
        MemoryMaintenanceStore.MaintenanceRun run;
        while ((run = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(
                   await store.ClaimAsync())).ConversationId != conversationId)
            Assert.True(await store.CompleteAsync(run));
        return (run, application, store);
    }

    // Starts a conversation deletion in its own transaction, as the endpoint does: admission locks,
    // then the DELETE (optionally deleting messages first, the other valid cascade order).
    private static Task<NpgsqlTransaction> StartConversationDeletion(string connectionString,
        Guid owner, Guid conversation, bool messagesFirst, CancellationToken token,
        out string application, out NpgsqlConnection connection)
    {
        application = $"maintenance-delete-{Guid.NewGuid():N}";
        var settlement = new ConversationDeletionSettlement(
            PostgresTestSupport.Configuration(connectionString, application, "Deletion"),
            new RunExecutionSettlement(), new NoopExecRuntime(), new RunWorkerWakeSignal(),
            NullLogger<ConversationDeletionSettlement>.Instance);
        var deleter = connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
            { ApplicationName = application }.ConnectionString);
        return Task.Run(async () =>
        {
            await deleter.OpenAsync(token);
            var transaction = await deleter.BeginTransactionAsync(token);
            var admission = await settlement.LockRootAsync(deleter, transaction, owner, conversation, token);
            Assert.Equal(ConversationDeletionStatus.Confirmed, admission.Status);
            await using var delete = new NpgsqlCommand((messagesFirst
                ? "DELETE FROM messages WHERE conversation_id=@conversation AND owner_user_id=@owner;" : "")
                + "DELETE FROM conversations WHERE id=@conversation AND owner_user_id=@owner",
                deleter, transaction);
            delete.Parameters.AddWithValue("conversation", conversation);
            delete.Parameters.AddWithValue("owner", owner);
            await delete.ExecuteNonQueryAsync(token);
            return transaction;
        }, token);
    }

    private static async Task WaitForLockWaitAsync(NpgsqlConnection monitor, string application,
        int? blocker, CancellationToken token)
    {
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name=@application
                AND wait_event_type='Lock'
                AND (@blocker::integer IS NULL OR @blocker=ANY(pg_blocking_pids(pid))));
            """, monitor);
        waiting.Parameters.AddWithValue("application", application);
        waiting.Parameters.Add(new NpgsqlParameter("blocker", NpgsqlTypes.NpgsqlDbType.Integer)
            { Value = (object?)blocker ?? DBNull.Value });
        while (await waiting.ExecuteScalarAsync(token) is not true)
            await Task.Delay(10, token);
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
