using Npgsql;
using NpgsqlTypes;

internal enum ConversationBranchStatus { Created, Replayed, NotFound, NotBranchable, Busy, RequestConflict, Changed, FilesDiffer }

/// <summary>What the branch's composer starts with after branching at a person's message: that message, not sent. Its files are
/// staged in the new conversation already.</summary>
internal sealed record ConversationBranchDraft(string Content, IReadOnlyList<Guid> SkillIds);

/// <summary>Where to branch: at a message, or in a project conversation at one of its checkpoints.</summary>
internal sealed record BranchPlace(Guid? Message, Guid? Checkpoint);

internal sealed record ConversationBranchOutcome(ConversationBranchStatus Status, Guid? ConversationId = null,
    ConversationBranchDraft? Draft = null, string? Message = null);

/// <summary>
/// Branch (docs/context.md "Branch"): a new conversation that goes on from an earlier point of another one, which stays as it
/// is. The point is a message: a reply keeps everything up to the end of its turn, a person's message everything before it.
/// The visible history up to there is copied in one transaction (<see cref="ConversationBranchCopy"/>), with the summary, the
/// context frames and the settings a turn at that point had, so the branch's first request starts with the bytes the original
/// sent and the provider's prompt cache serves them. Nothing that runs, waits or is bound to the original is copied.
/// A project conversation's branch also gets the files of that point, in a worktree and on a git branch of its own
/// (<see cref="CodingService.PrepareBranchAsync"/>); there the point can also be a checkpoint.
/// </summary>
internal sealed class ConversationBranchService(IConfiguration configuration, CodingService? coding = null)
{
    internal const int MaximumTitleLength = 200;

    // A long history is thousands of rows with their tool outputs.
    private const int CopyTimeoutSeconds = 300;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal Task<ConversationBranchOutcome> BranchAsync(Guid owner, Guid conversation, Guid message, string? requestId,
        CancellationToken cancellationToken) => BranchAsync(owner, conversation, new BranchPlace(message, null), requestId, false, cancellationToken);

    /// <param name="acceptFiles">The person was told that the files of the point cannot be restored exactly, and goes on.</param>
    internal async Task<ConversationBranchOutcome> BranchAsync(Guid owner, Guid conversation, BranchPlace place, string? requestId,
        bool acceptFiles, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var start = await StartAsync(owner, conversation, place, requestId, cancellationToken);
                if (start?.Differs is { } differs && !acceptFiles) return new(ConversationBranchStatus.FilesDiffer, Message: differs);
                var (outcome, moved) = await BranchOnceAsync(owner, conversation, place, requestId, start, cancellationToken);
                if (!moved)
                {
                    if (outcome.Status is ConversationBranchStatus.Created or ConversationBranchStatus.Replayed && start is not null)
                        coding!.PrepareWorktree(owner, outcome.ConversationId!.Value);
                    return outcome;
                }
                // The conversation went on between its files and its history.
                if (attempt == 3) return Changed;
            }
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "conversations_branch_request_idx")
        {
            // The same request, sent twice at once: the other one made the branch.
            return (await BranchOnceAsync(owner, conversation, place, requestId, null, cancellationToken)).Outcome;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation
            && exception.ConstraintName == "conversations_provider_fkey")
        {
            return new(ConversationBranchStatus.Changed,
                Message: "The provider of this conversation is being removed. Choose another model for it first, then branch.");
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.ForeignKeyViolation
            or PostgresErrorCodes.DeadlockDetected)
        {
            return Changed;
        }
    }

    private static readonly ConversationBranchOutcome Changed = new(ConversationBranchStatus.Changed,
        Message: "The conversation, or something it uses, was changed or deleted meanwhile. Nothing was created; try again.");

    // A project conversation's files at the point, before any lock: git may have to start the environment. Null for a chat, and
    // when the answer needs no files (a repeated request, a refusal).
    private async Task<BranchStart?> StartAsync(Guid owner, Guid conversation, BranchPlace place, string? requestId, CancellationToken cancellationToken)
    {
        if (coding is null) return null;
        ConversationBranchPoint point;
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            await using (var project = new NpgsqlCommand("""
                SELECT 1 FROM coding_conversations WHERE conversation_id=@conversation AND owner_user_id=@owner
                    AND NOT EXISTS(SELECT 1 FROM team_members member WHERE member.conversation_id=@conversation);
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                project.Parameters.AddWithValue("conversation", conversation);
                project.Parameters.AddWithValue("owner", owner);
                if (await project.ExecuteScalarAsync(cancellationToken) is null) return null;
            }
            if (requestId is not null && await ExistingAsync(ownerDb.Connection, ownerDb.Transaction, owner, requestId, cancellationToken) is not null
                || await PointAsync(ownerDb.Connection, ownerDb.Transaction, owner, conversation, place, cancellationToken) is not { } found
                || Refusal(place, found) is not null) return null;
            point = found;
        }
        return await coding.PrepareBranchAsync(owner, conversation, point, cancellationToken);
    }

    private static ConversationBranchOutcome? Refusal(BranchPlace place, ConversationBranchPoint? point) =>
        point is null ? place.Checkpoint is null ? new(ConversationBranchStatus.NotFound, Message: "That message is not part of this conversation.")
            : new(ConversationBranchStatus.NotBranchable, Message:
                "That checkpoint is not one of this conversation's own turns. Start a new conversation with its files instead.")
        : point.Hidden ? new(ConversationBranchStatus.NotBranchable, Message: $"That {(point.CheckpointId is null ? "message" : "turn")} is hidden by a rewind.")
        : point.FromHarness ? new(ConversationBranchStatus.NotBranchable, Message: "Harness wrote that message; branch at a message of yours or at a reply.")
        : point.RunStatus is "queued" or "running"
            ? new(ConversationBranchStatus.Busy, Message: "That turn is still running. Branch at an earlier message, or when it has ended.") : null;

    // Moved: the project conversation's files are no longer those of start, or it became a project conversation meanwhile.
    private async Task<(ConversationBranchOutcome Outcome, bool Moved)> BranchOnceAsync(Guid owner, Guid conversation, BranchPlace place,
        string? requestId, BranchStart? start, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // SHARE: a new turn, a rewind or the deletion of the original waits for the copy.
        string title;
        bool project;
        await using (var lockRow = new NpgsqlCommand("""
            SELECT c.title, EXISTS(SELECT 1 FROM team_members member WHERE member.conversation_id=c.id),
                   EXISTS(SELECT 1 FROM coding_conversations coding WHERE coding.conversation_id=c.id)
            FROM conversations c WHERE c.id=@conversation AND c.owner_user_id=@owner FOR SHARE OF c;
            """, connection, transaction))
        {
            lockRow.Parameters.AddWithValue("conversation", conversation);
            lockRow.Parameters.AddWithValue("owner", owner);
            await using var reader = await lockRow.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return (new(ConversationBranchStatus.NotFound), false);
            if (reader.GetBoolean(1))
                return (new(ConversationBranchStatus.NotBranchable, Message: "This is a subagent's transcript; branch the conversation it works for."), false);
            title = reader.GetString(0);
            project = reader.GetBoolean(2);
        }
        var point = await PointAsync(connection, transaction, owner, conversation, place, cancellationToken);
        if (requestId is not null && await ExistingAsync(connection, transaction, owner, requestId, cancellationToken) is { } existing)
            return (existing.Message != (place.Message ?? point?.MessageId ?? existing.Message) || existing.Source is { } source && source != conversation
                ? new(ConversationBranchStatus.RequestConflict, Message: "This requestId already made another branch.")
                : new(ConversationBranchStatus.Replayed, existing.Conversation,
                    point is null ? null : await DraftAsync(connection, transaction, point, cancellationToken)), false);
        if (Refusal(place, point) is { } refusal) return (refusal, false);
        if (point is null) throw new InvalidOperationException("A missing branch point was not refused.");
        if (project ? start is null || start.Point != await BranchPointFiles.ReadAsync(connection, transaction, conversation, point, cancellationToken)
            : start is not null) return (Changed, true);

        var branch = Guid.NewGuid();
        var branchTitle = await TitleAsync(connection, transaction, owner, title, cancellationToken);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model, reasoning_effort,
                default_node_id, subagent_number, branched_from_conversation_id, branched_from_message_id, branch_request_id)
            SELECT @branch, owner_user_id, agent_id, @title, provider_id, selected_model, reasoning_effort,
                default_node_id, subagent_number, id, @message, @request
            FROM conversations WHERE id=@conversation AND owner_user_id=@owner;
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("branch", branch);
            insert.Parameters.AddWithValue("conversation", conversation);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("message", point.MessageId);
            insert.Parameters.Add("request", NpgsqlDbType.Text).Value = (object?)requestId ?? DBNull.Value;
            insert.Parameters.AddWithValue("title", branchTitle);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        if (start is not null && !await CodingService.InsertBranchAsync(connection, transaction, owner, conversation, branch, branchTitle, start, cancellationToken))
            return (new(ConversationBranchStatus.Changed, Message: "The project takes no new conversation now: it is being created or deleted."), false);
        await ConversationBranchCopy.CopyAsync(connection, transaction, owner, conversation, branch, point, start?.Point.Before, CopyTimeoutSeconds,
            cancellationToken);
        if (start is not null) await CodingService.RecordBranchStartAsync(connection, transaction, branch, start, cancellationToken);
        var draft = await DraftAsync(connection, transaction, point, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (new(ConversationBranchStatus.Created, branch, draft), false);
    }

    /// <summary>"Title (branch)", then "Title (branch 2)" and so on, also for a branch of a branch.</summary>
    private static async Task<string> TitleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, string title,
        CancellationToken cancellationToken)
    {
        var stem = Stem(title);
        await using var command = new NpgsqlCommand(
            "SELECT title FROM conversations WHERE owner_user_id=@owner AND starts_with(title, @stem || ' (branch');", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("stem", stem);
        var highest = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (Number(reader.GetString(0)[stem.Length..]) is { } number) highest = Math.Max(highest, number);
        return stem + (highest == 0 ? " (branch)" : $" (branch {highest + 1})");

        static string Stem(string title)
        {
            var at = title.LastIndexOf(" (branch", StringComparison.Ordinal);
            var stem = at > 0 && Number(title[at..]) is not null ? title[..at] : title;
            // Room for the longest number.
            return TextBounds.Truncate(stem, MaximumTitleLength - " (branch 2147483647)".Length).TrimEnd();
        }
        static int? Number(string suffix) => suffix == " (branch)" ? 1
            : suffix.StartsWith(" (branch ", StringComparison.Ordinal) && suffix.EndsWith(')')
                && int.TryParse(suffix[" (branch ".Length..^1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var number) && number is > 1 and < int.MaxValue ? number : null;
    }

    private static async Task<(Guid Conversation, Guid? Source, Guid? Message)?> ExistingAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, string requestId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, branched_from_conversation_id, branched_from_message_id FROM conversations
            WHERE owner_user_id=@owner AND branch_request_id=@request;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("request", requestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)) : null;
    }

    private static Task<ConversationBranchPoint?> PointAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid conversation, BranchPlace place, CancellationToken cancellationToken) => place.Checkpoint is { } checkpoint
            ? CheckpointPointAsync(connection, transaction, owner, conversation, checkpoint, cancellationToken)
            : PointAsync(connection, transaction, owner, conversation, place.Message!.Value, cancellationToken);

    // The place of a checkpoint in the history: the end of its turn; inside one, right after the tool calls it was taken for; for the
    // person's own (a milestone or sync between turns), the end of the turn before. The branch's start has no message before it, and
    // a subagent's lies inside a turn of another conversation.
    private static async Task<ConversationBranchPoint?> CheckpointPointAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, Guid checkpoint, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT input.id, run.id, CASE WHEN k.run_id IS NULL OR k.kind='turn' THEN NULL ELSE k.run_sequence END AS after_sequence,
                   COALESCE((SELECT min(part.start_offset) FROM conversation_input_appends part
                       WHERE part.message_id=input.id AND part.after_sequence>=k.run_sequence), char_length(input.content)),
                   input.execution_scope_id,
                   run.transcript_hidden_by IS NOT NULL OR k.run_id IS NOT NULL AND run.visible_through_sequence IS NOT NULL
                       AND (k.kind='turn' OR k.run_sequence>run.visible_through_sequence),
                   run.status, run.created_at, input.created_at, CASE WHEN k.kind='turn' THEN run.completed_at ELSE k.created_at + interval '1 microsecond' END, k.id
            FROM coding_checkpoints k JOIN LATERAL (
                SELECT r.* FROM runs r WHERE r.conversation_id=k.conversation_id AND r.owner_user_id=@owner
                  AND CASE WHEN k.run_id IS NULL THEN r.transcript_hidden_by IS NULL AND r.created_at<k.created_at ELSE r.id=k.run_id END
                ORDER BY r.created_at DESC, r.id DESC LIMIT 1) run ON TRUE
            JOIN messages input ON input.run_id=run.id AND input.run_sequence=0 AND input.role='user'
            WHERE k.id=@checkpoint AND k.conversation_id=@conversation AND k.kind<>'base';
            """, connection, transaction);
        command.Parameters.AddWithValue("checkpoint", checkpoint);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        ConversationBranchPoint.InputPart? part = reader.IsDBNull(2) ? null : new(reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(3));
        return new(reader.GetGuid(0), part is null, reader.GetGuid(1), part, reader.GetGuid(4), reader.GetBoolean(5), false, reader.GetString(6),
            reader.GetDateTime(7), reader.GetDateTime(8), reader.IsDBNull(9) ? DateTime.UnixEpoch : reader.GetDateTime(9), reader.GetGuid(10));
    }

    // The message with this ID: a stored one, or a part of one that reached the agent while it worked (DeliveredMessages).
    private static async Task<ConversationBranchPoint?> PointAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, Guid message, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT m.id, m.role, m.run_id, NULL::integer AS after_sequence, NULL::integer AS part_offset, NULL::integer AS part_end,
                   m.execution_scope_id, NOT {TranscriptVisibility.MessageSql("m")} AS hidden,
                   m.role='user' AND COALESCE(run.request_id LIKE 'wake:%', FALSE) AS from_harness,
                   run.status, run.created_at, m.created_at,
                   -- What the model had at that point. A reply: what its turn ended with. A person's message: what the turn's
                   -- first request had, so a summary made for that request counts.
                   CASE WHEN m.run_id IS NULL THEN m.created_at WHEN m.role='assistant' THEN run.completed_at ELSE COALESCE(LEAST(
                       (SELECT min(output.created_at) FROM messages output WHERE output.run_id=run.id AND output.run_sequence>0),
                       (SELECT min(output.created_at) FROM reasoning_messages output WHERE output.run_id=run.id),
                       (SELECT min(output.requested_at) FROM tool_executions output WHERE output.run_id=run.id)), run.completed_at) END AS as_of
            FROM messages m LEFT JOIN runs run ON run.id=m.run_id
            WHERE m.id=@message AND m.conversation_id=@conversation AND m.owner_user_id=@owner
            UNION ALL
            SELECT input.id, input.role, input.run_id, part.after_sequence, part.start_offset, part.end_offset,
                   input.execution_scope_id, NOT ({TranscriptVisibility.MessageSql("input")}
                       AND NOT COALESCE(part.after_sequence>0 AND part.after_sequence>=run.visible_through_sequence, FALSE)),
                   part.origin<>'user_steering', run.status, run.created_at, input.created_at, part.delivered_at
            FROM conversation_input_appends part JOIN messages input ON input.id=part.message_id JOIN runs run ON run.id=input.run_id
            WHERE part.id=@message AND part.conversation_id=@conversation AND input.owner_user_id=@owner;
            """, connection, transaction);
        command.Parameters.AddWithValue("message", message);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetString(1) == "assistant", reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : new(reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)),
            reader.GetGuid(6), reader.GetBoolean(7), reader.GetBoolean(8), reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetDateTime(10), reader.GetDateTime(11),
            reader.IsDBNull(12) ? DateTime.UnixEpoch : reader.GetDateTime(12));
    }

    private static async Task<ConversationBranchDraft?> DraftAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ConversationBranchPoint point, CancellationToken cancellationToken)
    {
        if (point.Reply || point.CheckpointId is not null) return null;
        await using var command = new NpgsqlCommand($"""
            SELECT CASE WHEN @start IS NULL THEN {DeliveredMessages.OpeningContentSql("m")}
                       ELSE substring(m.content FROM @start::integer + 1 FOR @end::integer - @start::integer) END,
                   -- The skills of a turn's message are those it was sent with; a later part's are not told apart from them.
                   ARRAY(SELECT chosen.skill_id FROM message_skill_attachments chosen
                       WHERE chosen.message_id=m.id AND @start IS NULL ORDER BY chosen.ordinal)
            FROM messages m WHERE m.id=@message;
            """, connection, transaction);
        command.Parameters.AddWithValue("message", point.MessageId);
        command.Parameters.Add("start", NpgsqlDbType.Integer).Value = (object?)point.Part?.Start ?? DBNull.Value;
        command.Parameters.Add("end", NpgsqlDbType.Integer).Value = (object?)point.Part?.End ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var content = reader.GetString(0);
        return new(point.Part is null ? content : DeliveredMessages.Text("user_steering", content), reader.GetFieldValue<Guid[]>(1));
    }
}

/// <summary>What the agent is told of the branch: its history names commands, subagents and timers that are not here.</summary>
internal static class ConversationBranchNote
{
    internal const string Text = "This chat was branched from an earlier point of another one. Background work, subagents, timers and goals named before "
        + "this message belong to that chat: they cannot be read, messaged or stopped here, and nothing of them is waited for.";

    /// <summary>The note for a run without a status (a native agent), before its message.</summary>
    internal static string InputBlock(string text) => $"[Harness]\n{text}\n[/Harness]";

    /// <summary>What a lookup of an unknown command or subagent adds in a branch.</summary>
    internal const string Unknown = "This chat is a branch: what was started before the branch belongs to the original chat and cannot be reached here.";

    /// <summary>Whether this is the branch's own first run: the one before it, of those still visible, is a copy.</summary>
    internal static async Task<bool> IsDueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT before.copied_from_id IS NOT NULL FROM runs run JOIN runs before ON before.execution_scope_id=run.execution_scope_id
                AND before.owner_user_id=run.owner_user_id AND (before.created_at, before.id)<(run.created_at, run.id)
            WHERE run.id=@run AND run.owner_user_id=@owner AND before.transcript_hidden_by IS NULL
            ORDER BY before.created_at DESC, before.id DESC LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal static async Task<bool> IsBranchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT branched_from_message_id IS NOT NULL FROM conversations WHERE id=@conversation AND owner_user_id=@owner;", connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}

/// <summary>The conversation that a branch was made from, for the link to it.</summary>
internal sealed record ConversationOrigin(Guid Id, string Title)
{
    /// <summary>Two columns: its ID and its title, both null for a conversation that is no branch and when the original is gone.</summary>
    internal static string ColumnsSql(string conversation) =>
        $"{conversation}.branched_from_conversation_id, (SELECT original.title FROM conversations original WHERE original.id={conversation}.branched_from_conversation_id)";

    internal static ConversationOrigin? Read(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) || reader.IsDBNull(ordinal + 1) ? null : new(reader.GetGuid(ordinal), reader.GetString(ordinal + 1));
}

internal static class ConversationBranchEndpoints
{
    internal sealed record BranchRequest(Guid? MessageId, string? RequestId = null, Guid? CheckpointId = null, bool AcceptFiles = false);
    internal sealed record BranchResponse(FeatureEndpoints.ConversationResponse Conversation, ConversationBranchDraft? Draft);

    internal static void MapConversationBranch(this WebApplication app) =>
        app.MapPost("/api/conversations/{conversationId:guid}/branch", BranchAsync);

    private static Task<IResult> BranchAsync(Guid conversationId, BranchRequest request, ConversationBranchService branches,
        IConfiguration configuration, CurrentIdentity identity, CancellationToken cancellationToken) => CodingEndpoints.GuardAsync(async () =>
    {
        if (request.MessageId is null == request.CheckpointId is null)
            return Results.BadRequest(new { error = "messageId or checkpointId is required, and not both." });
        var requestId = request.RequestId?.Trim();
        if (requestId is { Length: 0 or > 200 } || requestId is not null && !TextBounds.IsPersistable(requestId))
            return Results.BadRequest(new { error = "requestId must contain 1 to 200 characters." });
        var outcome = await branches.BranchAsync(identity.User.Id, conversationId, new BranchPlace(request.MessageId, request.CheckpointId), requestId,
            request.AcceptFiles, cancellationToken);
        if (outcome.ConversationId is not { } branch)
            return outcome.Status switch
            {
                ConversationBranchStatus.NotFound => outcome.Message is null ? ApiErrors.NotFound("conversation")
                    : Results.NotFound(new { error = outcome.Message }),
                _ => Results.Conflict(new
                {
                    error = outcome.Message,
                    code = outcome.Status switch
                    {
                        ConversationBranchStatus.Busy => "conversation_busy",
                        ConversationBranchStatus.RequestConflict => "request_conflict",
                        ConversationBranchStatus.Changed => "conversation_changed",
                        ConversationBranchStatus.FilesDiffer => "files_differ",
                        _ => "message_not_branchable"
                    }
                })
            };
        var created = await ConversationListEndpoints.ReadAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, [branch], cancellationToken);
        if (created.Count == 0) return ApiErrors.NotFound("conversation"); // A branch of this request that was deleted meanwhile.
        var response = new BranchResponse(created[0], outcome.Draft);
        return outcome.Status == ConversationBranchStatus.Created ? Results.Created($"/api/conversations/{branch}", response) : Results.Ok(response);
    });
}

/// <summary>Where a branch leaves the original. <c>MessageId</c> is the stored message, <c>Part</c> the part of it that is meant
/// (steering). <c>AsOf</c> is the time whose summaries the model had at that point. <c>CheckpointId</c>: the point was named by a
/// checkpoint of a project conversation, whose files the branch has.</summary>
internal sealed record ConversationBranchPoint(Guid MessageId, bool Reply, Guid? RunId, ConversationBranchPoint.InputPart? Part,
    Guid ScopeId, bool Hidden, bool FromHarness, string? RunStatus, DateTime? RunCreatedAt, DateTime CreatedAt, DateTime AsOf, Guid? CheckpointId = null)
{
    /// <param name="AfterSequence">The turn's last stored row before it.</param>
    internal sealed record InputPart(int AfterSequence, int Start, int End);

    /// <summary>The point's own turn is copied: whole for a reply, up to the part for steering.</summary>
    internal bool KeepsRun => Reply || Part is not null;
}
