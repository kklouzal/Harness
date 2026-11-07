using Npgsql;

/// <summary>Whether anyone can answer a question a run asks while it runs.</summary>
internal static class RunAttendance
{
    /// <summary>
    /// A run nobody attends: a scheduled run, or a subagent child's. Its questions for the owner (MCP requests for input,
    /// device confirmations) are refused at once instead of waiting for an answer that cannot come.
    /// </summary>
    internal static async Task<bool> UnattendedAsync(NpgsqlConnection connection, Guid runId, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM cron_job_runs WHERE run_id=@run)
                OR EXISTS(SELECT 1 FROM subagent_tasks WHERE child_conversation_id=@conversation)
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }
}
