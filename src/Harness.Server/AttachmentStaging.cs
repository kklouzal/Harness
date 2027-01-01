using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The web staging seam (docs/media.md): a file staged in a conversation's composer for its next turn.
/// User uploads, attached MCP resources and media an MCP prompt returns are all staged here, under the
/// same per-turn limits, MIME classification, managed-copy publication and retirement.
/// </summary>
internal sealed class AttachmentStaging(IConfiguration configuration, IServiceProvider services,
    ILogger<AttachmentStaging> logger)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // Resolved on first use: endpoints that only may stage (command execution) must not require
    // workspace configuration for commands that never do.
    private ExecutionRootResolver ExecutionRoots => services.GetRequiredService<ExecutionRootResolver>();

    internal enum StageStatus { Staged, NotFound, AgentChanged, TurnLimit }

    internal sealed record StageResult(StageStatus Status, AttachmentMetadata? Attachment = null);

    /// <summary>
    /// Stages one file. <paramref name="fileName"/> must already be a valid attachment file name
    /// (<see cref="AttachmentEndpoints.TryFileName"/>) and <paramref name="bytes"/> at most
    /// <see cref="AttachmentLimits.FitsFileLimit"/>; the per-turn count and size limits apply to
    /// everything staged in the conversation. With <paramref name="copyOf"/>, a file of the owner that has these bytes, the
    /// database keeps them once for both. A publication whose outcome cannot be confirmed throws
    /// <see cref="AttachmentPublicationUnconfirmedException"/> with the retained copy's identity.
    /// </summary>
    internal async Task<StageResult> StageAsync(Guid owner, Guid conversationId, string fileName, string? declaredMediaType,
        byte[] bytes, CancellationToken cancellationToken, Guid? copyOf = null)
    {
        if (!AttachmentLimits.FitsFileLimit(bytes))
            throw new ArgumentOutOfRangeException(nameof(bytes), "A staged attachment exceeds the per-file limit.");
        var (kind, mediaType) = AttachmentMedia.Classify(declaredMediaType, fileName);
        const string agentSql = """
            SELECT a.id FROM conversations c
            JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            WHERE c.id=@conversation AND c.owner_user_id=@owner
            FOR KEY SHARE OF a;
            """;
        const string conversationSql = """
            SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE;
            -- A statement of its own, so it sees a move into a project that held the lock before (ProjectFromConversation).
            SELECT agent_id, EXISTS(SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id=c.id) FROM conversations c
            WHERE id=@conversation AND owner_user_id=@owner;
            """;
        const string stagedSql = $"""
            SELECT count(*), COALESCE(sum(byte_length), 0)
            FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND message_id IS NULL AND {AttachmentProvenance.WebStaged};
            """;
        async Task<bool> WithinTurnLimitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            await using var command = new NpgsqlCommand(stagedSql, connection, transaction);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return reader.GetInt64(0) < AttachmentLimits.MaxFilesPerTurn
                && reader.GetInt64(1) + bytes.LongLength <= AttachmentLimits.MaxTurnBytes;
        }

        // Reserve: read the conversation's agent and refuse an evidently full turn without locks.
        // The root (a remote project share probe of up to 20 s, a pending worktree's creation) and
        // the copy (up to the 256 MiB media ceiling) are prepared before the conversation row is locked; the lock then
        // rechecks the agent and the limits and is held only through the insert and COMMIT, which the
        // publication protocol requires (ManagedAttachmentPublication). A refused or failed staging
        // removes its copy (CreatedFile disposal or Rollback).
        Guid agentId;
        await using (var reserve = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
        {
            var connection = reserve.Connection;
            await using (var command = new NpgsqlCommand(
                "SELECT agent_id FROM conversations WHERE id=@conversation AND owner_user_id=@owner",
                connection))
            {
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("owner", owner);
                if (await command.ExecuteScalarAsync(cancellationToken) is not Guid agent) return new(StageStatus.NotFound);
                agentId = agent;
            }
            if (!await WithinTurnLimitAsync(connection, reserve.Transaction)) return new(StageStatus.TurnLimit);
        }

        // Write: a coding conversation whose worktree is still pending gets it first, exactly as
        // before a run or a channel attachment, so the upload has its inbox.
        var id = Guid.NewGuid();
        var hash = SHA256.HashData(bytes);
        var executionRoots = ExecutionRoots;
        var resolved = await executionRoots.ResolveAsync(owner, agentId, conversationId, cancellationToken);
        if (resolved.Kind == ExecutionRootKind.Worktree)
            await services.GetRequiredService<CodingRunHooks>().EnsureWorktreeAsync(owner, resolved, cancellationToken);
        var root = executionRoots.Prepare(resolved);
        var relative = Path.Combine(root.ManagedAreaDirectory("inbox"), id.ToString("D"), fileName)
            .Replace(Path.DirectorySeparatorChar, '/');
        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(relative, root.ServerPath, bytes, cancellationToken);
        try
        {
            // Commit: under the agent key share and the conversation row lock (agent deletion's
            // agent-then-conversation order; the key share also admits the attachment FK check).
            await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            await using (var command = new NpgsqlCommand(agentSql, connection, transaction))
            {
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("owner", owner);
                var agent = await command.ExecuteScalarAsync(cancellationToken);
                if (agent is not Guid) return new(StageStatus.NotFound);
                if ((Guid)agent != agentId) return new(StageStatus.AgentChanged);
            }
            await using (var command = new NpgsqlCommand(conversationSql, connection, transaction))
            {
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("owner", owner);
                await using var current = await command.ExecuteReaderAsync(cancellationToken);
                await current.NextResultAsync(cancellationToken);
                if (!await current.ReadAsync(cancellationToken)) return new(StageStatus.NotFound);
                // A chat that moved into a project meanwhile has another root than this copy's.
                if (current.GetGuid(0) != agentId || resolved.Kind == ExecutionRootKind.Agent && current.GetBoolean(1))
                    return new(StageStatus.AgentChanged);
            }
            if (!await WithinTurnLimitAsync(connection, transaction)) return new(StageStatus.TurnLimit);

            Guid? holder = null;
            if (copyOf is { } source)
            {
                // The row with the bytes stays until this commits. One that is just being deleted is not found: then this file
                // keeps its own.
                await using var command = new NpgsqlCommand("""
                    SELECT holder.id FROM message_attachments file
                    JOIN message_attachments holder ON holder.id=COALESCE(file.content_of, file.id)
                    WHERE file.id=@source AND file.owner_user_id=@owner AND holder.sha256=@sha256 FOR KEY SHARE OF holder;
                    """, connection, transaction);
                command.Parameters.AddWithValue("source", source);
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("sha256", hash);
                holder = await command.ExecuteScalarAsync(cancellationToken) as Guid?;
            }

            const string insertSql = """
                INSERT INTO message_attachments
                    (id, owner_user_id, agent_id, conversation_id, original_file_name,
                     kind, media_type, byte_length, sha256, content, content_of, workspace_relative_path)
                VALUES (@id, @owner, @agent, @conversation, @name, @kind, @media,
                        @length, @sha256, @content, @holder, @path)
                RETURNING id, original_file_name, kind, media_type, byte_length,
                          encode(sha256, 'hex'), workspace_relative_path, created_at, source_tool_execution_id;
                """;
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("agent", agentId);
            insert.Parameters.AddWithValue("conversation", conversationId);
            insert.Parameters.AddWithValue("name", fileName);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("media", (object?)mediaType ?? DBNull.Value);
            insert.Parameters.AddWithValue("length", bytes.LongLength);
            insert.Parameters.AddWithValue("sha256", hash);
            insert.Parameters.Add("content", NpgsqlDbType.Bytea).Value = holder is null ? bytes : DBNull.Value;
            insert.Parameters.Add("holder", NpgsqlDbType.Uuid).Value = (object?)holder ?? DBNull.Value;
            insert.Parameters.AddWithValue("path", relative);
            AttachmentMetadata metadata;
            await using (var insertedReader = await insert.ExecuteReaderAsync(cancellationToken))
            {
                await insertedReader.ReadAsync(cancellationToken);
                metadata = AttachmentMetadata.Read(insertedReader);
            }
            await ManagedAttachmentPublication.CommitAsync(connection, transaction, _connectionString, createdFile,
                new(id, owner, agentId, conversationId, fileName, kind, mediaType, bytes.LongLength, hash, relative),
                cancellationToken);
            return new(StageStatus.Staged, metadata);
        }
        catch (Exception failure)
        {
            // An unconfirmed publication's copy is retained by its owner (Rollback keeps it).
            createdFile.Rollback(failure);
            throw;
        }
    }

    /// <summary>
    /// Retires files staged by an operation that then failed (an attached resource, a prompt's media), so
    /// a retry does not stage them twice. The operation's own failure stays the reported one; a file that
    /// cannot be retired now stays staged (the owner can remove it) or, once retired, owned by the
    /// retirement journal, which retries its cleanup.
    /// </summary>
    internal async Task RetireAfterFailureAsync(Guid owner, Guid conversationId, IEnumerable<Guid> attachmentIds, Exception? primary)
    {
        foreach (var id in attachmentIds)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await RetireAsync(owner, conversationId, id, confirmMissingCopies: false, timeout.Token);
            }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Staged attachment {AttachmentId} of a failed operation could not be retired now ({ErrorType}; " +
                        "operation failure {PrimaryType}); it stays staged or pending cleanup", id, cleanup.GetType().Name,
                        primary?.GetType().Name ?? "refused");
            }
        }
    }

    internal enum RetireStatus { Retired, NotFound, ConfirmationNotApplicable }

    /// <summary>
    /// Retires one staged attachment: the staged row and its managed-copy ownership are removed
    /// atomically, then the copy is cleaned up (docs/media.md#retiring-staged-copies). Cleanup
    /// failures throw <see cref="AttachmentRetirementCleanupException"/> or
    /// <see cref="AttachmentRetirementUnconfirmedException"/>; the staged receipt is gone either way.
    /// </summary>
    internal async Task<RetireStatus> RetireAsync(Guid owner, Guid conversationId, Guid attachmentId,
        bool confirmMissingCopies, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT {ManagedAttachmentRetirements.Columns}
            FROM message_attachments
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner
              AND message_id IS NULL AND {AttachmentProvenance.WebStaged}
            FOR UPDATE;
            """;
        ManagedAttachmentRetirement? copy;
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            if (!await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, owner, cancellationToken))
                return RetireStatus.NotFound;
            await using (var command = new NpgsqlCommand(sql, connection, transaction))
            {
                command.Parameters.AddWithValue("id", attachmentId);
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("owner", owner);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                copy = await reader.ReadAsync(cancellationToken) ? ManagedAttachmentRetirement.Read(reader) : null;
            }
            if (copy is not null)
            {
                if (confirmMissingCopies) return RetireStatus.ConfirmationNotApplicable;
                if (!ManagedAttachmentRetirements.HasOwnFile(copy))
                {
                    await using var delete = new NpgsqlCommand("DELETE FROM message_attachments WHERE id=@id", connection, transaction);
                    delete.Parameters.AddWithValue("id", attachmentId);
                    await delete.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return RetireStatus.Retired;
                }
                await ManagedAttachmentRetirements.RecordAsync(connection, transaction, copy, "user_deleted", cancellationToken);
                await ManagedAttachmentRetirements.CommitAsync(connection, transaction, _connectionString, [copy], cancellationToken);
            }
        }
        // This is deliberate same-ID reconciliation, not replay of an
        // ambiguous database mutation. Retired ownership survives parents.
        copy ??= await ManagedAttachmentRetirements.ReadOwnedAsync(_connectionString, owner, conversationId, attachmentId,
            cancellationToken);
        if (copy is null) return RetireStatus.NotFound;
        await ManagedAttachmentRetirements.CleanupAsync(_connectionString, ExecutionRoots, copy, explicitReconciliation: true,
            cancellationToken, confirmMissingCopies);
        return RetireStatus.Retired;
    }
}
