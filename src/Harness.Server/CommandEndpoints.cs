using Npgsql;

// The web surface of the command registry and the global template API.
internal static class CommandEndpoints
{
    private const int MaxRequestIdLength = 200;

    internal static void MapCommandEndpoints(this WebApplication app)
    {
        app.MapGet("/api/commands", ListCommandsAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/commands", ExecuteCommandAsync);
        app.MapGet("/api/command-templates", ListTemplatesAsync).RequireAdministrator();
        app.MapPost("/api/command-templates", CreateTemplateAsync).RequireAdministrator();
        app.MapPut("/api/command-templates/{templateId:guid}", UpdateTemplateAsync).RequireAdministrator();
        app.MapDelete("/api/command-templates/{templateId:guid}", DeleteTemplateAsync).RequireAdministrator();
    }

    private static async Task<IResult> ListCommandsAsync(
        string? conversation_id,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CommandRegistry registry,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(conversation_id, out var conversationId) || conversationId == Guid.Empty)
            return Invalid("conversation_id must be a conversation UUID.");
        var authority = new WebRouteAuthority(currentIdentity.User.Id, conversationId);
        CommandRoute? route;
        await using (var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken))
            route = await authority.ReadAsync(ownerDb.Connection, ownerDb.Transaction, false, cancellationToken);
        if (route is null) return ApiErrors.NotFound("conversation");
        var listing = await registry.ListAsync(route, CommandSurface.Web, cancellationToken);
        return Results.Ok(new CommandListResponse(
            listing.Commands.Select(definition => new CommandResponse(
                definition.Name, definition.Description, definition.Argument?.Hint, definition.Source,
                definition.Kind == CommandKind.Turn ? "turn" : "control",
                definition.AliasList.Select(alias => alias.Name).ToArray(),
                definition.Template?.Path,
                definition.Template?.Mcp is { } prompt
                    ? new McpCommandResponse(prompt.ServerId, prompt.ServerName, prompt.PromptName,
                        prompt.Arguments.Select(argument => new McpArgumentResponse(argument.Name, argument.Title,
                            argument.Description, argument.Required)).ToArray(), prompt.Completions)
                    : null)).ToArray(),
            listing.Diagnostics.Select(diagnostic => new CommandDiagnosticResponse(
                diagnostic.Source, diagnostic.Path, diagnostic.Name, diagnostic.Severity, diagnostic.Message)).ToArray()));
    }

    private static async Task<IResult> ExecuteCommandAsync(
        Guid conversationId,
        ExecuteCommandRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CommandRegistry registry,
        ConversationTurnAdmissionService turnAdmission,
        AttachmentStaging staging,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!CommandNames.IsValid(request.Name))
            return Invalid("name must be a command name: 1-32 lowercase letters, digits, '_' or '-', without the leading '/'.");
        var arguments = request.Arguments?.Trim();
        if (arguments is not null && (!TextBounds.IsPersistable(arguments) || arguments.Length > CommandNames.MaximumArgumentsLength))
            return Invalid($"arguments must contain at most {CommandNames.MaximumArgumentsLength} characters.");
        if (arguments?.Length == 0) arguments = null;
        if (request.RequestId is not null
            && (string.IsNullOrWhiteSpace(request.RequestId) || !TextBounds.IsPersistable(request.RequestId)
                || request.RequestId.Length > MaxRequestIdLength || request.RequestId != request.RequestId.Trim()))
            return Invalid($"Request ID must contain 1 to {MaxRequestIdLength} characters without leading or trailing whitespace.");
        var owner = currentIdentity.User.Id;
        var name = request.Name!;

        if (request.RequestId is not null
            && await ReplayAsync(configuration, owner, conversationId, name, request.RequestId, cancellationToken) is { } replayed)
            return replayed;

        var execution = await registry.ExecuteAsync(new WebRouteAuthority(owner, conversationId),
            new(name, arguments, RequestKey: request.RequestId), cancellationToken);
        switch (execution.Status)
        {
            case CommandExecutionStatus.Denied:
                return ApiErrors.NotFound("conversation");
            case CommandExecutionStatus.Unknown:
                return Results.NotFound(new { error = $"/{name} is not a command in this conversation.", code = "unknown_command" });
            case CommandExecutionStatus.Unavailable:
                return Results.Conflict(new { error = $"/{name} is not available in this conversation.", code = "command_unavailable" });
            case CommandExecutionStatus.ArgumentsRejected:
                return Results.BadRequest(new { error = $"/{name} takes no arguments.", code = "command_arguments_rejected" });
        }
        var definition = execution.Definition!;
        var result = execution.Result!;
        if (result.Status == CommandStatus.Denied) return ApiErrors.NotFound("conversation");
        if (result.Contention is { } contention) return FeatureEndpoints.AdmissionFailure(new(contention))!;
        if (result.Turn is { } turn)
            return await AdmitAsync(configuration, turnAdmission, staging, loggerFactory, owner, conversationId,
                definition.Name, turn, request.RequestId, request.ResumeRunId, cancellationToken);
        if (definition.Kind == CommandKind.Turn && result.Status == CommandStatus.Failed)
            return Results.UnprocessableEntity(new { error = result.Message, code = result.Disposition });
        if (result.CreatedConversationId is { } created)
            return Results.Json(new CommandExecutionResponse(definition.Name, "conversation", result.Disposition,
                    Tone(result.Tone), result.Message,
                    await ReadConversationAsync(configuration, owner, created, cancellationToken), null),
                statusCode: StatusCodes.Status201Created);
        return Results.Ok(new CommandExecutionResponse(definition.Name, "reply", result.Disposition,
            Tone(result.Tone), result.Message,
            result.ConversationChanged
                ? await ReadConversationAsync(configuration, owner, conversationId, cancellationToken)
                : null,
            null));
    }

    private static async Task<IResult> AdmitAsync(
        IConfiguration configuration,
        ConversationTurnAdmissionService turnAdmission,
        AttachmentStaging staging,
        ILoggerFactory loggerFactory,
        Guid owner,
        Guid conversationId,
        string name,
        CommandTurn turn,
        string? requestId,
        Guid? resumeRunId,
        CancellationToken cancellationToken)
    {
        if (turn.SeparateAgentId is not { } agentId)
        {
            // The turn's media (an MCP prompt's images and audio) are staged like uploads and admitted
            // with it; a refused admission retires them, so a retried command does not stage them twice.
            var staged = new List<Guid>();
            ConversationTurnAdmissionOutcome outcome;
            try
            {
                foreach (var media in turn.Media ?? [])
                {
                    var result = await staging.StageAsync(owner, conversationId, media.FileName, media.MediaType, media.Data,
                        cancellationToken);
                    if (result.Status != AttachmentStaging.StageStatus.Staged)
                    {
                        await staging.RetireAfterFailureAsync(owner, conversationId, staged, null);
                        return result.Status switch
                        {
                            AttachmentStaging.StageStatus.TurnLimit => Results.Json(new
                            {
                                error = $"/{name} returned {turn.Media!.Count} files, and a turn may stage at most {AttachmentLimits.TurnLimitDescription}. " +
                                    "Remove staged files and run it again.",
                                code = "command_attachment_limit"
                            }, statusCode: StatusCodes.Status413PayloadTooLarge),
                            AttachmentStaging.StageStatus.AgentChanged => Results.Conflict(new
                            {
                                error = "The conversation's agent or project changed before the command's files were staged. Reload and run it again."
                            }),
                            _ => ApiErrors.NotFound("conversation")
                        };
                    }
                    staged.Add(result.Attachment!.Id);
                }
                outcome = await turnAdmission.AdmitAsync(owner, conversationId, turn.Content, requestId, staged,
                    cancellationToken, resumeRunId: resumeRunId, modelSelection: turn.Model, goal: turn.Goal);
            }
            catch (AttachmentPublicationUnconfirmedException failure)
            {
                await staging.RetireAfterFailureAsync(owner, conversationId, staged, failure);
                return AttachmentEndpoints.PublicationUnconfirmed(loggerFactory, failure);
            }
            catch (Exception failure) when (staged.Count > 0)
            {
                await staging.RetireAfterFailureAsync(owner, conversationId, staged, failure);
                throw;
            }
            if (FeatureEndpoints.AdmissionFailure(outcome) is { } refused)
            {
                await staging.RetireAfterFailureAsync(owner, conversationId, staged, null);
                return refused;
            }
            return Results.Json(new CommandExecutionResponse(name, "turn", "command_turn_admitted", "success", null,
                    turn.Model is null ? null : await ReadConversationAsync(configuration, owner, conversationId, cancellationToken),
                    await FeatureEndpoints.ReadAdmittedTurnAsync(configuration, owner, outcome, cancellationToken)),
                statusCode: StatusCodes.Status202Accepted);
        }

        // subagent: true, or an agent other than this conversation's: a new conversation
        // of that agent with this conversation's provider (and the template's model).
        if (turn.Media is { Count: > 0 })
            throw new InvalidOperationException("A command turn in a separate conversation cannot carry media.");
        var created = CommandConversationIds.For(conversationId, requestId);
        ConversationTurnAdmissionOutcome admitted;
        await using (var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, owner, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model, reasoning_effort)
                SELECT @id, source.owner_user_id, agent.id, @title, source.provider_id,
                       COALESCE(@model, source.selected_model),
                       CASE WHEN @model IS NULL THEN source.reasoning_effort END
                FROM conversations source
                INNER JOIN agents agent ON agent.id=@agent AND agent.owner_user_id=source.owner_user_id
                INNER JOIN providers p ON p.id=source.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=source.owner_user_id) AND p.enabled
                WHERE source.id=@source AND source.owner_user_id=@owner
                ON CONFLICT (id) DO NOTHING
                RETURNING id;
                """, connection, transaction))
            {
                insert.Parameters.AddWithValue("id", created);
                insert.Parameters.AddWithValue("title", turn.SeparateTitle ?? "/" + name);
                insert.Parameters.Add("model", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)turn.Model?.Model ?? DBNull.Value;
                insert.Parameters.AddWithValue("agent", agentId);
                insert.Parameters.AddWithValue("source", conversationId);
                insert.Parameters.AddWithValue("owner", owner);
                if (await insert.ExecuteScalarAsync(cancellationToken) is null)
                {
                    // Either a concurrent request with this request ID committed the conversation
                    // first (the insert waited for it), or the agent or provider is unavailable.
                    await transaction.RollbackAsync(cancellationToken);
                    if (requestId is not null
                        && await ReplayAsync(configuration, owner, conversationId, name, requestId, cancellationToken) is { } replayed)
                        return replayed;
                    return Results.Conflict(new { error = "The command's conversation could not be created: its agent or this conversation's provider is unavailable, or its request ID was already used." });
                }
            }
            admitted = await turnAdmission.AdmitInTransactionAsync(connection, transaction, owner, created,
                turn.Content, requestId, [], cancellationToken);
            if (FeatureEndpoints.AdmissionFailure(admitted) is { } failure) return failure;
            await transaction.CommitAsync(cancellationToken);
        }
        turnAdmission.NotifyAdmitted(owner, created);
        return Results.Json(new CommandExecutionResponse(name, "conversation", "command_turn_admitted", "success", null,
                await ReadConversationAsync(configuration, owner, created, cancellationToken),
                await FeatureEndpoints.ReadAdmittedTurnAsync(configuration, owner, admitted, cancellationToken)),
            statusCode: StatusCodes.Status202Accepted);
    }

    // A request ID that already admitted a turn returns it without running the command again.
    private static async Task<IResult?> ReplayAsync(
        IConfiguration configuration, Guid owner, Guid conversationId, string name, string requestId,
        CancellationToken cancellationToken)
    {
        var separate = CommandConversationIds.For(conversationId, requestId);
        Guid? replayConversation = null, runId = null, messageId = null;
        await using (var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT r.conversation_id, r.id, m.id
                FROM runs r
                INNER JOIN messages m ON m.run_id=r.id AND m.owner_user_id=r.owner_user_id
                    AND m.conversation_id=r.conversation_id AND m.role='user' AND m.run_sequence=0
                WHERE r.owner_user_id=@owner AND r.request_id=@request
                  AND r.conversation_id IN (@conversation, @separate)
                ORDER BY r.conversation_id=@conversation DESC LIMIT 1;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("request", requestId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("separate", separate);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            (replayConversation, runId, messageId) = (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2));
        }
        var turn = await FeatureEndpoints.ReadAdmittedTurnAsync(configuration, owner,
            new(ConversationTurnAdmissionStatus.Replayed, replayConversation, messageId, runId), cancellationToken);
        var isSeparate = replayConversation != conversationId;
        return Results.Json(new CommandExecutionResponse(name, isSeparate ? "conversation" : "turn",
                "command_turn_admitted", "success", null,
                isSeparate ? await ReadConversationAsync(configuration, owner, separate, cancellationToken) : null, turn),
            statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<FeatureEndpoints.ConversationResponse?> ReadConversationAsync(
        IConfiguration configuration, Guid owner, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, owner, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT c.id, c.owner_user_id, c.agent_id, c.title, c.provider_id, p.name, c.selected_model, c.reasoning_effort, cc.project_id,
                t.parent_conversation_id, {ChannelChatterEndpoints.ChatterConversationSql}, {ConversationOrigin.ColumnsSql("c")}
            FROM conversations c
            INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            LEFT JOIN coding_conversations cc ON cc.conversation_id = c.id
            LEFT JOIN team_members t ON t.conversation_id = c.id
            WHERE c.id=@id AND c.owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? FeatureEndpoints.ReadConversationResponse(reader) with { ChannelChatter = reader.GetBoolean(10), BranchedFrom = ConversationOrigin.Read(reader, 11) }
            : null;
    }

    private static async Task<IResult> ListTemplatesAsync(CommandTemplateStore store, CancellationToken cancellationToken) =>
        Results.Ok((await store.ListAsync(cancellationToken)).Select(Template).ToArray());

    private static async Task<IResult> CreateTemplateAsync(
        TemplateRequest request,
        CurrentIdentity currentIdentity,
        CommandTemplateStore store,
        CommandRegistry registry,
        CancellationToken cancellationToken)
    {
        if (ValidateTemplate(request, registry) is { } invalid) return invalid;
        var (status, created) = await store.CreateAsync(
            currentIdentity.User.Id, request.Name!, request.Content!, cancellationToken);
        return status switch
        {
            CommandTemplateStore.WriteStatus.Written => Results.Json(Template(created!), statusCode: StatusCodes.Status201Created),
            CommandTemplateStore.WriteStatus.Limit => Results.Conflict(new
            {
                error = $"At most {CommandTemplateStore.MaximumTemplates} global command templates can be saved.",
                code = "command_template_limit"
            }),
            _ => NameConflict(request.Name!)
        };
    }

    private static async Task<IResult> UpdateTemplateAsync(
        Guid templateId,
        TemplateRequest request,
        CommandTemplateStore store,
        CommandRegistry registry,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision is not { } expected || expected < 1)
            return Invalid("expectedRevision is required.");
        if (ValidateTemplate(request, registry) is { } invalid) return invalid;
        var (status, updated) = await store.UpdateAsync(
            templateId, request.Name!, request.Content!, expected, cancellationToken);
        return status switch
        {
            CommandTemplateStore.WriteStatus.Written => Results.Ok(Template(updated!)),
            CommandTemplateStore.WriteStatus.NotFound => TemplateGone(),
            CommandTemplateStore.WriteStatus.Stale => StaleRevision(),
            _ => NameConflict(request.Name!)
        };
    }

    // A bare 404 reaches the Settings page as "404 Not Found"; say what happened and what to do.
    private static IResult TemplateGone() =>
        Results.NotFound(new { error = "This template no longer exists: it was deleted elsewhere. Reload the templates." });

    private static async Task<IResult> DeleteTemplateAsync(
        Guid templateId,
        string? expectedRevision,
        CommandTemplateStore store,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(expectedRevision, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var expected) || expected < 1)
            return Invalid("expectedRevision must be the template's current revision.");
        return await store.DeleteAsync(templateId, expected, cancellationToken) switch
        {
            CommandTemplateStore.WriteStatus.Written => Results.NoContent(),
            CommandTemplateStore.WriteStatus.NotFound => TemplateGone(),
            _ => StaleRevision()
        };
    }

    private static IResult? ValidateTemplate(TemplateRequest request, CommandRegistry registry)
    {
        if (!CommandNames.IsValid(request.Name))
            return Invalid("name must be 1-32 lowercase letters, digits, '_' or '-', starting with a letter or digit.");
        if (registry.IsReserved(request.Name!))
            return Results.Conflict(new { error = $"/{request.Name} is a built-in command and cannot be replaced.", code = "command_name_reserved" });
        if (request.Content is null) return Invalid("content is required.");
        var parsed = CommandTemplateParser.Parse(request.Name!, CommandSources.Global, null, null, request.Content);
        return parsed.Template is null ? Invalid(string.Join(" ", parsed.Errors)) : null;
    }

    private static TemplateResponse Template(CommandTemplateStore.StoredTemplate stored)
    {
        // Stored content passed validation when saved; a stricter later parser reports
        // through command listings, so the API still returns the row.
        var parsed = CommandTemplateParser.Parse(stored.Name, CommandSources.Global, null, stored.Id, stored.Content).Template;
        return new(stored.Id, stored.Name, stored.Content, stored.Revision, parsed?.Description, parsed?.ArgumentHint,
            parsed?.Agent, parsed?.Model, parsed?.Subagent ?? false, stored.CreatedAt, stored.UpdatedAt);
    }

    private static IResult NameConflict(string name) =>
        Results.Conflict(new { error = $"A global command template named /{name} already exists.", code = "command_name_conflict" });

    private static IResult StaleRevision() =>
        Results.Conflict(new { error = "The template changed since it was loaded. Reload it and apply the change again.", code = "stale_revision" });

    private static string Tone(CommandTone tone) => tone switch
    {
        CommandTone.Success => "success",
        CommandTone.Warning => "warning",
        CommandTone.Error => "error",
        _ => "info"
    };

    private static IResult Invalid(string error) => Results.BadRequest(new { error });

    /// <param name="ResumeRunId">The context a turn command continues (the composer's "Context to continue"), as for POST /turns.</param>
    internal sealed record ExecuteCommandRequest(string? Name, string? Arguments, string? RequestId, Guid? ResumeRunId = null);
    internal sealed record TemplateRequest(string? Name, string? Content, int? ExpectedRevision);
    private sealed record CommandListResponse(
        IReadOnlyList<CommandResponse> Commands, IReadOnlyList<CommandDiagnosticResponse> Diagnostics);
    // Mcp is set exactly for an MCP prompt (source "mcp"): its server, prompt and declared arguments,
    // and whether the server completes argument values (POST .../mcp/complete).
    private sealed record CommandResponse(
        string Name, string Description, string? ArgumentHint, string Source, string Kind,
        IReadOnlyList<string> Aliases, string? Path, McpCommandResponse? Mcp);
    private sealed record McpCommandResponse(
        Guid ServerId, string ServerName, string Prompt, IReadOnlyList<McpArgumentResponse> Arguments, bool Completions);
    private sealed record McpArgumentResponse(string Name, string? Title, string? Description, bool Required);
    private sealed record CommandDiagnosticResponse(string Source, string? Path, string? Name, string Severity, string Message);
    private sealed record CommandExecutionResponse(
        string Command, string Outcome, string Disposition, string Tone, string? Message,
        FeatureEndpoints.ConversationResponse? Conversation, FeatureEndpoints.TurnResponse? Turn);
    private sealed record TemplateResponse(
        Guid Id, string Name, string Content, int Revision, string? Description, string? ArgumentHint,
        string? Agent, string? Model, bool Subagent, DateTime CreatedAt, DateTime UpdatedAt);
}

// The owner's conversation, read (and in a mutation locked) with its provider. NO KEY: what ends a tool call holds its run and then
// takes the conversation's key lock, while a command that locked the conversation waits for that run.
internal sealed class WebRouteAuthority(Guid ownerUserId, Guid conversationId) : ICommandRouteAuthority
{
    public CommandSurface Surface => CommandSurface.Web;
    public Guid OwnerUserId => ownerUserId;

    public async Task<CommandRoute?> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool lockRows,
        CancellationToken cancellationToken)
    {
        if (lockRows)
        {
            await using var owner = new NpgsqlCommand(
                "SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction);
            owner.Parameters.AddWithValue("owner", ownerUserId);
            await owner.ExecuteScalarAsync(cancellationToken);
        }
        await using var command = new NpgsqlCommand("""
            SELECT c.title, c.id, c.agent_id, ag.name, c.selected_model, c.reasoning_effort,
                   p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order,
                   p.embedding_dimensions, p.configuration::text,
                   EXISTS(SELECT 1 FROM team_members t WHERE t.conversation_id=c.id)
            FROM conversations c
            INNER JOIN agents ag ON ag.id=c.agent_id AND ag.owner_user_id=c.owner_user_id
            INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE c.id=@conversation AND c.owner_user_id=@owner
            """ + (lockRows ? " FOR NO KEY UPDATE OF c, p" : string.Empty), connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(ownerUserId, reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(0),
            ProviderConfig.Read(reader, 6), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetBoolean(17));
    }
}
