using Npgsql;

// Receipt identity describes the append; message role alone is not its origin.
internal static class ConversationInputMutation
{
    internal static async Task MarkAppendAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string origin, string receipt,
        CancellationToken cancellationToken)
    {
        if (origin is not ("user_steering" or "internal_wake")
            || string.IsNullOrWhiteSpace(receipt) || receipt.Length > 4096)
            throw new ArgumentException("Invalid conversation append provenance.");
        await using var command = new NpgsqlCommand("""
            SELECT set_config('harness.input_origin',@origin,true),
                   set_config('harness.input_receipt',@receipt,true);
            """, connection, transaction);
        command.Parameters.AddWithValue("origin", origin);
        command.Parameters.AddWithValue("receipt", receipt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
