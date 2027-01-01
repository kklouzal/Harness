using Npgsql;

internal enum ConversationTurnEditStatus { Admitted, Replayed, NotFound, Busy, NotEditable, AdmissionRefused }

internal sealed record ConversationTurnEditOutcome(
    ConversationTurnEditStatus Status,
    ConversationTurnAdmissionOutcome? Admission = null,
    string? Message = null,
    CodingRestoreOutcome? Restore = null);

/// <summary>
/// Edit and resend (docs/context.md "Rewind"): the conversation returns to just before one of its
/// user turns, which is hidden with everything after it, and the edited text is admitted as the new
/// turn, atomically: the rewind and the admission share one transaction under the conversation row
/// lock, so a refused admission leaves no rewind. A coding conversation also restores its files
/// to how they were when that turn started (<see cref="CodingService.EditTurnAsync"/>, which puts
/// them back when the admission is refused). Other conversations record a transcript-only rewind
/// (<c>conversation_rewinds</c>) that their own admission applies. Refused while the conversation
/// has active work, like every rewind.
/// </summary>
internal sealed class ConversationTurnEditService(
    IConfiguration configuration,
    ConversationTurnAdmissionService admission,
    CodingService coding)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ConversationTurnEditOutcome> EditAsync(Guid ownerUserId, Guid conversationId, Guid runId,
        string content, string? requestId, CancellationToken cancellationToken, IReadOnlyList<Guid>? skillIds = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        bool codingConversation;
        await using (var lockRow = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id = c.id),
                   EXISTS(SELECT 1 FROM team_members task WHERE task.conversation_id = c.id)
            FROM conversations c WHERE c.id = @conversation AND c.owner_user_id = @owner
            FOR UPDATE OF c;
            """, connection, transaction))
        {
            lockRow.Parameters.AddWithValue("conversation", conversationId);
            lockRow.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await lockRow.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return new(ConversationTurnEditStatus.NotFound);
            if (reader.GetBoolean(1))
                return new(ConversationTurnEditStatus.NotEditable,
                    Message: "This is a delegated task transcript; its turns cannot be edited.");
            codingConversation = reader.GetBoolean(0);
        }

        // A retried request returns the turn it already admitted, without rewinding again.
        if (requestId is not null && await ScalarAsync<bool>(
                "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id = @conversation AND request_id = @request)",
                command => command.Parameters.AddWithValue("request", requestId)))
        {
            var replay = await AdmitAsync(null);
            return new(replay.Status == ConversationTurnAdmissionStatus.Replayed
                ? ConversationTurnEditStatus.Replayed : ConversationTurnEditStatus.AdmissionRefused, replay);
        }

        if (await ScalarAsync<bool>($"SELECT {CodingStore.ActiveWorkSql("@conversation")}", _ => { }))
            return new(ConversationTurnEditStatus.Busy, Message:
                "Cannot edit a message while the conversation has an active or queued turn, a running background command, an open project terminal or an unsettled subagent; stop (/stop all stops the subagents too), close or wait for them first.");
        if (await ScalarAsync<bool>("""
                SELECT EXISTS(SELECT 1 FROM conversation_compactions
                    WHERE conversation_id = @conversation AND owner_user_id = @owner AND status = 'pending')
                """, _ => { }))
            return new(ConversationTurnEditStatus.AdmissionRefused,
                new(ConversationTurnAdmissionStatus.CompactionPending));
        if (await TargetRefusalAsync() is { } refusal) return refusal;

        try
        {
            if (codingConversation)
            {
                // The claim keeps the conversation as these checks found it; git runs after this commit.
                var claim = await coding.ClaimEditTurnAsync(connection, transaction, ownerUserId, conversationId, runId, cancellationToken);
                // Not cancellable: a claim committed under a cancelled request would have no one to release it.
                await transaction.CommitAsync(CancellationToken.None);
                var (restore, codingAdmission) = await coding.EditTurnAsync(ownerUserId, conversationId, runId, claim,
                    (admitting, within) => AdmitWithinAsync(admitting, within, null), cancellationToken);
                if (codingAdmission.Status != ConversationTurnAdmissionStatus.Admitted)
                    return new(ConversationTurnEditStatus.AdmissionRefused, codingAdmission);
                admission.NotifyAdmitted(ownerUserId, conversationId);
                return new(ConversationTurnEditStatus.Admitted, codingAdmission, Restore: restore);
            }

            var rewindId = Guid.NewGuid();
            var admitted = await AdmitAsync(new(rewindId, runId, null, HidesTarget: true));
            if (admitted.Status != ConversationTurnAdmissionStatus.Admitted)
                return new(ConversationTurnEditStatus.AdmissionRefused, admitted);
            await using (var record = new NpgsqlCommand("""
                INSERT INTO conversation_rewinds(id, owner_user_id, conversation_id, target_run_id, applied_run_id)
                VALUES (@id, @owner, @conversation, @target, @applied);
                """, connection, transaction))
            {
                record.Parameters.AddWithValue("id", rewindId);
                record.Parameters.AddWithValue("owner", ownerUserId);
                record.Parameters.AddWithValue("conversation", conversationId);
                record.Parameters.AddWithValue("target", runId);
                record.Parameters.AddWithValue("applied", admitted.RunId!.Value);
                await record.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            admission.NotifyAdmitted(ownerUserId, conversationId);
            return new(ConversationTurnEditStatus.Admitted, admitted);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName is "runs_one_active_per_conversation_idx" or "runs_conversation_request_id_idx")
        {
            return new(ConversationTurnEditStatus.AdmissionRefused, new(
                exception.ConstraintName == "runs_one_active_per_conversation_idx"
                    ? ConversationTurnAdmissionStatus.Busy : ConversationTurnAdmissionStatus.RequestConflict));
        }

        Task<ConversationTurnAdmissionOutcome> AdmitAsync(PendingConversationRewind? rewind) =>
            AdmitWithinAsync(connection, transaction, rewind);

        Task<ConversationTurnAdmissionOutcome> AdmitWithinAsync(NpgsqlConnection admitting, NpgsqlTransaction within, PendingConversationRewind? rewind) =>
            admission.AdmitInTransactionAsync(admitting, within, ownerUserId, conversationId, content, requestId, [],
                cancellationToken, editRewind: rewind, editedTurn: true, skillIds: skillIds);

        async Task<T> ScalarAsync<T>(string sql, Action<NpgsqlCommand> bind)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            bind(command);
            return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        // The edited run must be a settled, visible user turn of the ordinary context (the one a
        // new turn continues); its rewind is then always applicable at this admission.
        async Task<ConversationTurnEditOutcome?> TargetRefusalAsync()
        {
            await using var command = new NpgsqlCommand("""
                SELECT r.status, r.transcript_hidden_by IS NOT NULL, scope.kind,
                       EXISTS(SELECT 1 FROM messages m WHERE m.run_id = r.id AND m.run_sequence = 0 AND m.role = 'user')
                FROM runs r JOIN execution_scopes scope ON scope.id = r.execution_scope_id
                WHERE r.id = @run AND r.conversation_id = @conversation AND r.owner_user_id = @owner;
                """, connection, transaction);
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new(ConversationTurnEditStatus.NotFound, Message: "That turn is not part of this conversation.");
            string? reason = null;
            if (!reader.GetBoolean(3)) reason = "That turn has no user message to edit.";
            else if (reader.GetBoolean(1)) reason = "That message is already hidden by an earlier rewind.";
            else if (reader.GetString(2) != "ordinary")
                reason = "Only messages of the ordinary conversation context can be edited, not those of a scheduled occurrence.";
            else if (reader.GetString(0) is "queued" or "running") reason = "That turn is still running.";
            return reason is null ? null : new(ConversationTurnEditStatus.NotEditable, Message: reason);
        }
    }
}

internal static class ConversationTurnEditEndpoints
{
    // SkillIds: the skills the edited message carries (the web offers the original message's again).
    internal sealed record EditTurnRequest(Guid? RunId, string? Content, string? RequestId, IReadOnlyList<Guid>? SkillIds = null);

    internal sealed record EditTurnResponse(MessageResponse Message, RunResponse Run, int? RestoredFiles, int? CheckpointSequence);

    internal static void MapConversationTurnEdits(this WebApplication app) =>
        app.MapPost("/api/conversations/{conversationId:guid}/edit-turn", EditTurnAsync);

    private static async Task<IResult> EditTurnAsync(Guid conversationId, EditTurnRequest request, IConfiguration configuration,
        CurrentIdentity identity, ConversationTurnEditService edits, CancellationToken cancellationToken)
    {
        if (request.RunId is not { } runId || runId == Guid.Empty)
            return Results.BadRequest(new { error = "runId must name the turn whose user message is edited." });
        if (FeatureEndpoints.TurnRequestError(request.Content, request.RequestId) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        ConversationTurnEditOutcome outcome;
        try
        {
            outcome = await edits.EditAsync(identity.User.Id, conversationId, runId, request.Content!, request.RequestId,
                cancellationToken, request.SkillIds);
        }
        catch (CodingEditRestoreKeptException exception)
        {
            return Results.Conflict(new { error = exception.Message, code = "edit_files_not_restored" });
        }
        catch (CodingSettlingException exception)
        {
            return Results.Conflict(new { error = exception.Message, code = "turn_settling" });
        }
        catch (Exception exception) when (exception is CodingConflictException or GitOperationException)
        {
            return Results.Conflict(new { error = exception.Message, code = "turn_not_editable" });
        }
        catch (KeyNotFoundException exception) { return Results.NotFound(new { error = exception.Message }); }
        switch (outcome.Status)
        {
            case ConversationTurnEditStatus.NotFound:
                return outcome.Message is null ? ApiErrors.NotFound("conversation") : Results.NotFound(new { error = outcome.Message });
            case ConversationTurnEditStatus.Busy:
                return Results.Conflict(new { error = outcome.Message, code = "conversation_busy" });
            case ConversationTurnEditStatus.NotEditable:
                return Results.Conflict(new { error = outcome.Message, code = "turn_not_editable" });
            case ConversationTurnEditStatus.AdmissionRefused:
                return FeatureEndpoints.AdmissionFailure(outcome.Admission!)
                       ?? throw new InvalidOperationException("A refused edit admission has no HTTP form.");
        }
        var turn = await FeatureEndpoints.ReadAdmittedTurnAsync(configuration, identity.User.Id, outcome.Admission!,
            cancellationToken);
        return Results.Json(new EditTurnResponse(turn.Message, turn.Run, outcome.Restore?.RestoredPaths,
                outcome.Restore?.Checkpoint.Sequence),
            statusCode: StatusCodes.Status202Accepted);
    }
}
