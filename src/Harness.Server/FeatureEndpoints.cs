using Npgsql;

internal static class FeatureEndpoints
{
    private const int MaxAgentNameLength = 100;
    private const int MaxSystemPromptLength = 10_000;
    private const int MaxConversationTitleLength = 200;
    private const int MaxMessageLength = 20_000;

    internal static void MapHarnessFeatures(this WebApplication app)
    {
        app.MapGet("/api/agents", ListAgentsAsync);
        app.MapPost("/api/agents", CreateAgentAsync);
        app.MapPut("/api/agents/{agentId:guid}", UpdateAgentAsync);
        app.MapDelete("/api/agents/{agentId:guid}", DeleteAgentAsync);
        app.MapGet("/api/agents/{agentId:guid}/conversations", ListConversationsAsync);
        app.MapPost("/api/agents/{agentId:guid}/conversations", CreateConversationAsync);
        app.MapPut("/api/conversations/{conversationId:guid}", UpdateConversationAsync);
        app.MapDelete("/api/conversations/{conversationId:guid}", DeleteConversationAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/messages", ListMessagesAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/messages", CreateMessageAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/context-estimate", EstimateContextAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/turns", CreateTurnAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/events", ConversationEvents.StreamAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/runs", ListRunsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/usage", GetConversationUsageAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/runs", CreateRunAsync);
        app.MapGet("/api/runs/{runId:guid}", GetRunAsync);
        app.MapPost("/api/runs/{runId:guid}/cancel", CancelRunAsync);
        app.MapGet("/api/runs/{runId:guid}/tool-executions", ListToolExecutionsAsync);
    }

    private static async Task<IResult> ListAgentsAsync(
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, name, system_prompt
            FROM agents
            WHERE owner_user_id = @owner_user_id
            ORDER BY name, id;
            """;

        var agents = new List<AgentResponse>();
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            agents.Add(new AgentResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3)));
        }

        return Results.Ok(agents);
    }

    private static async Task<IResult> CreateAgentAsync(
        CreateAgentRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxAgentNameLength)
        {
            return Invalid($"Name must contain 1 to {MaxAgentNameLength} characters after trimming.");
        }

        if (request.SystemPrompt is null || request.SystemPrompt.Length > MaxSystemPromptLength)
        {
            return Invalid($"System prompt is required and must not exceed {MaxSystemPromptLength} characters.");
        }

        const string sql = """
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@id, @owner_user_id, @name, @system_prompt)
            RETURNING id, owner_user_id, name, system_prompt;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("system_prompt", request.SystemPrompt);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        return Results.Json(new AgentResponse(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3)), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAgentAsync(
        Guid agentId,
        CreateAgentRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxAgentNameLength)
        {
            return Invalid($"Name must contain 1 to {MaxAgentNameLength} characters after trimming.");
        }

        if (request.SystemPrompt is null || request.SystemPrompt.Length > MaxSystemPromptLength)
        {
            return Invalid($"System prompt is required and must not exceed {MaxSystemPromptLength} characters.");
        }

        const string sql = """
            UPDATE agents
            SET name = @name, system_prompt = @system_prompt
            WHERE id = @id AND owner_user_id = @owner_user_id
            RETURNING id, owner_user_id, name, system_prompt;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("system_prompt", request.SystemPrompt);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return Results.NotFound();
        }

        return Results.Ok(new AgentResponse(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
    }

    private static async Task<IResult> ListConversationsAsync(
        Guid agentId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM agents
                WHERE id = @agent_id AND owner_user_id = @owner_user_id
            );

            SELECT id, owner_user_id, agent_id, title
            FROM conversations
            WHERE agent_id = @agent_id AND owner_user_id = @owner_user_id
            ORDER BY title, id;
            """;

        var conversations = new List<ConversationResponse>();
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return Results.NotFound();
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            conversations.Add(new ConversationResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetString(3)));
        }

        return Results.Ok(conversations);
    }

    private static async Task<IResult> DeleteAgentAsync(
        Guid agentId, IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        const string lockAgentSql = "SELECT 1 FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id FOR UPDATE";
        const string lockConversationsSql = "SELECT id FROM conversations WHERE agent_id = @agent_id AND owner_user_id = @owner_user_id ORDER BY id FOR UPDATE";
        const string activeSql = "SELECT EXISTS (SELECT 1 FROM runs r JOIN conversations c ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id WHERE c.agent_id = @agent_id AND c.owner_user_id = @owner_user_id AND r.status IN ('queued', 'running'))";
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(lockAgentSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await command.ExecuteScalarAsync(cancellationToken) is null) return Results.NotFound();
        }
        await using (var command = new NpgsqlCommand(lockConversationsSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand(activeSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "Cannot delete an agent while one of its conversations has a queued or running run." });
        }
        await using (var command = new NpgsqlCommand("DELETE FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id", connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateConversationAsync(
        Guid agentId,
        CreateConversationRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > MaxConversationTitleLength)
        {
            return Invalid($"Title must contain 1 to {MaxConversationTitleLength} characters after trimming.");
        }

        const string sql = """
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            SELECT @id, @owner_user_id, id, @title
            FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            RETURNING id, owner_user_id, agent_id, title;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("title", title);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return Results.NotFound();
        }

        return Results.Json(new ConversationResponse(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetString(3)), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListMessagesAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            );

            SELECT m.id, m.conversation_id, m.run_id, m.role, m.content, m.created_at
            FROM messages m
            INNER JOIN conversations c ON c.id = m.conversation_id
            WHERE m.conversation_id = @conversation_id AND c.owner_user_id = @owner_user_id
            ORDER BY m.created_at, m.id;
            """;

        var messages = new List<MessageResponse>();
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return Results.NotFound();
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new MessageResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDateTime(5)));
        }

        return Results.Ok(messages);
    }

    private static async Task<IResult> EstimateContextAsync(
        Guid conversationId,
        ContextEstimateRequest request,
        CurrentIdentity currentIdentity,
        ConversationContextService contextService,
        CancellationToken cancellationToken)
    {
        if (request.CandidateMessage is not null
            && (string.IsNullOrWhiteSpace(request.CandidateMessage)
                || request.CandidateMessage.Length > MaxMessageLength))
        {
            return Invalid(
                $"Candidate message must contain 1 to {MaxMessageLength} characters when provided.");
        }

        try
        {
            var estimate = await contextService.EstimateAsync(
                conversationId,
                currentIdentity.User.Id,
                request.CandidateMessage,
                cancellationToken);
            return estimate is null ? Results.NotFound() : Results.Ok(estimate);
        }
        catch (Exception exception) when (
            exception is ProviderContextUnavailableException
                or HttpRequestException
                or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Results.Json(
                new { error = "Provider context metadata or exact prompt counting is unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> UpdateConversationAsync(
        Guid conversationId,
        CreateConversationRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > MaxConversationTitleLength)
        {
            return Invalid($"Title must contain 1 to {MaxConversationTitleLength} characters after trimming.");
        }

        const string sql = """
            UPDATE conversations
            SET title = @title
            WHERE id = @id AND owner_user_id = @owner_user_id
            RETURNING id, owner_user_id, agent_id, title;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("title", title);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return Results.NotFound();
        }

        return Results.Ok(new ConversationResponse(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3)));
    }

    private static async Task<IResult> DeleteConversationAsync(
        Guid conversationId, IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        const string lockSql = "SELECT 1 FROM conversations WHERE id = @conversation_id AND owner_user_id = @owner_user_id FOR UPDATE";
        const string activeSql = "SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id = @conversation_id AND status IN ('queued', 'running'))";
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(lockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await command.ExecuteScalarAsync(cancellationToken) is null) return Results.NotFound();
        }
        await using (var command = new NpgsqlCommand(activeSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "Cannot delete a conversation while it has a queued or running run." });
        }
        await using (var command = new NpgsqlCommand("DELETE FROM conversations WHERE id = @conversation_id AND owner_user_id = @owner_user_id", connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateMessageAsync(
        Guid conversationId,
        CreateMessageRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Content) || request.Content.Length > MaxMessageLength)
        {
            return Invalid($"Content must contain 1 to {MaxMessageLength} characters.");
        }

        const string lockSql = """
            SELECT 1
            FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            FOR UPDATE;
            """;
        const string activeRunSql = """
            SELECT EXISTS (
                SELECT 1
                FROM runs
                WHERE conversation_id = @conversation_id
                  AND status IN ('queued', 'running')
            );
            """;
        const string insertSql = """
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
            VALUES (@id, @owner_user_id, @conversation_id, 'user', @content)
            RETURNING id, conversation_id, run_id, role, content, created_at;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand(lockSql, connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("conversation_id", conversationId);
            lockCommand.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await lockCommand.ExecuteScalarAsync(cancellationToken) is null)
            {
                return Results.NotFound();
            }
        }

        await using (var activeRunCommand = new NpgsqlCommand(activeRunSql, connection, transaction))
        {
            activeRunCommand.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await activeRunCommand.ExecuteScalarAsync(cancellationToken))!)
            {
                return Results.Conflict(new
                {
                    error = "Cannot post a message while this conversation has a queued or running run."
                });
            }
        }

        MessageResponse response;
        await using (var insertCommand = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insertCommand.Parameters.AddWithValue("id", Guid.NewGuid());
            insertCommand.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            insertCommand.Parameters.AddWithValue("conversation_id", conversationId);
            insertCommand.Parameters.AddWithValue("content", request.Content);
            await using var reader = await insertCommand.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            response = new MessageResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDateTime(5));
        }

        await transaction.CommitAsync(cancellationToken);
        return Results.Json(response, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListRunsAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            );

            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens
            FROM runs
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
            ORDER BY created_at, id;
            """;

        var runs = new List<RunResponse>();
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return Results.NotFound();
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(ReadRun(reader));
        }

        return Results.Ok(runs);
    }

    private static async Task<IResult> GetConversationUsageAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            );

            SELECT count(*) FILTER (WHERE prompt_tokens IS NOT NULL),
                   count(*) FILTER (WHERE prompt_tokens IS NULL),
                   coalesce(sum(prompt_tokens), 0)::numeric,
                   coalesce(sum(completion_tokens), 0)::numeric,
                   coalesce(sum(total_tokens), 0)::numeric
            FROM runs
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND status IN ('succeeded', 'failed', 'cancelled');
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return Results.NotFound();

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        try
        {
            return Results.Ok(new ConversationUsageResponse(
                reader.GetInt64(0),
                reader.GetInt64(1),
                checked((long)reader.GetFieldValue<decimal>(2)),
                checked((long)reader.GetFieldValue<decimal>(3)),
                checked((long)reader.GetFieldValue<decimal>(4))));
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException("Conversation provider usage exceeds the supported integer range.", exception);
        }
    }

    private static async Task<IResult> CreateTurnAsync(
        Guid conversationId,
        CreateMessageRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Content) || request.Content.Length > MaxMessageLength)
        {
            return Invalid($"Content must contain 1 to {MaxMessageLength} characters.");
        }

        const string lockSql = "SELECT 1 FROM conversations WHERE id = @conversation_id AND owner_user_id = @owner_user_id FOR UPDATE";
        const string activeSql = "SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id = @conversation_id AND status IN ('queued', 'running'))";
        const string messageSql = "INSERT INTO messages (id, owner_user_id, conversation_id, role, content) VALUES (@id, @owner_user_id, @conversation_id, 'user', @content) RETURNING id, conversation_id, run_id, role, content, created_at";
        const string runSql = "INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@id, @owner_user_id, @conversation_id, 'queued') RETURNING id, owner_user_id, conversation_id, status, created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens";

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(lockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await command.ExecuteScalarAsync(cancellationToken) is null) return Results.NotFound();
        }
        await using (var command = new NpgsqlCommand(activeSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "This conversation already has a queued or running run." });
        }

        try
        {
            MessageResponse message;
            await using (var command = new NpgsqlCommand(messageSql, connection, transaction))
            {
                command.Parameters.AddWithValue("id", Guid.NewGuid());
                command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
                command.Parameters.AddWithValue("conversation_id", conversationId);
                command.Parameters.AddWithValue("content", request.Content!);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                message = new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetString(3), reader.GetString(4), reader.GetDateTime(5));
            }
            RunResponse run;
            await using (var command = new NpgsqlCommand(runSql, connection, transaction))
            {
                command.Parameters.AddWithValue("id", Guid.NewGuid());
                command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
                command.Parameters.AddWithValue("conversation_id", conversationId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                run = ReadRun(reader);
            }
            await transaction.CommitAsync(cancellationToken);
            return Results.Json(new TurnResponse(message, run), statusCode: StatusCodes.Status202Accepted);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "runs_one_active_per_conversation_idx")
        {
            return Results.Conflict(new { error = "This conversation already has a queued or running run." });
        }
    }

    private static async Task<IResult> CreateRunAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string lockSql = """
            SELECT 1
            FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            FOR UPDATE;
            """;
        const string insertSql = """
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@id, @owner_user_id, @conversation_id, 'queued')
            RETURNING id, owner_user_id, conversation_id, status,
                      created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand(lockSql, connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("conversation_id", conversationId);
            lockCommand.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await lockCommand.ExecuteScalarAsync(cancellationToken) is null)
            {
                return Results.NotFound();
            }
        }

        try
        {
            RunResponse response;
            await using (var insertCommand = new NpgsqlCommand(insertSql, connection, transaction))
            {
                insertCommand.Parameters.AddWithValue("id", Guid.NewGuid());
                insertCommand.Parameters.AddWithValue("conversation_id", conversationId);
                insertCommand.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
                await using var reader = await insertCommand.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                response = ReadRun(reader);
            }

            await transaction.CommitAsync(cancellationToken);
            return Results.Json(response, statusCode: StatusCodes.Status202Accepted);
        }
        catch (PostgresException exception)
            when (exception.SqlState == PostgresErrorCodes.UniqueViolation
                  && exception.ConstraintName == "runs_one_active_per_conversation_idx")
        {
            return Results.Conflict(new { error = "This conversation already has a queued or running run." });
        }
    }

    private static async Task<IResult> GetRunAsync(
        Guid runId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens
            FROM runs
            WHERE id = @id AND owner_user_id = @owner_user_id;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Results.Ok(ReadRun(reader)) : Results.NotFound();
    }

    private static async Task<IResult> ListToolExecutionsAsync(
        Guid runId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM runs
                WHERE id = @run_id AND owner_user_id = @owner_user_id
            );

            SELECT id, owner_user_id, agent_id, conversation_id, run_id,
                   sequence, provider_call_id, command, status, stdout, stderr,
                   error, exit_code, started_at, completed_at
            FROM tool_executions
            WHERE run_id = @run_id AND owner_user_id = @owner_user_id
            ORDER BY sequence, id;
            """;

        var executions = new List<ToolExecutionResponse>();
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return Results.NotFound();
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            executions.Add(new ToolExecutionResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetGuid(4),
                reader.GetInt32(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetInt32(12),
                reader.GetDateTime(13),
                reader.IsDBNull(14) ? null : reader.GetDateTime(14)));
        }

        return Results.Ok(executions);
    }

    private static async Task<IResult> CancelRunAsync(
        Guid runId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        RunCancellationCoordinator cancellationCoordinator,
        AssistantDeltaBroadcaster deltaBroadcaster,
        CancellationToken cancellationToken)
    {
        const string cancelToolsSql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Run was cancelled while this tool was executing.'
            WHERE run_id = @id AND owner_user_id = @owner_user_id AND status = 'running';
            """;
        const string cancelRunSql = """
            UPDATE runs
            SET status = 'cancelled', completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, created_at)), error = NULL
            WHERE id = @id AND owner_user_id = @owner_user_id AND status IN ('queued', 'running')
            RETURNING id, owner_user_id, conversation_id, status,
                      created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens;
            """;
        const string existingSql = """
            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens
            FROM runs
            WHERE id = @id AND owner_user_id = @owner_user_id;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        RunResponse? response = null;
        await using (var cancelRun = new NpgsqlCommand(cancelRunSql, connection, transaction))
        {
            cancelRun.Parameters.AddWithValue("id", runId);
            cancelRun.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await using var reader = await cancelRun.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) response = ReadRun(reader);
        }

        if (response is null)
        {
            await using var existing = new NpgsqlCommand(existingSql, connection, transaction);
            existing.Parameters.AddWithValue("id", runId);
            existing.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
            return Results.Conflict(new { error = "This run is already terminal and cannot be cancelled." });
        }

        await using (var cancelTools = new NpgsqlCommand(cancelToolsSql, connection, transaction))
        {
            cancelTools.Parameters.AddWithValue("id", runId);
            cancelTools.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await cancelTools.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        // A non-null start time means claim won before cancellation. Cancel also records a
        // short-lived tombstone so registration immediately observes a claim/register race.
        if (response.StartedAt is not null) cancellationCoordinator.Cancel(runId);
        deltaBroadcaster.Complete(response.OwnerUserId, response.ConversationId, response.Id);
        return Results.Ok(response);
    }

    private static RunResponse ReadRun(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetString(3),
        reader.GetDateTime(4),
        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetDateTime(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetInt64(8),
        reader.IsDBNull(9) ? null : reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetInt64(10));

    private static IResult Invalid(string error) => Results.BadRequest(new { error });

    private sealed record CreateAgentRequest(string? Name, string? SystemPrompt);
    private sealed record CreateConversationRequest(string? Title);
    private sealed record CreateMessageRequest(string? Content);
    private sealed record ContextEstimateRequest(string? CandidateMessage);
    private sealed record AgentResponse(Guid Id, Guid OwnerUserId, string Name, string SystemPrompt);
    private sealed record ConversationResponse(Guid Id, Guid OwnerUserId, Guid AgentId, string Title);
    private sealed record MessageResponse(Guid Id, Guid ConversationId, Guid? RunId, string Role, string Content, DateTime CreatedAt);
    private sealed record TurnResponse(MessageResponse Message, RunResponse Run);
    private sealed record ConversationUsageResponse(
        long KnownRuns,
        long UnknownRuns,
        long PromptTokens,
        long CompletionTokens,
        long TotalTokens);
    private sealed record RunResponse(
        Guid Id,
        Guid OwnerUserId,
        Guid ConversationId,
        string Status,
        DateTime CreatedAt,
        DateTime? StartedAt,
        DateTime? CompletedAt,
        string? Error,
        long? PromptTokens,
        long? CompletionTokens,
        long? TotalTokens);
    private sealed record ToolExecutionResponse(
        Guid Id,
        Guid OwnerUserId,
        Guid AgentId,
        Guid ConversationId,
        Guid RunId,
        int Sequence,
        string ProviderCallId,
        string? Command,
        string Status,
        string Stdout,
        string Stderr,
        string? Error,
        int? ExitCode,
        DateTime StartedAt,
        DateTime? CompletedAt);
}
