using Npgsql;

// Completed native output is durable before its ledger wakeup. The caller retains
// the starting sequence until this operation acknowledges the entire prefix.
internal static class CompletedOutputPersistence
{
    internal static async Task<int> PersistAsync(
        string connectionString,
        RunWorker.RunClaim claim,
        int runSequence,
        IReadOnlyList<HarnessOutputItem> output,
        CancellationToken cancellationToken)
    {
        ProviderResultContract.ValidateOrderedOutput(output);
        ArgumentOutOfRangeException.ThrowIfNegative(runSequence);
        var nextSequence = checked(runSequence + output.Count);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockRunAsync(connection, transaction, claim, cancellationToken);
        var existing = await ReadPrefixAsync(connection, transaction, claim,
            runSequence, nextSequence, output, cancellationToken);
        for (var index = existing; index < output.Count; index++)
            await RunWorker.InsertNativeOutputAsync(connection, transaction, claim,
                runSequence + index, output[index].Content, output[index].Reasoning,
                cancellationToken);
        try
        {
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception commitFailure)
        {
            // A lost commit acknowledgement is not proof of rollback. Release
            // the original connection before checking on an independent one.
            try
            {
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                using var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var recovery = new NpgsqlConnection(connectionString);
                await recovery.OpenAsync(recoveryTimeout.Token);
                await using var recoveryTransaction = await recovery.BeginTransactionAsync(recoveryTimeout.Token);
                await LockRunAsync(recovery, recoveryTransaction, claim, recoveryTimeout.Token);
                var persisted = await ReadPrefixAsync(recovery, recoveryTransaction, claim,
                    runSequence, nextSequence, output, recoveryTimeout.Token);
                if (persisted == output.Count)
                    return nextSequence;
            }
            catch (Exception recoveryFailure)
            {
                throw new AggregateException(
                    "Completed output commit failed and its durability could not be verified.",
                    commitFailure, recoveryFailure);
            }
            throw;
        }
        return nextSequence;
    }

    private static async Task LockRunAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, RunWorker.RunClaim claim, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM runs WHERE id=@run AND owner_user_id=@owner
                AND conversation_id=@conversation AND status='running' FOR UPDATE;
            """, connection, transaction);
        AddIdentity(command, claim);
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new InvalidOperationException("Run was no longer active while saving completed output.");
    }

    private static async Task<int> ReadPrefixAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, RunWorker.RunClaim claim, int first, int end,
        IReadOnlyList<HarnessOutputItem> output, CancellationToken cancellationToken)
    {
        // Check all transcript kinds together: their ordering is shared even
        // though they are stored in separate tables.
        await using var command = new NpgsqlCommand("""
            SELECT run_sequence,kind,content FROM (
                SELECT run_sequence,CASE WHEN role='assistant' THEN 'assistant' ELSE 'other' END AS kind,content
                FROM messages WHERE run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation
                UNION ALL
                SELECT run_sequence,'reasoning',content FROM reasoning_messages
                WHERE run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation
                UNION ALL
                SELECT run_sequence,'tool','' FROM tool_executions
                WHERE run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation
            ) AS transcript WHERE run_sequence>=@first AND run_sequence<@end
            ORDER BY run_sequence;
            """, connection, transaction);
        AddIdentity(command, claim);
        command.Parameters.AddWithValue("first", first);
        command.Parameters.AddWithValue("end", end);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var count = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (count >= output.Count || reader.GetInt32(0) != first + count
                || reader.GetString(1) != (output[count].Reasoning ? "reasoning" : "assistant")
                || reader.GetString(2) != output[count].Content)
                throw new InvalidOperationException("Completed output conflicts with the durable transcript sequence.");
            count++;
        }
        return count;
    }

    private static void AddIdentity(NpgsqlCommand command, RunWorker.RunClaim claim)
    {
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
    }
}
