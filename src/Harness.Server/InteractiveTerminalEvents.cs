using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;

internal static class InteractiveTerminalEvents
{
    internal const int ReadWaitSeconds = 15;
    // Window-retained offsets are absolute; browsers read them as exact JSON numbers.
    internal const long MaxWindowOffset = (1L << 53) - 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Statuses =
    [
        "running", "succeeded", "failed", "terminated", "timed_out",
        "output_limit_exceeded", "execution_failed"
    ];

    internal static async Task StreamAsync(
        Guid conversationId,
        Guid runId,
        Guid sessionId,
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime applicationLifetime,
        IOwnerRuntimes ownerRuntimes,
        RunExecutionSettlement settlement,
        ILoggerFactory loggerFactory)
    {
        if (!TryReadOffset(context.Request, ExecInteractiveTool.MaxSessionOutputBytes, out var offset))
        {
            await ApiErrors.WriteAsync(
                context.Response,
                StatusCodes.Status400BadRequest,
                $"Terminal output offset must be a whole number from 0 to {ExecInteractiveTool.MaxSessionOutputBytes}.");
            return;
        }

        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var agentId = await ReadOwnedAgentIdAsync(
            connectionString,
            currentIdentity.User.Id,
            conversationId,
            runId,
            context.RequestAborted);
        if (agentId is null)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound);
            return;
        }
        if (await DeviceTerminals.IsDeviceSessionAsync(connectionString, currentIdentity.User.Id, conversationId, runId, sessionId, context.RequestAborted))
        {
            await DeviceTerminals.StreamAsync(context, applicationLifetime, context.RequestServices.GetRequiredService<ExecutionRootResolver>(),
                loggerFactory.CreateLogger("InteractiveTerminalEvents"), connectionString, currentIdentity.User.Id, agentId.Value, conversationId, runId, sessionId, offset);
            return;
        }
        // An observer never starts a Pod: with none running, the session is gone.
        if (ownerRuntimes.TryRunning(currentIdentity.User.Id) is not { } execRuntime)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound);
            return;
        }
        await StreamSessionAsync(context, applicationLifetime, execRuntime, loggerFactory, agentId.Value, settlement.ForegroundScopeId(conversationId, runId), sessionId,
            offset, window: false);
    }

    /// <summary>
    /// Server-sent terminal frames of one session of the (agent, scope) pair: the run-scoped
    /// observer above and the user's coding terminals (<see cref="CodingTerminalEndpoints"/>).
    /// A window-retained session may skip ahead: a frame's start offset then exceeds the
    /// cursor because older output was dropped.
    /// </summary>
    internal static async Task StreamSessionAsync(
        HttpContext context,
        IHostApplicationLifetime applicationLifetime,
        IExecRuntime execRuntime,
        ILoggerFactory loggerFactory,
        Guid agentId,
        Guid runId,
        Guid sessionId,
        long offset,
        bool window)
    {
        InteractiveSessionSummary? session;
        try
        {
            session = (await execRuntime.ListInteractiveSessionsAsync(
                    agentId, runId, context.RequestAborted))
                .SingleOrDefault(candidate => candidate.SessionId == sessionId);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            var failureLogger = loggerFactory.CreateLogger("InteractiveTerminalEvents");
            if (failureLogger.IsEnabled(LogLevel.Warning)) failureLogger.LogWarning(
                exception,
                "Could not attach terminal observer for run {RunId}",
                runId);
            await ApiErrors.WriteAsync(
                context.Response,
                StatusCodes.Status503ServiceUnavailable,
                "Terminal output is temporarily unavailable.");
            return;
        }
        if (session is null)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound);
            return;
        }
        if (offset > session.OutputBytes)
        {
            await ApiErrors.WriteAsync(
                context.Response,
                StatusCodes.Status409Conflict,
                "The terminal output cursor is no longer available.");
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            applicationLifetime.ApplicationStopping);
        var cancellationToken = cancellation.Token;
        var logger = loggerFactory.CreateLogger("InteractiveTerminalEvents");

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers.Append("X-Accel-Buffering", "no");
        await context.Response.StartAsync(cancellationToken);

        try
        {
            await context.Response.WriteAsync("retry: 2000\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
            var hasMore = offset < session.OutputBytes;
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await execRuntime.ReadInteractiveAsync(
                    agentId,
                    runId,
                    sessionId,
                    offset,
                    hasMore ? 0 : ReadWaitSeconds,
                    cancellationToken);
                Validate(result, sessionId, offset, window);

                if (result.Output.Length > 0)
                {
                    await WriteEventAsync(
                        context.Response,
                        "terminal-output",
                        result,
                        cancellationToken);
                }
                else if (result.Status != "running")
                {
                    await WriteEventAsync(
                        context.Response,
                        "terminal-state",
                        result,
                        cancellationToken);
                }
                else
                {
                    await context.Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }

                // A trailing partial UTF-8 sequence can leave raw bytes queued
                // without any decoded progress. Wait for another byte/state change
                // instead of hammering the runtime with zero-wait heartbeat reads.
                hasMore = result.HasMore && result.NextOffset > offset;
                offset = result.NextOffset;
                if (result.Status != "running" && !hasMore)
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the browser disconnects or the application stops.
        }
        catch (IOException)
        {
            // The browser disconnected while a frame was being written.
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                exception,
                "Terminal output stream failed for run {RunId} and session {SessionId}",
                runId,
                sessionId);
        }
    }

    internal static bool TryReadOffset(HttpRequest request, long maximum, out long offset)
    {
        offset = 0;
        var header = request.Headers["Last-Event-ID"];
        var query = request.Query["offset"];
        if (header.Count > 1 || query.Count > 1)
            return false;
        var value = header.Count == 1 && !string.IsNullOrEmpty(header[0])
            ? header[0]
            : query.Count == 1 && !string.IsNullOrEmpty(query[0])
                ? query[0]
                : "0";
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out offset)
               && offset >= 0 && offset <= maximum;
    }

    private static async Task<Guid?> ReadOwnedAgentIdAsync(
        string connectionString,
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT c.agent_id
            FROM conversations c
            INNER JOIN runs r
                ON r.conversation_id = c.id AND r.owner_user_id = c.owner_user_id
            WHERE c.id = @conversation_id
              AND c.owner_user_id = @owner_user_id
              AND r.id = @run_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("run_id", runId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid agentId
            ? agentId
            : null;
    }

    internal static void Validate(InteractiveResult result, Guid sessionId, long offset, bool window)
    {
        if (result.SessionId != sessionId
            || !Statuses.Contains(result.Status)
            || (window ? result.StartOffset < offset : result.StartOffset != offset)
            || result.NextOffset < result.StartOffset
            || (result.Output.Length == 0) != (result.NextOffset == result.StartOffset)
            || result.OutputBytes < result.NextOffset
            || result.OutputBytes > (window ? MaxWindowOffset : ExecInteractiveTool.MaxSessionOutputBytes)
            || result.HasMore != (result.NextOffset < result.OutputBytes)
            || Encoding.UTF8.GetByteCount(result.Output) > ExecInteractiveTool.MaxResultOutputBytes)
        {
            throw new InvalidOperationException("Execution runtime returned invalid terminal output metadata.");
        }
    }

    internal static async Task WriteEventAsync(
        HttpResponse response,
        string eventName,
        InteractiveResult result,
        CancellationToken cancellationToken)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions);
        await response.WriteAsync(
            $"id: {result.NextOffset.ToString(CultureInfo.InvariantCulture)}\nevent: {eventName}\ndata: ",
            cancellationToken);
        await response.Body.WriteAsync(serialized, cancellationToken);
        await response.WriteAsync("\n\n", cancellationToken);
        var flush = await response.BodyWriter.FlushAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (flush.IsCanceled || flush.IsCompleted)
            throw new IOException("The terminal event stream writer closed.");
    }
}
