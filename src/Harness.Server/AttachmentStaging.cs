using System.Security.Cryptography;
using Npgsql;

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
    /// <see cref="AttachmentLimits.MaxFileBytes"/>; the per-turn count and size limits apply to
    /// everything staged in the conversation. A publication whose outcome cannot be confirmed throws
    /// <see cref="AttachmentPublicationUnconfirmedException"/> with the retained copy's identity.
    /// </summary>
    internal async Task<StageResult> StageAsync(Guid owner, Guid conversationId, string fileName, string? declaredMediaType,
        byte[] bytes, CancellationToken cancellationToken)
    {
        if (bytes.LongLength > AttachmentLimits.MaxFileBytes)
            throw new ArgumentOutOfRangeException(nameof(bytes), "A staged attachment exceeds the per-file limit.");
        var (kind, mediaType) = AttachmentMedia.Classify(declaredMediaType, fileName);
        const string agentSql = """
            SELECT a.id FROM conversations c
            JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            WHERE c.id=@conversation AND c.owner_user_id=@owner
            FOR KEY SHARE OF a;
            """;
        const string conversationSql = """
            SELECT agent_id FROM conversations
            WHERE id=@conversation AND owner_user_id=@owner
            FOR UPDATE;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid agentId;
        // Match agent deletion's agent→conversation order. This parent key lock
        // also admits the later attachment FK check without waiting behind a
        // deletion that is itself waiting for our conversation lock.
        await using (var command = new NpgsqlCommand(agentSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", owner);
            if (await command.ExecuteScalarAsync(cancellationToken) is not Guid agent) return new(StageStatus.NotFound);
            agentId = agent;
        }
        await using (var command = new NpgsqlCommand(conversationSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", owner);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is not Guid currentAgent) return new(StageStatus.NotFound);
            if (currentAgent != agentId) return new(StageStatus.AgentChanged);
        }
        await using (var command = new NpgsqlCommand("""
            SELECT count(*), COALESCE(sum(byte_length), 0)
            FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND message_id IS NULL AND source_tool_execution_id IS NULL;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) >= AttachmentLimits.MaxFilesPerTurn
                || reader.GetInt64(1) + bytes.LongLength > AttachmentLimits.MaxTurnBytes)
                return new(StageStatus.TurnLimit);
        }

        var id = Guid.NewGuid();
        var hash = SHA256.HashData(bytes);
        var executionRoots = ExecutionRoots;
        var root = executionRoots.Prepare(await executionRoots.ResolveAsync(agentId, conversationId, cancellationToken));
        var relative = Path.Combine(root.ManagedAreaDirectory("inbox"), id.ToString("D"), fileName)
            .Replace(Path.DirectorySeparatorChar, '/');
        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(relative, root.ServerPath, bytes, cancellationToken);
        try
        {
            const string insertSql = """
                INSERT INTO message_attachments
                    (id, owner_user_id, agent_id, conversation_id, original_file_name,
                     kind, media_type, byte_length, sha256, content, workspace_relative_path)
                VALUES (@id, @owner, @agent, @conversation, @name, @kind, @media,
                        @length, @sha256, @content, @path)
                RETURNING id, original_file_name, kind, media_type, byte_length,
                          encode(sha256, 'hex'), workspace_relative_path, created_at;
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
            insert.Parameters.AddWithValue("content", bytes);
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
        catch (AttachmentPublicationUnconfirmedException failure)
        {
            createdFile.Rollback(failure); // Retained by the unconfirmed publication owner.
            throw;
        }
        catch (Exception failure)
        {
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
              AND message_id IS NULL AND source_tool_execution_id IS NULL
            FOR UPDATE;
            """;
        var connection = new NpgsqlConnection(_connectionString);
        NpgsqlTransaction? transaction = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (!await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, owner, cancellationToken))
                return RetireStatus.NotFound;
            ManagedAttachmentRetirement? copy;
            await using (var command = new NpgsqlCommand(sql, connection, transaction))
            {
                command.Parameters.AddWithValue("id", attachmentId);
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("owner", owner);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                copy = await reader.ReadAsync(cancellationToken) ? ManagedAttachmentRetirement.Read(reader) : null;
            }
            if (copy is null)
            {
                // This is deliberate same-ID reconciliation, not replay of an
                // ambiguous database mutation. Retired ownership survives parents.
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                transaction = null;
                await connection.DisposeAsync();
                copy = await ManagedAttachmentRetirements.ReadOwnedAsync(_connectionString, owner, conversationId, attachmentId,
                    cancellationToken);
                if (copy is null) return RetireStatus.NotFound;
            }
            else
            {
                if (confirmMissingCopies) return RetireStatus.ConfirmationNotApplicable;
                await ManagedAttachmentRetirements.RecordAsync(connection, transaction, copy, "user_deleted", cancellationToken);
                await ManagedAttachmentRetirements.CommitAsync(connection, transaction, _connectionString, [copy], cancellationToken);
                await transaction.DisposeAsync();
                transaction = null;
                await connection.DisposeAsync();
            }
            await ManagedAttachmentRetirements.CleanupAsync(_connectionString, ExecutionRoots, copy, explicitReconciliation: true,
                cancellationToken, confirmMissingCopies);
            return RetireStatus.Retired;
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
