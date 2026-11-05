using System.Text;
using Npgsql;

/// <summary>
/// Interactive device sessions as the conversation's readers see them: the session list, and the browser's
/// read-only terminal, which follows the log the supervisor keeps on Harness, so it asks the device nothing.
/// </summary>
internal static class DeviceTerminals
{
    private const string Columns = """
        job.id, job.agent_id, job.originating_run_id, job.command, job.status, job.exit_code, job.stdout_bytes, job.pty_rows, job.pty_columns,
        job.started_at, job.completed_at, job.error, job.stdout_path,
        (SELECT device.hostname FROM companion_devices device WHERE device.id=job.device_id)
        """;

    private sealed record Row(InteractiveSessionSummary Summary, string? StdoutPath);

    private static Row Read(NpgsqlDataReader reader)
    {
        var status = reader.GetString(4);
        var error = reader.IsDBNull(11) ? null : reader.GetString(11);
        return new(new InteractiveSessionSummary(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), SessionStatus(status, error),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            Math.Min(reader.GetInt64(6), ExecInteractiveTool.MaxSessionOutputBytes),
            reader.GetInt32(7), reader.GetInt32(8), reader.GetDateTime(9),
            reader.IsDBNull(10) ? null : reader.GetDateTime(10), error, null, reader.IsDBNull(13) ? null : reader.GetString(13)),
            reader.IsDBNull(12) ? null : reader.GetString(12));
    }

    // The session vocabulary, which has no cancelled or interrupted; a row's own error says which.
    private static string SessionStatus(string status, string? error) => status switch
    {
        "cancelled" => "terminated",
        "interrupted" => "execution_failed",
        DeviceJobSupervisor.OutputLimitStatus when error == DeviceJobSupervisor.OutputLimitMessage => "output_limit_exceeded",
        _ => status
    };

    internal static async Task<IReadOnlyList<InteractiveSessionSummary>> ListAsync(string? connectionString, Guid ownerId, Guid agentId, Guid runId, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConfigurationValue.Required(connectionString, "ConnectionStrings:Postgres"), ownerId, token);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM exec_jobs job
            WHERE job.originating_run_id=@run AND job.owner_user_id=@owner AND job.agent_id=@agent AND job.pty_rows IS NOT NULL
            ORDER BY job.created_at, job.id LIMIT 8;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        var sessions = new List<InteractiveSessionSummary>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) sessions.Add(Read(reader).Summary);
        return sessions;
    }

    private static async Task<Row?> GetAsync(string? connectionString, Guid ownerId, Guid conversationId, Guid runId, Guid sessionId, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConfigurationValue.Required(connectionString, "ConnectionStrings:Postgres"), ownerId, token);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM exec_jobs job
            WHERE job.id=@session AND job.originating_run_id=@run AND job.conversation_id=@conversation AND job.owner_user_id=@owner AND job.pty_rows IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("session", sessionId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    internal static async Task<bool> IsDeviceSessionAsync(string? connectionString, Guid ownerId, Guid conversationId, Guid runId, Guid sessionId, CancellationToken token) =>
        await GetAsync(connectionString, ownerId, conversationId, runId, sessionId, token) is not null;

    /// <summary>One frame's worth from the log. The caller holds the position; a character split across reads waits for the rest.</summary>
    internal static InteractiveResult ReadFrame(string workspace, Guid conversationId, InteractiveSessionSummary session, string? stdoutPath, long offset)
    {
        var relative = ExecJobStore.VisibleOutputPath(conversationId, session.SessionId, stdoutPath, "stdout.log");
        byte[] bytes = [];
        long length = 0;
        if (relative is not null)
        {
            try
            {
                using var stream = WorkspaceFileSystem.OpenFileForRead(relative, workspace);
                length = stream.Length;
                if (offset < length)
                {
                    stream.Seek(offset, SeekOrigin.Begin);
                    bytes = new byte[Math.Min(length - offset, ExecInteractiveTool.MaxResultOutputBytes)];
                    stream.ReadExactly(bytes);
                }
            }
            catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception))
            {
                // The supervisor has not written anything yet.
            }
        }
        var ended = session.Status != "running";
        var whole = ended && offset + bytes.Length >= length ? bytes.Length : WholeCharacterLength(bytes);
        var output = Encoding.UTF8.GetString(bytes, 0, whole);
        var next = offset + whole;
        return new InteractiveResult(session.SessionId, session.Status, session.ExitCode, output, offset, next, Math.Max(length, next), next < length,
            session.Rows, session.Columns, session.StartedAt, session.CompletedAt, session.Error);
    }

    // The bytes of a character whose end has not arrived, at the end of a read.
    private static int WholeCharacterLength(byte[] bytes)
    {
        for (var back = 1; back <= Math.Min(3, bytes.Length); back++)
        {
            var value = bytes[^back];
            if ((value & 0xC0) == 0x80) continue;
            var needed = (value & 0xE0) == 0xC0 ? 2 : (value & 0xF0) == 0xE0 ? 3 : (value & 0xF8) == 0xF0 ? 4 : 1;
            return needed > back ? bytes.Length - back : bytes.Length;
        }
        return bytes.Length;
    }

    internal static async Task StreamAsync(HttpContext context, IHostApplicationLifetime lifetime, ExecutionRootResolver roots, ILogger logger,
        string? connectionString, Guid ownerId, Guid agentId, Guid conversationId, Guid runId, Guid sessionId, long offset)
    {
        var workspace = (await roots.ResolveAsync(ownerId, agentId, conversationId, context.RequestAborted)).ServerPath;
        var first = await GetAsync(connectionString, ownerId, conversationId, runId, sessionId, context.RequestAborted);
        if (first is null)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound);
            return;
        }
        if (ReadFrame(workspace, conversationId, first.Summary, first.StdoutPath, 0).OutputBytes < offset)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status409Conflict, "The terminal output cursor is no longer available.");
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        var token = cancellation.Token;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers.Append("X-Accel-Buffering", "no");
        await context.Response.StartAsync(token);
        try
        {
            await context.Response.WriteAsync("retry: 2000\n", token);
            await context.Response.Body.FlushAsync(token);
            var quietSince = DateTime.UtcNow;
            while (!token.IsCancellationRequested)
            {
                var row = await GetAsync(connectionString, ownerId, conversationId, runId, sessionId, token);
                if (row is null) return;
                var frame = ReadFrame(workspace, conversationId, row.Summary, row.StdoutPath, offset);
                InteractiveTerminalEvents.Validate(frame, sessionId, offset, false);
                if (frame.Output.Length > 0)
                {
                    await InteractiveTerminalEvents.WriteEventAsync(context.Response, "terminal-output", frame, token);
                    offset = frame.NextOffset;
                    quietSince = DateTime.UtcNow;
                    if (frame.HasMore) continue;
                }
                else if (frame.Status != "running")
                {
                    await InteractiveTerminalEvents.WriteEventAsync(context.Response, "terminal-state", frame, token);
                    return;
                }
                else if (DateTime.UtcNow - quietSince >= TimeSpan.FromSeconds(InteractiveTerminalEvents.ReadWaitSeconds))
                {
                    await context.Response.WriteAsync(": heartbeat\n\n", token);
                    await context.Response.Body.FlushAsync(token);
                    quietSince = DateTime.UtcNow;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected when the browser disconnects or the application stops.
        }
        catch (IOException)
        {
            // The browser disconnected while a frame was being written.
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Device terminal stream failed for session {SessionId}", sessionId);
        }
    }
}
