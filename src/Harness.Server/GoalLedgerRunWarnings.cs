using Npgsql;

internal static class GoalLedgerRunWarnings
{
    internal const string SchemaSql = """
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS goal_ledger_error text
            CHECK (goal_ledger_error IS NULL OR length(goal_ledger_error) BETWEEN 1 AND 1000);
        """;

    // Keep the first failure visible even if a later observation succeeds. This is
    // a run diagnostic, never a failed main run or new model-visible evidence.
    internal static async Task RecordAsync(string connectionString, RunWorker.RunClaim claim,
        string reason, AssistantDeltaBroadcaster? broadcaster, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET goal_ledger_error=@reason
            WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation
                AND goal_ledger_error IS NULL;
            """, connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("reason", TextBounds.Truncate(reason, 1000));
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
            broadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
    }
}
