using System.Security.Cryptography;
using Npgsql;

/// <summary>A file left out of a message, inbound or outbound, by name, size (when known) and the limit
/// that excluded it. The outbound reasons are the bridge's wire values (bridge.mjs SKIPPED_ATTACHMENT_REASONS).</summary>
internal sealed record ChannelSkippedAttachment(string FileName, long? ByteLength, string Reason)
{
    internal const string FileSize = "file_size";
    internal const string TurnSize = "turn_size";
    internal const string FileCount = "file_count";
    internal const string TotalSize = "total_size";
}

/// <summary>The staged files of a message, and the ones left out with why.</summary>
internal sealed record ChannelStagedAttachments(IReadOnlyList<Guid> Ids, IReadOnlyList<ChannelSkippedAttachment> Skipped)
{
    internal static readonly ChannelStagedAttachments None = new(Array.Empty<Guid>(), Array.Empty<ChannelSkippedAttachment>());

    /// <summary>
    /// The note the turn ends with when files were left out (null otherwise), so the model knows
    /// the user sent them: <c>[Not attached: "notes.zip" (30.2 MiB), because it is larger than the per-file limit (…).]</c>.
    /// Derived from the files' names and sizes only, so a retried event projects the same text.
    /// </summary>
    internal string? Note => Skipped.Count == 0 ? null : string.Join("\n", Skipped.Select(item =>
    {
        var size = item.ByteLength is { } bytes
            ? $" ({(bytes / (1024.0 * 1024.0)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} MiB)" : "";
        var because = item.Reason == ChannelSkippedAttachment.FileSize
            ? $"it is larger than the per-file limit ({AttachmentLimits.MediaCeilingBytes / (1024 * 1024)} MiB for an image, video or WAV file, {AttachmentLimits.MaxFileBytes / (1024 * 1024)} MiB for any other file)"
            : $"it would pass the {AttachmentLimits.MaxTurnBytes / (1024 * 1024)} MiB per-message limit";
        // The name is the sender's text: one line, and it cannot close the quotes.
        var name = new string(item.FileName.Select(c => char.IsControl(c) ? ' ' : c == '"' ? '\'' : c).ToArray());
        return $"[Not attached: \"{name}\"{size}, because {because}.]";
    }));
}

internal sealed class ChannelAttachmentIngressService(
    IConfiguration configuration,
    IServiceProvider services,
    ChannelAdapterCatalog adapters,
    MediaMemoryGate? memory = null)
{
    private readonly MediaMemoryGate _memory = memory ?? new();

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    /// <summary>
    /// Downloads and stages the message's files. A file over the per-file limit, or one that would
    /// pass the per-turn total, is skipped by name instead of failing the message
    /// (<see cref="ChannelStagedAttachments.Note"/>).
    /// </summary>
    internal async Task<ChannelStagedAttachments> StageAsync(
        ChannelInboundReceipt receipt,
        Guid conversationId,
        Guid agentId,
        CancellationToken cancellationToken)
    {
        if (receipt.Attachments.Count == 0) return ChannelStagedAttachments.None;
        // Decided before anything is downloaded: the sender is told the limit instead of getting six of the files.
        if (receipt.Attachments.Count > AttachmentLimits.MaxFilesPerTurn)
            throw new ChannelAttachmentLimitException("Channel attachments exceed the per-turn file limit.");
        // An edited message may reuse a native file ID with changed display or
        // media metadata. Remove any conflicting unclaimed copy before the
        // unique native-source key is reused.
        if (!await DiscardExceptAsync(
                ChannelSourceGeneration.FromReceipt(receipt), receipt.Attachments, cancellationToken))
            throw new ChannelAttachmentUnavailableException(
                "The channel source changed before its attachments could be staged.", retryable: true);
        var account = await ReadAccountAsync(receipt, cancellationToken);
        var capability = adapters.ResolveCapability<IChannelInboundAttachmentsCapability>(
            account.Type);
        var result = new List<Guid>(receipt.Attachments.Count);
        var skipped = new List<ChannelSkippedAttachment>();
        long totalBytes = 0;
        foreach (var reference in receipt.Attachments)
        {
            if (await ReadExistingAsync(receipt, reference,
                    cancellationToken) is { } existing)
            {
                if (existing.ConversationId != conversationId)
                    throw new ChannelAttachmentUnavailableException(
                        "The channel route changed while its attachment was being staged.",
                        retryable: false);
                totalBytes = checked(totalBytes + existing.ByteLength);
                if (totalBytes > AttachmentLimits.MaxTurnBytes)
                    throw new ChannelAttachmentLimitException(
                        "Channel attachments exceed the per-turn size limit.");
                result.Add(existing.Id);
                continue;
            }

            // The whole file is in memory from here until it is staged, and the adapter's own copies while it downloads.
            using var lease = await _memory.AcquireAsync(capability.DownloadMemoryWeight(reference), MediaMemoryGate.BackgroundWait, cancellationToken)
                ?? throw new ChannelAttachmentUnavailableException("The server has too much media in memory to fetch this attachment now.", retryable: true);
            ReadOnlyMemory<byte> bytes;
            try { bytes = await DownloadAsync(capability, account, reference, cancellationToken); }
            catch (ChannelAttachmentTooLargeException exception)
            {
                skipped.Add(new(reference.FileName, exception.ByteLength, ChannelSkippedAttachment.FileSize));
                continue;
            }
            if (!AttachmentLimits.FitsFileLimit(bytes.Span))
            {
                skipped.Add(new(reference.FileName, bytes.Length, ChannelSkippedAttachment.FileSize));
                continue;
            }
            if (totalBytes + bytes.Length > AttachmentLimits.MaxTurnBytes)
            {
                skipped.Add(new(reference.FileName, bytes.Length, ChannelSkippedAttachment.TurnSize));
                continue;
            }
            totalBytes += bytes.Length;
            result.Add(await InsertAsync(receipt, reference, conversationId, agentId,
                bytes, cancellationToken));
        }
        return new(result.AsReadOnly(), skipped.AsReadOnly());
    }

    /// <summary>
    /// One file's downloaded bytes, bounded by the media ceiling. The adapter states the length first, so they land
    /// in one buffer of exactly that size, which the memory gate's lease covers; a growing buffer would end at the
    /// next power of two (256 MiB for a 129 MiB file, 384 MiB live at its last grow). They stay in that buffer:
    /// copying them out would hold the file twice.
    /// </summary>
    internal static async Task<ReadOnlyMemory<byte>> DownloadAsync(IChannelInboundAttachmentsCapability capability,
        ChannelAccountContext account, ChannelAttachmentReference reference, CancellationToken cancellationToken)
    {
        MemoryStream? buffer = null;
        AttachmentWriteStream? bounded = null;
        long stated = 0;
        try
        {
            await capability.DownloadAsync(account, reference, length =>
            {
                if (buffer is not null) throw new InvalidOperationException("A channel download opened its destination twice.");
                ArgumentOutOfRangeException.ThrowIfNegative(length);
                if (length > AttachmentLimits.MediaCeilingBytes)
                    throw new ChannelAttachmentTooLargeException("A channel attachment exceeds the per-file size limit.", length);
                stated = length;
                buffer = new MemoryStream(checked((int)length));
                return bounded = new AttachmentWriteStream(buffer, length,
                    static () => new InvalidOperationException("A channel download wrote more than the length it stated."));
            }, cancellationToken);
        }
        finally { bounded?.Dispose(); }
        if (buffer is null || buffer.Length != stated)
            throw new InvalidOperationException("A channel download did not write the length it stated.");
        return buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
    }

    // Files a command turn carries (an MCP prompt's images and audio), staged under the event like its
    // downloaded attachments: identified by position and content hash, so a retried event reuses an
    // identical copy and retires one from an earlier attempt that returned different content, and
    // every failure path that discards the event's attachments discards these too. The per-turn
    // limits apply to the message's attachments and these together.
    internal async Task<IReadOnlyList<Guid>> StageCommandMediaAsync(
        ChannelInboundReceipt receipt,
        Guid conversationId,
        Guid agentId,
        IReadOnlyList<Guid> messageAttachmentIds,
        IReadOnlyList<CommandTurnMedia> media,
        CancellationToken cancellationToken)
    {
        if (messageAttachmentIds.Count + media.Count > AttachmentLimits.MaxFilesPerTurn)
            throw new ChannelAttachmentLimitException("The message and its command's files exceed the per-turn file limit.");
        var references = media.Select((item, index) =>
        {
            var (kind, mediaType) = AttachmentMedia.Classify(item.MediaType, item.FileName);
            return new ChannelAttachmentReference(
                $"harness-command-media:{index + 1}:{Convert.ToHexStringLower(SHA256.HashData(item.Data))[..32]}",
                item.FileName, kind, mediaType, item.Data.LongLength, receipt.Address);
        }).ToArray();
        if (!await DiscardExceptAsync(ChannelSourceGeneration.FromReceipt(receipt),
                [.. receipt.Attachments, .. references], cancellationToken))
            throw new ChannelAttachmentUnavailableException(
                "The channel source changed before the command's files could be staged.", retryable: true);
        var totalBytes = await StagedBytesAsync(receipt.OwnerUserId, messageAttachmentIds, cancellationToken);
        var result = new List<Guid>(messageAttachmentIds);
        for (var index = 0; index < media.Count; index++)
        {
            var bytes = media[index].Data;
            if (!AttachmentLimits.FitsFileLimit(bytes))
                throw new ChannelAttachmentLimitException("A command file exceeds the per-file size limit.");
            totalBytes = checked(totalBytes + bytes.LongLength);
            if (totalBytes > AttachmentLimits.MaxTurnBytes)
                throw new ChannelAttachmentLimitException("The message and its command's files exceed the per-turn size limit.");
            if (await ReadExistingAsync(receipt, references[index], cancellationToken) is { } existing)
            {
                if (existing.ConversationId != conversationId)
                    throw new ChannelAttachmentUnavailableException(
                        "The channel route changed while the command's files were being staged.", retryable: false);
                result.Add(existing.Id);
                continue;
            }
            result.Add(await InsertAsync(receipt, references[index], conversationId, agentId, bytes, cancellationToken));
        }
        return result.AsReadOnly();
    }

    private async Task<long> StagedBytesAsync(Guid owner, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return 0;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT COALESCE(sum(byte_length), 0)::bigint FROM message_attachments WHERE owner_user_id=@owner AND id = ANY(@ids)",
            connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task DiscardAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken) =>
        await DiscardExceptAsync(
            ChannelSourceGeneration.FromReceipt(receipt),
            Array.Empty<ChannelAttachmentReference>(), cancellationToken);

    internal async Task<bool> DiscardExceptAsync(
        ChannelSourceGeneration generation,
        IReadOnlyList<ChannelAttachmentReference> retainedAttachments,
        CancellationToken cancellationToken)
    {
        var selectSql = $"""
            SELECT {ManagedAttachmentRetirements.Columns}, kind, media_type
            FROM message_attachments
            WHERE owner_user_id=@owner AND source_channel_event_id=@event
              AND message_id IS NULL
            ORDER BY created_at, id
            FOR UPDATE;
            """;
        var candidates = new List<ManagedAttachmentRetirement>();
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, generation.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await generation.TryLockAsync(connection, transaction, cancellationToken))
            return false;
        await using (var select = new NpgsqlCommand(selectSql, connection, transaction))
        {
            select.Parameters.AddWithValue("owner", generation.OwnerUserId);
            select.Parameters.AddWithValue("event", generation.EventId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var nativeId = reader.GetString(10);
                var fileName = reader.GetString(5);
                var kind = reader.GetString(11);
                var mediaType = reader.IsDBNull(12) ? null : reader.GetString(12);
                var retained = retainedAttachments.Any(attachment =>
                {
                    var classified = AttachmentMedia.Classify(
                        attachment.MediaType, attachment.FileName);
                    return attachment.NativeId == nativeId
                           && attachment.FileName == fileName
                           && classified.Kind == kind
                           && classified.MediaType == mediaType;
                });
                if (!retained)
                    candidates.Add(ManagedAttachmentRetirement.Read(reader) with { ChannelSourceMutationRevision = generation.Revision });
            }
        }
        if (candidates.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        var executionRoots = services.GetRequiredService<ExecutionRootResolver>();
        foreach (var candidate in candidates)
            await ManagedAttachmentRetirements.RecordAsync(connection, transaction, candidate,
                "channel_discarded", cancellationToken);
        // The processing containment is durable with retirement itself, not
        // only an outer failure diagnostic. Cancellation/crash after COMMIT
        // must not let lease recovery forget this generation's pending copy.
        await using (var pending = new NpgsqlCommand("""
            UPDATE channel_inbound_events SET disposition='attachment_cleanup_pending',updated_at=clock_timestamp()
            WHERE id=@event AND owner_user_id=@owner AND account_id=@account
                AND source_mutation_revision=@revision AND status IN ('received','processing');
            """, connection, transaction))
        {
            pending.Parameters.AddWithValue("event", generation.EventId);
            pending.Parameters.AddWithValue("owner", generation.OwnerUserId);
            pending.Parameters.AddWithValue("account", generation.AccountId);
            pending.Parameters.AddWithValue("revision", generation.Revision);
            await pending.ExecuteNonQueryAsync(cancellationToken);
        }
        await ManagedAttachmentRetirements.CommitAsync(connection, transaction, _connectionString,
            candidates, cancellationToken);
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
        foreach (var candidate in candidates)
            if (!await ManagedAttachmentRetirements.CleanupAsync(_connectionString, executionRoots, candidate,
                    explicitReconciliation: false, cancellationToken))
                throw new AttachmentRetirementCleanupException(candidate, "cleanup_unavailable");
        return true;
    }

    private async Task<ChannelAccountContext> ReadAccountAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT type, configuration::text, state_namespace, connection_generation
            FROM channel_accounts
            WHERE id=@account AND enabled AND retired_at IS NULL
              AND authentication_state IN ('not_required','authenticated');
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new ChannelAttachmentUnavailableException(
                "The channel account became unavailable while downloading an attachment.",
                retryable: false);
        return new(receipt.AccountId, reader.GetGuid(2), reader.GetString(0),
            ChannelConfiguration.Parse(reader.GetString(1)), reader.GetInt64(3));
    }

    private async Task<(Guid Id, long ByteLength, Guid ConversationId)?> ReadExistingAsync(
        ChannelInboundReceipt receipt,
        ChannelAttachmentReference reference,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, byte_length, conversation_id,
                   original_file_name, kind, media_type
            FROM message_attachments
            WHERE owner_user_id=@owner AND source_channel_event_id=@event
              AND native_source_attachment_id=@native_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("native_id", reference.NativeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var classified = AttachmentMedia.Classify(
            reference.MediaType, reference.FileName);
        if (reader.GetString(3) != reference.FileName
            || reader.GetString(4) != classified.Kind
            || (reader.IsDBNull(5) ? null : reader.GetString(5)) != classified.MediaType)
            throw new ChannelAttachmentUnavailableException(
                "A stale edited-message attachment copy could not be retired yet.",
                retryable: true);
        return (reader.GetGuid(0), reader.GetInt64(1), reader.GetGuid(2));
    }

    private async Task<Guid> InsertAsync(
        ChannelInboundReceipt receipt,
        ChannelAttachmentReference reference,
        Guid conversationId,
        Guid agentId,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        var (kind, mediaType) = AttachmentMedia.Classify(
            reference.MediaType, reference.FileName);
        var id = Guid.NewGuid();
        var roots = services.GetRequiredService<ExecutionRootResolver>();
        var root = await roots.ResolveAsync(receipt.OwnerUserId, agentId, conversationId, cancellationToken);
        // The first message of a new coding conversation (forum thread, /new, new binding) arrives
        // while its worktree is still pending: create it first, exactly as before a run, so the
        // attachment has its inbox. A worktree that cannot be created is a reported refusal.
        try { await services.GetRequiredService<CodingRunHooks>().EnsureWorktreeAsync(receipt.OwnerUserId, root, cancellationToken); }
        catch (ProjectStorageOfflineException exception)
        {
            throw new ChannelAttachmentUnavailableException(exception.Message, retryable: true, exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new ChannelAttachmentUnavailableException(exception.Message, retryable: false, exception);
        }
        var relative = Path.Combine(
            root.ManagedAreaDirectory("inbox"), id.ToString("D"), reference.FileName)
            .Replace(Path.DirectorySeparatorChar, '/');
        const string sql = """
            INSERT INTO message_attachments
                (id, owner_user_id, agent_id, conversation_id,
                 original_file_name, kind, media_type, byte_length, sha256,
                 content, workspace_relative_path, source_channel_event_id,
                 native_source_attachment_id)
            VALUES (@id, @owner, @agent, @conversation, @name, @kind, @media,
                    @length, @sha256, @content, @path, @event, @native_id);
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, receipt.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await ChannelSourceGeneration.FromReceipt(receipt)
                .TryLockAsync(connection, transaction, cancellationToken))
            throw new ChannelAttachmentUnavailableException(
                "The channel source changed while its attachment was being downloaded.", retryable: true);
        string workspace;
        try { workspace = roots.Prepare(root).ServerPath; }
        catch (InvalidOperationException exception)
        {
            throw new ChannelAttachmentUnavailableException(exception.Message, retryable: false, exception);
        }
        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(
            relative, workspace, bytes, cancellationToken);
        var hash = SHA256.HashData(bytes.Span);
        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
            command.Parameters.AddWithValue("agent", agentId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("name", reference.FileName);
            command.Parameters.AddWithValue("kind", kind);
            command.Parameters.AddWithValue("media", (object?)mediaType ?? DBNull.Value);
            command.Parameters.AddWithValue("length", (long)bytes.Length);
            command.Parameters.AddWithValue("sha256", hash);
            command.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>>("content", NpgsqlTypes.NpgsqlDbType.Bytea) { TypedValue = bytes });
            command.Parameters.AddWithValue("path", relative);
            command.Parameters.AddWithValue("event", receipt.Id);
            command.Parameters.AddWithValue("native_id", reference.NativeId);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await ManagedAttachmentPublication.CommitAsync(
                connection, transaction, _connectionString, createdFile,
                new(id, receipt.OwnerUserId, agentId, conversationId, reference.FileName,
                    kind, mediaType, bytes.Length, hash, relative,
                    ChannelEventId: receipt.Id, NativeAttachmentId: reference.NativeId),
                cancellationToken);
            return id;
        }
        catch (Exception failure)
        {
            createdFile.Rollback(failure);
            throw;
        }
    }
}
