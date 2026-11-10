using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The team lock comes before every row of the team (SubagentStore.LockTeamAsync, D13 review). Each test holds the lock as
// one party would and then takes the row lock that party's next insert takes (a foreign-key check key-shares the referenced
// row). Taken in the other order, the second party holds that row while it waits for the lock: PostgreSQL reports a
// deadlock and aborts one of them.
public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task ATeamControlTakesTheTeamLockBeforeItsRun()
    {
        await WithStore(async f =>
        {
            var (_, handle) = await f.CreateQueued("Lock order");
            await using var scheduler = await f.Open();
            await using var transaction = await scheduler.BeginTransactionAsync(f.Token);
            await SubagentStore.LockTeamAsync(scheduler, transaction, f.Parent.ConversationId, f.Token);
            var send = f.Send(f.Parent, handle, "Also check the tests.");
            await Task.Delay(300, f.Token);
            Assert.False(send.IsCompleted);
            // The scheduler's activation insert key-shares the run that authorized it (InsertActivationSql).
            await KeyShareAsync(scheduler, transaction, "runs", f.Parent.Id, f.Token);
            await transaction.CommitAsync(f.Token);
            Assert.Contains(handle, await send, StringComparison.Ordinal);
        });
    }

    [PostgreSqlFact]
    public async Task AnActivationTakesTheTeamLockBeforeTheMembersConversation()
    {
        await WithStore(async f =>
        {
            var (conversation, _) = await f.CreateQueued("Lock order");
            await using var sender = await f.Open();
            await using var transaction = await sender.BeginTransactionAsync(f.Token);
            await SubagentStore.LockTeamAsync(sender, transaction, f.Parent.ConversationId, f.Token);
            var activation = f.Activate(conversation);
            await Task.Delay(300, f.Token);
            Assert.False(activation.IsCompleted);
            // A team send's delivery and wake key-share the recipient's conversation.
            await KeyShareAsync(sender, transaction, "conversations", conversation, f.Token);
            await transaction.CommitAsync(f.Token);
            Assert.NotNull(await activation);
        });
    }

    [PostgreSqlFact]
    public async Task TheRetirementSweepDecidesUnderTheTeamLock()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            await using var control = await f.Open();
            await using var transaction = await control.BeginTransactionAsync(f.Token);
            await SubagentStore.LockTeamAsync(control, transaction, f.Parent.ConversationId, f.Token);
            await f.Execute("UPDATE team_members SET retire_requested_at=clock_timestamp() WHERE conversation_id=@c", ("c", child.Conversation));
            var sweep = f.Store.ReconcileAsync(f.Token);
            await Task.Delay(300, f.Token);
            Assert.False(sweep.IsCompleted);
            // Work for the member arrives under the lock (here a wait; a message or an activation alike).
            await using (var wait = new NpgsqlCommand("""
                INSERT INTO team_waits(conversation_id,owner_user_id,run_id,mode) VALUES(@c,@owner,@r,'any');
                """, control, transaction))
            {
                wait.Parameters.AddWithValue("c", child.Conversation);
                wait.Parameters.AddWithValue("owner", f.Parent.OwnerUserId);
                wait.Parameters.AddWithValue("r", child.Id);
                await wait.ExecuteNonQueryAsync(f.Token);
            }
            await transaction.CommitAsync(f.Token);
            await sweep;
            Assert.Equal(true, await f.Scalar("SELECT retired_at IS NULL FROM team_members WHERE conversation_id=@c", ("c", child.Conversation)));
        });
    }

    private static async Task KeyShareAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, Guid id,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SET LOCAL lock_timeout='10s'; SELECT 1 FROM {table} WHERE id=@id FOR KEY SHARE;",
            connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(token);
    }
}
