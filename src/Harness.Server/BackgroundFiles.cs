using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The files that calls make in the background: pictures and videos (docs/execution.md#files-made-in-the-background). Such a file
/// has no reply of its own to go with, as the reply of the run that started it is long written. It is saved without a message when
/// the job ends, and the first message that the agent writes after it was told about the job takes it, once.
/// </summary>
internal static class BackgroundFiles
{
    /// <summary>
    /// With a wake alias: the user stopped the turn that started the job, so its notice starts nothing, but the file is made and
    /// theirs. Any later turn of the conversation then reads the notice, and its reply brings the file. A rewound call brings none.
    /// </summary>
    internal static readonly string StoppedSql = $"""
        (wake.kind='exec_job' AND NOT ({ConversationWakeStore.UnsuppressedWakeSql}) AND EXISTS (
            SELECT 1 FROM message_attachments made JOIN tool_executions made_by ON made_by.id=made.source_tool_execution_id
            JOIN exec_jobs made_in ON made_in.id=made_by.id
            WHERE made.source_tool_execution_id=wake.source_id AND made.owner_user_id=wake.owner_user_id
              AND made.message_id IS NULL AND made_in.status<>'cancelled' AND {TranscriptVisibility.ToolSql("made_by")}))
        """;

    internal const string StoppedNote = "[The user had stopped the turn that started this. It is information, not a request to go on.]\n";

    /// <summary>
    /// With an attachment, its tool and the job's outer join: the files that the next message of run @run_id takes. Its own calls'
    /// come first and must all fit (AssistantAttachmentService); then what it was told about, then what earlier runs left.
    /// </summary>
    internal const string PendingSql = """
        SELECT attachment.id, attachment.byte_length, job.id IS NOT NULL
        FROM message_attachments attachment
        INNER JOIN tool_executions tool
          ON tool.id=attachment.source_tool_execution_id
         AND tool.owner_user_id=attachment.owner_user_id
         AND tool.conversation_id=attachment.conversation_id
        LEFT JOIN exec_jobs job ON job.id=tool.id
        LEFT JOIN conversation_wakes notice ON notice.kind='exec_job' AND notice.source_id=job.id
        LEFT JOIN runs told ON told.id=notice.delivered_run_id AND told.transcript_hidden_by IS NULL
        WHERE attachment.owner_user_id=@owner_user_id AND attachment.conversation_id=@conversation_id
          AND attachment.message_id IS NULL AND tool.status='succeeded'
          AND (job.id IS NULL AND tool.run_id=@run_id AND tool.run_sequence < @assistant_run_sequence
            OR job.status<>'cancelled' AND told.id IS NOT NULL)
        ORDER BY job.id IS NOT NULL, told.id IS DISTINCT FROM @run_id, notice.delivered_at,
                 tool.run_sequence, attachment.created_at, attachment.id
        FOR UPDATE OF attachment;
        """;

    /// <summary>
    /// The notices among these that a turn must leave for the next one, as their files would not fit its reply any more. A file
    /// alone always fits. Without a run they start a new turn.
    /// </summary>
    internal static async Task<HashSet<Guid>> BeyondReplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid? run,
        IReadOnlyList<Guid> wakes, CancellationToken token)
    {
        var made = new Dictionary<Guid, long>();
        var count = 0;
        long bytes = 0;
        await using (var files = new NpgsqlCommand("""
            SELECT CASE WHEN notice.id=ANY(@wakes) THEN notice.id END, file.byte_length
            FROM message_attachments file
            LEFT JOIN conversation_wakes notice ON notice.kind='exec_job' AND notice.source_id=file.source_tool_execution_id
            WHERE file.owner_user_id=@owner AND file.message_id IS NULL AND file.source_tool_execution_id IS NOT NULL
              AND (notice.id=ANY(@wakes) OR notice.delivered_run_id=@run
                OR EXISTS (SELECT 1 FROM tool_executions own WHERE own.id=file.source_tool_execution_id AND own.run_id=@run
                    AND NOT EXISTS (SELECT 1 FROM exec_jobs job WHERE job.id=own.id)));
            """, connection, transaction))
        {
            files.Parameters.AddWithValue("owner", owner);
            files.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)run ?? DBNull.Value;
            files.Parameters.AddWithValue("wakes", wakes.ToArray());
            await using var reader = await files.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                if (reader.IsDBNull(0))
                {
                    count++;
                    bytes += reader.GetInt64(1);
                }
                else made.Add(reader.GetGuid(0), reader.GetInt64(1));
        }
        var beyond = new HashSet<Guid>();
        foreach (var wake in wakes)
        {
            if (!made.TryGetValue(wake, out var length)) continue;
            if (Fits(count, bytes, length))
            {
                count++;
                bytes += length;
            }
            else beyond.Add(wake);
        }
        return beyond;
    }

    internal static bool Fits(int count, long bytes, long next) =>
        count < AttachmentLimits.MaxFilesPerTurn && bytes + next <= AttachmentLimits.MaxTurnBytes;
}
