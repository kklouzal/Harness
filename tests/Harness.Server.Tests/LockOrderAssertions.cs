using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Lock-order checks (review/whole-audit-20261106/last.md, CH-25 to CH-28): a statement that may wait on several rows locks
// them in its table's lock order, so while it waits on a row held elsewhere it holds only rows before that one.
internal static class LockOrderAssertions
{
    // Rows rows[0], rows[1], rows[2] of the table, in its lock order. With the middle one held elsewhere, the statement must
    // wait on it holding the first only (the last, after it in lock order, is still free), and once it is released settle
    // all three: each row's column then reads settled (null for a deleted row, read through column "id").
    internal static async Task WaitsInLockOrderAsync(string cs, string table, Guid[] rows, string? settled, Func<Task> run,
        string column = "status")
    {
        var token = TestContext.Current.CancellationToken;
        var (a, b, c) = (rows[0], rows[1], rows[2]);
        await using var blocker = new NpgsqlConnection(cs);
        await blocker.OpenAsync(token);
        await using var hold = await blocker.BeginTransactionAsync(token);
        await ScalarAsync(blocker, $"SELECT id FROM {table} WHERE id = '{b}' FOR UPDATE");
        var statement = await StartBlockedAsync(cs, blocker.ProcessID, run);

        await using (var probe = new NpgsqlConnection(cs))
        {
            await probe.OpenAsync(token);
            // Not locked yet: the waiting statement holds no row after the one it waits for.
            await AssertFreeAsync(probe, table, c);
            await using var tryEarlier = await probe.BeginTransactionAsync(token);
            var earlier = await Assert.ThrowsAsync<PostgresException>(() =>
                ScalarAsync(probe, $"SELECT id FROM {table} WHERE id = '{a}' FOR UPDATE NOWAIT"));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, earlier.SqlState);
        }

        await hold.RollbackAsync(token);
        await statement.WaitAsync(TimeSpan.FromSeconds(30), token);
        foreach (var id in rows)
            Assert.Equal(settled, await ScalarAsync(blocker, $"SELECT {column} FROM {table} WHERE id = '{id}'"));
    }

    // Starts the statement and returns it once it waits on a lock the blocker's backend holds.
    internal static async Task<Task> StartBlockedAsync(string cs, int blockerPid, Func<Task> run)
    {
        var token = TestContext.Current.CancellationToken;
        var statement = Task.Run(run, token);
        await using var observer = new NpgsqlConnection(cs);
        await observer.OpenAsync(token);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((long)(await ScalarAsync(observer,
            $"SELECT count(*) FROM pg_stat_activity WHERE {blockerPid} = ANY(pg_blocking_pids(pid))"))! == 0)
        {
            Assert.False(statement.IsCompleted, "The statement finished without waiting for the held row.");
            Assert.True(DateTime.UtcNow < deadline, "The statement never waited for the held row.");
            await Task.Delay(20, token);
        }
        return statement;
    }

    // The row can be locked at once: no waiting statement holds it.
    internal static async Task AssertFreeAsync(NpgsqlConnection probe, string table, Guid id)
    {
        await using var transaction = await probe.BeginTransactionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(id, await ScalarAsync(probe, $"SELECT id FROM {table} WHERE id = '{id}' FOR UPDATE NOWAIT"));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
    }

    internal static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }
}
