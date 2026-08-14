using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Npgsql;

internal sealed class RunWorker(
    IConfiguration configuration,
    LlamaCppSettings settings,
    WorkspaceSettings workspaceSettings,
    IHttpClientFactory httpClientFactory,
    ILogger<RunWorker> logger) : BackgroundService
{
    private const int MaxAssistantContentLength = 20_000;
    internal const int MaxAggregateContextContentBytes = 1_048_576;
    internal const int MaxProviderResponseBytes = 1_048_576;
    internal const int MaxProviderRequestBytes = 4_194_304;
    internal const int MaxProviderCalls = 6;
    internal const int MaxToolExecutions = 8;
    private const int MaxErrorLength = 1_000;
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await FailInterruptedRunsAsync(_connectionString, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                var claim = await ClaimAsync(_connectionString, stoppingToken);
                if (claim is null)
                {
                    await Task.Delay(IdlePollInterval, stoppingToken);
                    continue;
                }

                try
                {
                    using var client = httpClientFactory.CreateClient("llama.cpp");
                    client.Timeout = settings.RequestTimeout;
                    await ExecuteClaimedRunAsync(
                        _connectionString,
                        settings,
                        workspaceSettings,
                        client,
                        claim,
                        stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    await MarkInterruptedDuringShutdownAsync(_connectionString, claim.Id);
                    return;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Run {RunId} failed", claim.Id);
                    await MarkFailedAsync(_connectionString, claim.Id, FailureText(exception), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown while waiting for work or accessing PostgreSQL.
        }
    }

    internal static async Task FailInterruptedRunsAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Server restarted while this tool was executing.'
            WHERE status = 'running';

            UPDATE runs
            SET status = 'failed',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Server restarted while this run was executing.'
            WHERE status = 'running';
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<RunClaim?> ClaimAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            WITH candidate AS (
                SELECT id
                FROM runs
                WHERE status = 'queued'
                ORDER BY created_at, id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE runs AS r
            SET status = 'running', started_at = clock_timestamp()
            FROM candidate
            WHERE r.id = candidate.id
            RETURNING r.id, r.owner_user_id, r.conversation_id;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RunClaim(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2))
            : null;
    }

    internal static async Task ExecuteClaimedRunAsync(
        string connectionString,
        LlamaCppSettings settings,
        WorkspaceSettings workspaceSettings,
        HttpClient client,
        RunClaim claim,
        CancellationToken cancellationToken = default)
    {
        var context = await LoadContextAsync(connectionString, claim, cancellationToken);
        var workspace = workspaceSettings.EnsureAgentWorkspace(context.AgentId);
        var endpoint = new Uri(settings.BaseUrl, "v1/chat/completions");
        var messages = context.Messages;
        var seenProviderCallIds = new HashSet<string>(StringComparer.Ordinal);
        var toolSequence = 0;

        for (var providerCall = 1; providerCall <= MaxProviderCalls; providerCall++)
        {
            using var document = await CallProviderAsync(
                client,
                endpoint,
                settings.Model,
                messages,
                cancellationToken);
            var turn = ParseProviderTurn(document.RootElement);
            if (turn.ToolCalls.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(turn.Content))
                {
                    throw new InvalidOperationException("llama.cpp returned an empty terminal assistant response.");
                }

                if (turn.Content.Length > MaxAssistantContentLength)
                {
                    throw new InvalidOperationException(
                        $"llama.cpp assistant content exceeded {MaxAssistantContentLength} characters.");
                }

                await PersistSuccessAsync(connectionString, claim, turn.Content, cancellationToken);
                return;
            }

            if (providerCall == MaxProviderCalls)
            {
                throw new InvalidOperationException(
                    $"llama.cpp exceeded the {MaxProviderCalls}-call provider/tool loop limit.");
            }

            if (toolSequence + turn.ToolCalls.Count > MaxToolExecutions)
            {
                throw new InvalidOperationException(
                    $"llama.cpp exceeded the {MaxToolExecutions}-execution tool-call limit.");
            }

            foreach (var toolCall in turn.ToolCalls)
            {
                if (!seenProviderCallIds.Add(toolCall.Id))
                {
                    throw new InvalidOperationException(
                        $"llama.cpp reused duplicate tool-call ID '{Bound(toolCall.Id, 200)}'.");
                }
            }

            var parsedCalls = new List<(ProviderToolCall Call, string Command)>();
            for (var index = 0; index < turn.ToolCalls.Count; index++)
            {
                var toolCall = turn.ToolCalls[index];
                if (toolCall.Name != ExecTool.Name)
                {
                    throw new InvalidOperationException(
                        $"llama.cpp requested unknown tool '{Bound(toolCall.Name, 100)}'.");
                }

                if (!ExecTool.TryParseArguments(toolCall.ArgumentsJson, out var command, out var argumentError))
                {
                    await PersistMalformedToolAsync(
                        connectionString,
                        claim,
                        context.AgentId,
                        toolSequence + index + 1,
                        toolCall.Id,
                        argumentError!,
                        cancellationToken);
                    throw new InvalidOperationException(argumentError!);
                }

                parsedCalls.Add((toolCall, command!));
            }

            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = null,
                ["tool_calls"] = turn.ToolCalls.Select(call => new
                {
                    id = call.Id,
                    type = "function",
                    function = new { name = call.Name, arguments = call.ArgumentsJson }
                }).ToArray()
            });

            foreach (var parsedCall in parsedCalls)
            {
                toolSequence++;
                var executionId = await PersistToolStartedAsync(
                    connectionString,
                    claim,
                    context.AgentId,
                    toolSequence,
                    parsedCall.Call.Id,
                    parsedCall.Command,
                    cancellationToken);
                var result = await ExecTool.ExecuteAsync(
                    parsedCall.Command,
                    workspace,
                    cancellationToken: cancellationToken);
                await PersistToolCompletedAsync(
                    connectionString,
                    claim,
                    executionId,
                    result,
                    cancellationToken);
                var toolContent = JsonSerializer.Serialize(ExecTool.ToProviderPayload(result));
                if (Encoding.UTF8.GetByteCount(toolContent) > MaxProviderResponseBytes)
                {
                    throw new InvalidOperationException("Exec tool result exceeded the 1 MiB payload limit.");
                }

                messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = parsedCall.Call.Id,
                    ["content"] = toolContent
                });
            }
        }

        throw new InvalidOperationException(
            $"llama.cpp exceeded the {MaxProviderCalls}-call provider/tool loop limit.");
    }

    private static async Task<JsonDocument> CallProviderAsync(
        HttpClient client,
        Uri endpoint,
        string model,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken)
    {
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model,
            stream = false,
            messages,
            tools = new[] { ExecTool.Definition },
            tool_choice = "auto"
        });
        if (requestBytes.Length > MaxProviderRequestBytes)
        {
            throw new InvalidOperationException("llama.cpp request exceeded the 4 MiB limit.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"llama.cpp returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        if (response.Content.Headers.ContentLength > MaxProviderResponseBytes)
        {
            throw new InvalidOperationException("llama.cpp response exceeded the 1 MiB limit.");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var boundedResponse = new MemoryStream();
        var buffer = new byte[16_384];
        while (true)
        {
            var read = await responseStream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (boundedResponse.Length + read > MaxProviderResponseBytes)
            {
                throw new InvalidOperationException("llama.cpp response exceeded the 1 MiB limit.");
            }

            await boundedResponse.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        boundedResponse.Position = 0;
        return await JsonDocument.ParseAsync(
            boundedResponse,
            new JsonDocumentOptions { MaxDepth = 32 },
            cancellationToken);
    }

    internal static async Task MarkFailedAsync(
        string connectionString,
        Guid runId,
        string error,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = @tool_error
            WHERE run_id = @id AND status = 'running';

            UPDATE runs
            SET status = 'failed', completed_at = GREATEST(clock_timestamp(), started_at), error = @error
            WHERE id = @id AND status = 'running';
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("error", Bound(error, MaxErrorLength));
        command.Parameters.AddWithValue("tool_error", "Run failed while this tool was executing.");
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task MarkInterruptedDuringShutdownAsync(string connectionString, Guid runId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await MarkFailedAsync(
                connectionString,
                runId,
                "Server stopped while this run was executing.",
                timeout.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not mark interrupted run {RunId} failed during shutdown; startup recovery will retry",
                runId);
        }
    }

    private static async Task<RunContext> LoadContextAsync(
        string connectionString,
        RunClaim claim,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.id, a.system_prompt
            FROM runs r
            INNER JOIN conversations c
                ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            WHERE r.id = @run_id
              AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id
              AND r.status = 'running';

            SELECT m.role, m.content
            FROM messages m
            INNER JOIN runs r ON r.conversation_id = m.conversation_id
            WHERE r.id = @run_id
              AND r.owner_user_id = @owner_user_id
              AND r.status = 'running'
            ORDER BY m.created_at, m.id;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Claimed run context was not found.");
        }

        var aggregateContentBytes = 0;
        var agentId = reader.GetGuid(0);
        var systemPrompt = reader.GetString(1);
        AddContextContentBytes(ref aggregateContentBytes, systemPrompt);
        var messages = new List<object>
        {
            new Dictionary<string, object?> { ["role"] = "system", ["content"] = systemPrompt }
        };
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var content = reader.GetString(1);
            AddContextContentBytes(ref aggregateContentBytes, content);
            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = reader.GetString(0),
                ["content"] = content
            });
        }

        return new RunContext(agentId, messages);
    }

    private static ProviderTurn ParseProviderTurn(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() != 1
            || choices[0].ValueKind != JsonValueKind.Object
            || !choices[0].TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("llama.cpp returned an invalid chat-completions response shape.");
        }

        var choice = choices[0];

        if (message.TryGetProperty("role", out var role)
            && (role.ValueKind != JsonValueKind.String || role.GetString() != "assistant"))
        {
            throw new InvalidOperationException("llama.cpp returned a non-assistant response message.");
        }

        string? content = null;
        if (message.TryGetProperty("content", out var contentValue))
        {
            if (contentValue.ValueKind == JsonValueKind.String)
            {
                content = contentValue.GetString();
            }
            else if (contentValue.ValueKind != JsonValueKind.Null)
            {
                throw new InvalidOperationException("llama.cpp returned invalid assistant content.");
            }
        }

        if (!message.TryGetProperty("tool_calls", out var toolCallsValue))
        {
            ValidateFinishReason(choice, expectsToolCalls: false);
            return new ProviderTurn(content, []);
        }

        if (toolCallsValue.ValueKind != JsonValueKind.Array || toolCallsValue.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("llama.cpp returned an invalid empty tool_calls array.");
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException("llama.cpp mixed terminal assistant content with tool calls.");
        }


        ValidateFinishReason(choice, expectsToolCalls: true);

        var calls = new List<ProviderToolCall>();
        var responseIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in toolCallsValue.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object
                || !call.TryGetProperty("id", out var idValue)
                || idValue.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idValue.GetString())
                || idValue.GetString()!.Length > 200)
            {
                throw new InvalidOperationException("llama.cpp returned a missing or invalid tool-call ID.");
            }

            var id = idValue.GetString()!;
            if (!responseIds.Add(id))
            {
                throw new InvalidOperationException(
                    $"llama.cpp returned duplicate tool-call ID '{Bound(id, 200)}'.");
            }

            if (!call.TryGetProperty("type", out var typeValue)
                || typeValue.ValueKind != JsonValueKind.String
                || typeValue.GetString() != "function"
                || !call.TryGetProperty("function", out var function)
                || function.ValueKind != JsonValueKind.Object
                || !function.TryGetProperty("name", out var nameValue)
                || nameValue.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(nameValue.GetString())
                || !function.TryGetProperty("arguments", out var argumentsValue)
                || argumentsValue.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("llama.cpp returned an invalid function tool call.");
            }

            calls.Add(new ProviderToolCall(
                id,
                nameValue.GetString()!,
                argumentsValue.GetString()!));
        }

        return new ProviderTurn(null, calls);
    }

    private static void ValidateFinishReason(JsonElement choice, bool expectsToolCalls)
    {
        if (!choice.TryGetProperty("finish_reason", out var finishReason)
            || finishReason.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (finishReason.ValueKind != JsonValueKind.String
            || (expectsToolCalls && finishReason.GetString() != "tool_calls")
            || (!expectsToolCalls && finishReason.GetString() != "stop"))
        {
            throw new InvalidOperationException("llama.cpp returned a finish reason inconsistent with its message.");
        }
    }

    private static async Task<Guid> PersistToolStartedAsync(
        string connectionString,
        RunClaim claim,
        Guid agentId,
        int sequence,
        string providerCallId,
        string commandText,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, provider_call_id, command, status)
            SELECT @id, @owner_user_id, @agent_id, @conversation_id, @run_id,
                   @sequence, @provider_call_id, @command, 'running'
            FROM runs
            WHERE id = @run_id
              AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND status = 'running';
            """;
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddToolIdentityParameters(command, id, claim, agentId, sequence, providerCallId);
        command.Parameters.AddWithValue("command", commandText);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Run was no longer active while recording tool execution.");
        }

        return id;
    }

    private static async Task PersistMalformedToolAsync(
        string connectionString,
        RunClaim claim,
        Guid agentId,
        int sequence,
        string providerCallId,
        string error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH terminal_time AS (SELECT clock_timestamp() AS at)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, provider_call_id, command, status, error, started_at, completed_at)
            SELECT @id, @owner_user_id, @agent_id, @conversation_id, @run_id,
                   @sequence, @provider_call_id, NULL, 'malformed_arguments', @error,
                   terminal_time.at, terminal_time.at
            FROM runs, terminal_time
            WHERE id = @run_id
              AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND status = 'running';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddToolIdentityParameters(command, Guid.NewGuid(), claim, agentId, sequence, providerCallId);
        command.Parameters.AddWithValue("error", Bound(error, ExecTool.MaxErrorLength));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Run was no longer active while recording malformed tool arguments.");
        }
    }

    private static async Task PersistToolCompletedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        ExecTool.ExecResult result,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = @status,
                stdout = @stdout,
                stderr = @stderr,
                error = @error,
                exit_code = @exit_code,
                completed_at = GREATEST(clock_timestamp(), started_at)
            WHERE id = @id
              AND run_id = @run_id
              AND owner_user_id = @owner_user_id
              AND status = 'running';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("status", result.Status);
        command.Parameters.AddWithValue("stdout", result.Stdout);
        command.Parameters.AddWithValue("stderr", result.Stderr);
        command.Parameters.AddWithValue("error", (object?)result.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("exit_code", (object?)result.ExitCode ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Tool execution was no longer active while saving its result.");
        }
    }

    private static void AddToolIdentityParameters(
        NpgsqlCommand command,
        Guid id,
        RunClaim claim,
        Guid agentId,
        int sequence,
        string providerCallId)
    {
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("provider_call_id", providerCallId);
    }

    private static async Task PersistSuccessAsync(
        string connectionString,
        RunClaim claim,
        string content,
        CancellationToken cancellationToken)
    {
        const string insertSql = """
            INSERT INTO messages (id, conversation_id, role, content)
            SELECT @message_id, conversation_id, 'assistant', @content
            FROM runs
            WHERE id = @run_id
              AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND status = 'running';
            """;
        const string completeSql = """
            UPDATE runs
            SET status = 'succeeded', completed_at = GREATEST(clock_timestamp(), started_at), error = NULL
            WHERE id = @run_id AND status = 'running';
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("message_id", Guid.NewGuid());
            insert.Parameters.AddWithValue("content", content);
            insert.Parameters.AddWithValue("run_id", claim.Id);
            insert.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
            insert.Parameters.AddWithValue("conversation_id", claim.ConversationId);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Run was no longer active while saving its assistant message.");
            }
        }

        await using (var complete = new NpgsqlCommand(completeSql, connection, transaction))
        {
            complete.Parameters.AddWithValue("run_id", claim.Id);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Run was no longer active while completing it.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static string FailureText(Exception exception) => exception switch
    {
        JsonException => "llama.cpp returned invalid JSON.",
        HttpRequestException => Bound($"llama.cpp request failed: {exception.Message}", MaxErrorLength),
        TaskCanceledException => "llama.cpp request timed out.",
        InvalidOperationException => Bound(exception.Message, MaxErrorLength),
        _ => "Run failed unexpectedly."
    };

    private static string Bound(string value, int length) =>
        value.Length <= length ? value : value[..length];

    internal static void AddContextContentBytes(ref int aggregateBytes, string content)
    {
        var contentBytes = Encoding.UTF8.GetByteCount(content);
        if (contentBytes > MaxAggregateContextContentBytes - aggregateBytes)
        {
            throw new InvalidOperationException(
                "Provider context exceeded the 1 MiB aggregate UTF-8 content limit.");
        }

        aggregateBytes += contentBytes;
    }

    internal sealed record RunClaim(Guid Id, Guid OwnerUserId, Guid ConversationId);
    private sealed record RunContext(Guid AgentId, List<object> Messages);
    private sealed record ProviderTurn(string? Content, IReadOnlyList<ProviderToolCall> ToolCalls);
    private sealed record ProviderToolCall(string Id, string Name, string ArgumentsJson);
}
