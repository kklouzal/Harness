using System.Security.Cryptography;
using Npgsql;

internal sealed class ChannelAttachmentIngressService(
    IConfiguration configuration,
    IServiceProvider services,
    ChannelAdapterCatalog adapters)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<IReadOnlyList<Guid>> StageAsync(
        ChannelInboundReceipt receipt,
        Guid conversationId,
        Guid agentId,
        CancellationToken cancellationToken)
    {
        if (receipt.Attachments.Count == 0) return Array.Empty<Guid>();
        // An edited message may reuse a native file ID with changed display or
        // media metadata. Remove any conflicting unclaimed copy before the
        // unique native-source key is reused.
        await DiscardExceptAsync(
            receipt.OwnerUserId, receipt.Id, receipt.Attachments, cancellationToken);
        var account = await ReadAccountAsync(receipt, cancellationToken);
        var capability = adapters.ResolveCapability<IChannelInboundAttachmentsCapability>(
            account.Type);
        var result = new List<Guid>(receipt.Attachments.Count);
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

            await using var buffer = new MemoryStream();
            await using (var bounded = new BoundedAttachmentWriteStream(
                             buffer, AttachmentLimits.MaxFileBytes))
                await capability.DownloadAsync(
                    account, reference, bounded, cancellationToken);
            var bytes = buffer.ToArray();
            totalBytes = checked(totalBytes + bytes.LongLength);
            if (totalBytes > AttachmentLimits.MaxTurnBytes)
                throw new ChannelAttachmentLimitException(
                    "Channel attachments exceed the per-turn size limit.");
            result.Add(await InsertAsync(receipt, reference, conversationId, agentId,
                bytes, cancellationToken));
        }
        return result.AsReadOnly();
    }

    internal async Task DiscardAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken) =>
        await DiscardExceptAsync(
            receipt.OwnerUserId, receipt.Id,
            Array.Empty<ChannelAttachmentReference>(), cancellationToken);

    internal async Task DiscardExceptAsync(
        Guid ownerUserId,
        Guid sourceEventId,
        IReadOnlyList<ChannelAttachmentReference> retainedAttachments,
        CancellationToken cancellationToken)
    {
        const string selectSql = """
            SELECT id, agent_id, workspace_relative_path,
                   native_source_attachment_id, original_file_name, kind, media_type
            FROM message_attachments
            WHERE owner_user_id=@owner AND source_channel_event_id=@event
              AND message_id IS NULL
            ORDER BY created_at, id
            FOR UPDATE;
            """;
        var candidates = new List<(Guid Id, Guid AgentId, string RelativePath)>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var select = new NpgsqlCommand(selectSql, connection, transaction))
        {
            select.Parameters.AddWithValue("owner", ownerUserId);
            select.Parameters.AddWithValue("event", sourceEventId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var nativeId = reader.GetString(3);
                var fileName = reader.GetString(4);
                var kind = reader.GetString(5);
                var mediaType = reader.IsDBNull(6) ? null : reader.GetString(6);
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
                    candidates.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }
        }
        if (candidates.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var workspaces = services.GetRequiredService<WorkspaceSettings>();
        foreach (var candidate in candidates)
        {
            // The managed-copy deletion is idempotent. If storage fails after the
            // file disappears but before this row commits, the next cleanup pass
            // observes the missing file as success and completes the row delete.
            if (!AttachmentWorkspace.TryDeleteManagedCopy(
                    workspaces, candidate.Id, candidate.AgentId,
                    candidate.RelativePath)) continue;
            await using var delete = new NpgsqlCommand("""
                DELETE FROM message_attachments
                WHERE id=@id AND owner_user_id=@owner
                  AND source_channel_event_id=@event AND message_id IS NULL;
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", candidate.Id);
            delete.Parameters.AddWithValue("owner", ownerUserId);
            delete.Parameters.AddWithValue("event", sourceEventId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<ChannelAccountContext> ReadAccountAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT type, configuration::text
            FROM channel_accounts
            WHERE id=@account AND owner_user_id=@owner AND enabled
              AND authentication_state IN ('not_required','authenticated');
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new ChannelAttachmentUnavailableException(
                "The channel account became unavailable while downloading an attachment.",
                retryable: false);
        return new(receipt.AccountId, receipt.OwnerUserId, reader.GetString(0),
            ChannelConfiguration.Parse(reader.GetString(1)));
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
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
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
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var (kind, mediaType) = AttachmentMedia.Classify(
            reference.MediaType, reference.FileName);
        var id = Guid.NewGuid();
        var relative = Path.Combine(
            "inbox", id.ToString("D"), reference.FileName)
            .Replace(Path.DirectorySeparatorChar, '/');
        var workspace = services.GetRequiredService<WorkspaceSettings>()
            .EnsureAgentWorkspace(agentId);
        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(
            relative, workspace, bytes, cancellationToken);
        const string sql = """
            INSERT INTO message_attachments
                (id, owner_user_id, agent_id, conversation_id,
                 original_file_name, kind, media_type, byte_length, sha256,
                 content, workspace_relative_path, source_channel_event_id,
                 native_source_attachment_id)
            VALUES (@id, @owner, @agent, @conversation, @name, @kind, @media,
                    @length, @sha256, @content, @path, @event, @native_id);
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("name", reference.FileName);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("media", (object?)mediaType ?? DBNull.Value);
        command.Parameters.AddWithValue("length", bytes.LongLength);
        command.Parameters.AddWithValue("sha256", SHA256.HashData(bytes));
        command.Parameters.AddWithValue("content", bytes);
        command.Parameters.AddWithValue("path", relative);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("native_id", reference.NativeId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        createdFile.Commit();
        return id;
    }

    private sealed class BoundedAttachmentWriteStream(Stream destination, long maximum)
        : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }
        public override void Flush() => destination.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            destination.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            destination.Write(buffer, offset, count);
        }
        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            await destination.WriteAsync(buffer, cancellationToken);
        }
        private void Check(int count)
        {
            if (count < 0 || _length > maximum - count)
                throw new ChannelAttachmentLimitException(
                    "A channel attachment exceeds the per-file size limit.");
            _length += count;
        }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
