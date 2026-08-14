using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;

internal sealed class RunWorker(
    IConfiguration configuration,
    LlamaCppSettings settings,
    IHttpClientFactory httpClientFactory,
    ILogger<RunWorker> logger) : BackgroundService
{
    private const int MaxAssistantContentLength = 20_000;
    internal const int MaxAggregateContextContentBytes = 1_048_576;
    private const int MaxProviderResponseBytes = 1_048_576;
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
                    await ExecuteClaimedRunAsync(_connectionString, settings, client, claim, stoppingToken);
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
            UPDATE runs
            SET status = 'failed',
                completed_at = clock_timestamp(),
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
        HttpClient client,
        RunClaim claim,
        CancellationToken cancellationToken = default)
    {
        var context = await LoadContextAsync(connectionString, claim, cancellationToken);
        var endpoint = new Uri(settings.BaseUrl, "v1/chat/completions");
        using var response = await client.PostAsJsonAsync(endpoint, new
        {
            model = settings.Model,
            stream = false,
            messages = context.Messages.Select(message => new { message.role, message.content })
        }, cancellationToken);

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
        using var document = await JsonDocument.ParseAsync(boundedResponse, cancellationToken: cancellationToken);
        if (!TryGetAssistantContent(document.RootElement, out var assistantContent)
            || string.IsNullOrWhiteSpace(assistantContent))
        {
            throw new InvalidOperationException("llama.cpp returned no textual assistant content.");
        }

        if (assistantContent.Length > MaxAssistantContentLength)
        {
            throw new InvalidOperationException(
                $"llama.cpp assistant content exceeded {MaxAssistantContentLength} characters.");
        }

        await PersistSuccessAsync(connectionString, claim, assistantContent, cancellationToken);
    }

    internal static async Task MarkFailedAsync(
        string connectionString,
        Guid runId,
        string error,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE runs
            SET status = 'failed', completed_at = clock_timestamp(), error = @error
            WHERE id = @id AND status = 'running';
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("error", Bound(error, MaxErrorLength));
        await command.ExecuteNonQueryAsync(cancellationToken);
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
            SELECT a.system_prompt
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
        var systemPrompt = reader.GetString(0);
        AddContextContentBytes(ref aggregateContentBytes, systemPrompt);
        var messages = new List<ProviderMessage> { new("system", systemPrompt) };
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var content = reader.GetString(1);
            AddContextContentBytes(ref aggregateContentBytes, content);
            messages.Add(new ProviderMessage(reader.GetString(0), content));
        }

        return new RunContext(messages);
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
            SET status = 'succeeded', completed_at = clock_timestamp(), error = NULL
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

    private static bool TryGetAssistantContent(JsonElement root, out string? content)
    {
        content = null;
        return root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0
            && choices[0].ValueKind == JsonValueKind.Object
            && choices[0].TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var value)
            && value.ValueKind == JsonValueKind.String
            && (content = value.GetString()) is not null;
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
    private sealed record RunContext(IReadOnlyList<ProviderMessage> Messages);
    private sealed record ProviderMessage(string role, string content);
}
