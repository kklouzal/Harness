using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class ExecJobStore(
    IConfiguration configuration,
    WorkspaceSettings workspaceSettings,
    ExecJobWakeSignal wakeSignal,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ExecJobCancellationCoordinator cancellationCoordinator,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null)
{
    internal const int TailBytes = 32_768;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");

    internal async Task<Guid> EnqueueAsync(
        RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string command,
        string timeoutPolicy, int timeoutSeconds,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var id = Guid.NewGuid();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO exec_jobs (
                id, owner_user_id, agent_id, conversation_id, originating_run_id,
                tool_execution_id, command, timeout_policy, timeout_seconds, status)
            VALUES (@id, @owner, @agent, @conversation, @run, @tool, @command,
                    @timeout_policy, @timeout, 'queued');
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("owner", claim.OwnerUserId);
        insert.Parameters.AddWithValue("agent", agentId);
        insert.Parameters.AddWithValue("conversation", claim.ConversationId);
        insert.Parameters.AddWithValue("run", claim.Id);
        insert.Parameters.AddWithValue("tool", toolExecutionId);
        insert.Parameters.AddWithValue("command", command);
        insert.Parameters.AddWithValue("timeout_policy", timeoutPolicy);
        insert.Parameters.AddWithValue("timeout", timeoutSeconds);
        await insert.ExecuteNonQueryAsync(token);
        return id;
    }

    internal async Task<CancelResult> CancelAsync(
        Guid ownerId, Guid conversationId, Guid jobId, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CancelResult? result = null;
        await using (var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status='cancelled',
                completed_at=GREATEST(clock_timestamp(), COALESCE(started_at, created_at)),
                error=CASE status WHEN 'queued' THEN 'Background command was cancelled before execution.'
                                      ELSE 'Background command was cancelled.' END
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner
              AND status IN ('queued', 'running')
            RETURNING id, command, status, created_at, started_at, completed_at, exit_code, error,
                      stdout_bytes, stderr_bytes, stdout_path, stderr_path;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerId);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) result = ReadCancelResult(reader);
        }
        if (result is not null)
        {
            if (conversationWakeStore is not null)
            {
                await conversationWakeStore.EnqueueExecCompletionAsync(
                    connection,
                    transaction,
                    result.JobId,
                    ownerId,
                    conversationId,
                    result.Command!,
                    result.Status,
                    result.CompletedAt!.Value,
                    result.ExitCode,
                    result.Error,
                    result.StdoutBytes,
                    result.StderrBytes,
                    token);
            }
            // Signal while the UPDATE still holds its row lock. This prevents a naturally
            // exiting worker from unregistering between durable cancellation and the signal.
            if (result.StartedAt is not null) cancellationCoordinator.Cancel(jobId);
            await transaction.CommitAsync(token);
            wakeSignal.SignalCompleted(jobId);
            wakeSignal.Signal();
            conversationWakeSignal?.Signal();
            deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
            return result;
        }

        await using var existing = new NpgsqlCommand("""
            SELECT status FROM exec_jobs
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner;
            """, connection, transaction);
        existing.Parameters.AddWithValue("id", jobId);
        existing.Parameters.AddWithValue("conversation", conversationId);
        existing.Parameters.AddWithValue("owner", ownerId);
        var status = await existing.ExecuteScalarAsync(token);
        await transaction.CommitAsync(token);
        return status is null
            ? new(jobId, Found: false, Cancelled: false, Status: "not_found")
            : new(jobId, Found: true, Cancelled: false, Status: (string)status);
    }

    private static CancelResult ReadCancelResult(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), Found: true, Cancelled: true, reader.GetString(2),
        reader.GetString(1), reader.GetDateTime(3),
        reader.IsDBNull(4) ? null : reader.GetDateTime(4),
        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetInt64(8), reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11));

    internal void NotifyQueued(Guid ownerId, Guid conversationId)
    {
        wakeSignal.Signal();
        deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
    }

    internal async Task<object> GetProviderPayloadAsync(
        Guid ownerId,
        Guid conversationId,
        Guid jobId,
        CancellationToken token,
        TimeSpan waitTimeout = default)
    {
        if (waitTimeout < TimeSpan.Zero
            || waitTimeout > TimeSpan.FromSeconds(ExecStatusTool.MaxWaitSeconds))
            throw new ArgumentOutOfRangeException(nameof(waitTimeout));

        var current = await ReadProviderPayloadAsync(
            ownerId, conversationId, jobId, token);
        if (waitTimeout == TimeSpan.Zero || !IsActive(current.Status)) return current.Payload;

        // Register between two reads so completion cannot be lost in the read/register race.
        // SignalCompleted runs only after the terminal database update is visible.
        using var registration = wakeSignal.RegisterCompletion(jobId);
        current = await ReadProviderPayloadAsync(ownerId, conversationId, jobId, token);
        if (!IsActive(current.Status)) return current.Payload;
        try
        {
            await registration.Completion.WaitAsync(waitTimeout, token);
        }
        catch (TimeoutException)
        {
            // A deadline is an ordinary status read, not a failed tool call.
        }
        return (await ReadProviderPayloadAsync(ownerId, conversationId, jobId, token)).Payload;
    }

    private async Task<ProviderPayloadRead> ReadProviderPayloadAsync(
        Guid ownerId, Guid conversationId, Guid jobId, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path, agent_id
            FROM exec_jobs
            WHERE id = @id AND owner_user_id = @owner AND conversation_id = @conversation;
            """, connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            return new(new { error = "Background exec job was not found in this conversation." }, null);
        var stdoutPath = VisibleOutputPath(
            conversationId, jobId, reader.IsDBNull(10) ? null : reader.GetString(10), "stdout.log");
        var stderrPath = VisibleOutputPath(
            conversationId, jobId, reader.IsDBNull(11) ? null : reader.GetString(11), "stderr.log");
        var agentWorkspace = workspaceSettings.EnsureAgentWorkspace(reader.GetGuid(12));
        var stdoutTail = ReadTail(agentWorkspace, conversationId, jobId, stdoutPath, "stdout.log");
        var stderrTail = ReadTail(agentWorkspace, conversationId, jobId, stderrPath, "stderr.log");
        var stdoutBytes = Math.Max(reader.GetInt64(8), stdoutTail.Bytes);
        var stderrBytes = Math.Max(reader.GetInt64(9), stderrTail.Bytes);
        var status = reader.GetString(2);
        return new(new
        {
            job_id = reader.GetGuid(0),
            command = reader.GetString(1),
            status,
            created_at = reader.GetDateTime(3),
            started_at = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
            completed_at = reader.IsDBNull(5) ? (DateTime?)null : reader.GetDateTime(5),
            exit_code = reader.IsDBNull(6) ? (int?)null : reader.GetInt32(6),
            error = reader.IsDBNull(7) ? null : reader.GetString(7),
            stdout_bytes = stdoutBytes,
            stderr_bytes = stderrBytes,
            stdout_tail = stdoutTail.Text,
            stderr_tail = stderrTail.Text,
            stdout_truncated = stdoutBytes > TailBytes,
            stderr_truncated = stderrBytes > TailBytes,
            stdout_path = stdoutPath,
            stderr_path = stderrPath
        }, status);
    }

    private static bool IsActive(string? status) => status is "queued" or "running";

    internal async Task<object> ListProviderPayloadAsync(
        Guid ownerId,
        Guid conversationId,
        ExecHistoryTool.Arguments arguments,
        CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT id, status, created_at, started_at, completed_at, exit_code,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path
            FROM exec_jobs
            WHERE owner_user_id = @owner AND conversation_id = @conversation
              AND (@since IS NULL OR created_at >= @since)
              AND (@status IS NULL OR status = @status)
              AND (@contains IS NULL OR position(@contains in command) > 0)
              AND (NOT @nonzero_exit OR exit_code <> 0)
            ORDER BY created_at DESC, id DESC
            LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add("since", NpgsqlDbType.TimestampTz).Value =
            arguments.Since is null ? DBNull.Value : arguments.Since.Value.UtcDateTime;
        command.Parameters.Add("status", NpgsqlDbType.Text).Value =
            (object?)arguments.Status ?? DBNull.Value;
        command.Parameters.Add("contains", NpgsqlDbType.Text).Value =
            (object?)arguments.Contains ?? DBNull.Value;
        command.Parameters.AddWithValue("nonzero_exit", arguments.NonzeroExit);
        command.Parameters.AddWithValue("limit", arguments.Limit);
        var jobs = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            jobs.Add(new
            {
                job_id = id,
                status = reader.GetString(1),
                created_at = reader.GetDateTime(2),
                started_at = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3),
                completed_at = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
                exit_code = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5),
                stdout_bytes = reader.GetInt64(6),
                stderr_bytes = reader.GetInt64(7),
                stdout_path = VisibleOutputPath(
                    conversationId, id, reader.IsDBNull(8) ? null : reader.GetString(8), "stdout.log"),
                stderr_path = VisibleOutputPath(
                    conversationId, id, reader.IsDBNull(9) ? null : reader.GetString(9), "stderr.log")
            });
        }
        return new { jobs };
    }

    internal static TailResult ReadTail(
        string agentWorkspace, Guid conversationId, Guid jobId, string? relativePath, string fileName)
    {
        if (relativePath is null) return new("", false, 0);
        try
        {
            if (VisibleOutputPath(conversationId, jobId, relativePath, fileName) is null)
                return new("", false, 0);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(agentWorkspace));
            var path = Path.GetFullPath(Path.Combine(root, relativePath));
            var expectedPrefix = root + Path.DirectorySeparatorChar;
            if (!path.StartsWith(expectedPrefix, StringComparison.Ordinal)
                || !File.Exists(path)
                || HasLinkInPath(root, path)) return new("", false, 0);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = stream.Length;
            var truncated = length > TailBytes;
            stream.Seek(Math.Max(0, length - TailBytes), SeekOrigin.Begin);
            var bytes = new byte[Math.Min(length, TailBytes)];
            stream.ReadExactly(bytes);
            return new(DecodeUtf8Tail(bytes), truncated, length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new("", false, 0);
        }
    }

    internal static string JobOutputPath(Guid conversationId, Guid jobId, string fileName) =>
        $".harness/exec-jobs/{conversationId:D}/{jobId:D}/{fileName}";

    private sealed record ProviderPayloadRead(object Payload, string? Status);

    internal static string? VisibleOutputPath(
        Guid conversationId, Guid jobId, string? storedPath, string fileName)
    {
        var expected = JobOutputPath(conversationId, jobId, fileName);
        return string.Equals(storedPath, expected, StringComparison.Ordinal) ? expected : null;
    }

    internal static string EnsureJobDirectory(string agentWorkspace, Guid conversationId, Guid jobId)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(agentWorkspace));
        EnsureDirectory(root);
        var directory = root;
        foreach (var segment in new[] { ".harness", "exec-jobs", conversationId.ToString("D"), jobId.ToString("D") })
        {
            directory = Path.Combine(directory, segment);
            EnsureDirectory(directory);
        }
        return directory;
    }

    private static void EnsureDirectory(string path)
    {
        if (File.Exists(path)) throw new IOException($"Background exec output directory '{path}' points to a file.");
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Background exec output directory '{path}' must not be a symbolic link.");
    }

    private static bool HasLinkInPath(string root, string path)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return true;
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }

    private static string DecodeUtf8Tail(ReadOnlySpan<byte> bytes)
    {
        // A bounded tail can begin or end inside a multibyte scalar, and command
        // output can contain malformed bytes. Dropping invalid boundary/interior
        // bytes guarantees valid UTF-8 without ever expanding past TailBytes.
        var encoding = Encoding.GetEncoding(
            Encoding.UTF8.CodePage,
            EncoderFallback.ExceptionFallback,
            new DecoderReplacementFallback(""));
        return encoding.GetString(bytes);
    }

    internal sealed record TailResult(string Text, bool Truncated, long Bytes);

    internal sealed record CancelResult(
        Guid JobId,
        bool Found,
        bool Cancelled,
        string Status,
        string? Command = null,
        DateTime? CreatedAt = null,
        DateTime? StartedAt = null,
        DateTime? CompletedAt = null,
        int? ExitCode = null,
        string? Error = null,
        long StdoutBytes = 0,
        long StderrBytes = 0,
        string? StdoutPath = null,
        string? StderrPath = null);
}
