using Npgsql;

/// <summary>Whether anyone can answer a question a run asks while it runs.</summary>
internal static class RunAttendance
{
    /// <summary>
    /// A run nobody attends: a scheduled run, or a subagent child's. Its MCP requests for input are refused at once instead of
    /// waiting for an answer that cannot come. A subagent's device confirmation is asked elsewhere (<see cref="AskedAtAsync"/>).
    /// </summary>
    internal static async Task<bool> UnattendedAsync(NpgsqlConnection connection, Guid runId, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM cron_job_runs WHERE run_id=@run)
                OR EXISTS(SELECT 1 FROM team_members WHERE conversation_id=@conversation)
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>
    /// Where the owner is asked about a run's device call: in the run's own conversation, or for a subagent's run, at any
    /// depth, in the conversation of the main agent it works for, with that agent's run its work goes back to. Null when
    /// nobody attends: a scheduled run, or a subagent of one.
    /// </summary>
    internal static async Task<(Guid Conversation, Guid Run)?> AskedAtAsync(NpgsqlConnection connection, Guid runId, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH RECURSIVE authority(run_id, depth) AS (
                SELECT @run, 0
                UNION ALL
                SELECT task.parent_run_id, authority.depth + 1 FROM authority JOIN subagent_tasks task ON task.id=authority.run_id
                WHERE authority.depth < 32
            ), root AS (
                SELECT r.id, r.conversation_id FROM authority JOIN runs r ON r.id=authority.run_id ORDER BY authority.depth DESC LIMIT 1
            )
            SELECT root.conversation_id, root.id FROM root
            WHERE NOT EXISTS(SELECT 1 FROM cron_job_runs WHERE run_id=root.id)
              AND NOT EXISTS(SELECT 1 FROM team_members WHERE conversation_id=root.conversation_id)
              AND (root.conversation_id=@conversation OR NOT EXISTS(SELECT 1 FROM cron_jobs WHERE conversation_id=root.conversation_id))
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetGuid(0), reader.GetGuid(1)) : null;
    }
}
