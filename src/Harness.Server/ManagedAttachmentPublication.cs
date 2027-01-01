using Npgsql;
using NpgsqlTypes;

internal sealed record AttachmentPublicationIdentity(
    Guid Id, Guid OwnerUserId, Guid AgentId, Guid ConversationId,
    string FileName, string Kind, string? MediaType, long ByteLength,
    byte[] Sha256, string WorkspacePath,
    Guid? ToolExecutionId = null, Guid? RunId = null, string? ToolName = null,
    string? ToolResult = null, Guid? ChannelEventId = null, string? NativeAttachmentId = null);

internal sealed class AttachmentPublicationUnconfirmedException(
    AttachmentPublicationIdentity identity, string state, Exception failure, bool publicationConfirmed = false)
    : IOException($"Managed attachment publication {state}; copy '{identity.WorkspacePath}' is retained " +
        $"for attachment {identity.Id:D}. Reconcile that exact attachment before repeating the operation.", failure)
{
    internal Guid AttachmentId { get; } = identity.Id;
    internal string WorkspacePath { get; } = identity.WorkspacePath;
    internal bool PublicationConfirmed { get; } = publicationConfirmed;
}

internal static class ManagedAttachmentPublication
{
    // Every publisher holds its existing conversation, run or source row lock
    // through COMMIT. Reacquiring that SAME natural fence on a fresh connection
    // proves the old transaction finished before interpreting an absent receipt.
    // There is no extra normal-path IO, advisory lock or mutation replay.
    internal static Task CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string connectionString, WorkspaceFileSystem.CreatedFile file,
        AttachmentPublicationIdentity identity, CancellationToken token) =>
        CommitAsync(connection, transaction, connectionString, file, identity, token, transaction.CommitAsync);

    // The overload permits fault injection after a real COMMIT in isolated tests.
    // Production always uses the actual transaction's commit operation above.
    internal static async Task CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string connectionString, WorkspaceFileSystem.CreatedFile file,
        AttachmentPublicationIdentity identity, CancellationToken token,
        Func<CancellationToken, Task> commit)
    {
        if (identity.ToolExecutionId.HasValue != (identity.RunId.HasValue && identity.ToolName is not null && identity.ToolResult is not null)
            || identity.ToolExecutionId is null && (identity.RunId is not null || identity.ToolName is not null || identity.ToolResult is not null)
            || identity.ChannelEventId.HasValue != (identity.NativeAttachmentId is not null)
            || identity.ToolExecutionId is not null && identity.ChannelEventId is not null)
            throw new ArgumentException("Attachment publication requires one complete, unambiguous source proof.", nameof(identity));
        try { await commit(token); }
        catch (Exception commitFailure)
        {
            var failures = new List<Exception> { commitFailure };
            // Observe both retirements even if the first fails. A cancellation
            // or lost acknowledgement alone never authorizes unlinking the copy.
            try { await transaction.DisposeAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            try { await connection.DisposeAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var recoveryOwnerDb = await OwnerDb.BeginAsync(connectionString, identity.OwnerUserId, deadline.Token);
                var recovery = recoveryOwnerDb.Connection;
                var recoveryTransaction = recoveryOwnerDb.Transaction;
                await LockRecoveryFenceAsync(recovery, recoveryTransaction, identity, deadline.Token);
                var proof = await ReadProofAsync(recovery, recoveryTransaction, identity, deadline.Token);
                if (proof == true)
                {
                    file.Commit();
                    if (failures.Count == 1) return; // Exact authoritative acknowledgement recovery.
                    throw new AttachmentPublicationUnconfirmedException(identity,
                        "is confirmed but database resource retirement failed", new AggregateException(failures), publicationConfirmed: true);
                }
                if (proof is null && failures.Count == 1)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(commitFailure).Throw();
                // A conflicting receipt or uncertain retirement must not remove
                // a copy that may still belong to canonical persistent state.
                file.Commit();
                throw new AttachmentPublicationUnconfirmedException(identity,
                    proof is null ? "remains unconfirmed" : "conflicts with its authoritative receipt",
                    failures.Count == 1 ? commitFailure : new AggregateException(failures));
            }
            catch (AttachmentPublicationUnconfirmedException) { throw; }
            catch (Exception recoveryFailure) when (!ReferenceEquals(recoveryFailure, commitFailure))
            {
                file.Commit();
                failures.Add(recoveryFailure);
                throw new AttachmentPublicationUnconfirmedException(identity, "remains unconfirmed",
                    new AggregateException(failures));
            }
            throw;
        }
        file.Commit();
    }

    private static async Task LockRecoveryFenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AttachmentPublicationIdentity identity, CancellationToken token)
    {
        var sql = identity.ToolExecutionId is not null
            ? "SELECT id FROM runs WHERE id=@fence AND owner_user_id=@owner FOR UPDATE"
            : identity.ChannelEventId is not null
                ? "SELECT id FROM channel_inbound_events WHERE id=@fence AND owner_user_id=@owner FOR UPDATE"
                : "SELECT id FROM conversations WHERE id=@fence AND owner_user_id=@owner FOR UPDATE";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("fence", identity.RunId ?? identity.ChannelEventId ?? identity.ConversationId);
        command.Parameters.AddWithValue("owner", identity.OwnerUserId);
        // Absence is meaningful too: a protected parent cannot disappear until
        // the original publisher's row lock has been released.
        _ = await command.ExecuteScalarAsync(token);
    }

    private static async Task<bool?> ReadProofAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AttachmentPublicationIdentity identity, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT a.owner_user_id=@owner AND a.agent_id=@agent AND a.conversation_id=@conversation
                AND a.original_file_name=@name AND a.kind=@kind AND a.media_type IS NOT DISTINCT FROM @media
                AND a.byte_length=@length AND a.sha256=@hash AND octet_length({AttachmentSql.Content})=@length
                AND sha256({AttachmentSql.Content})=@hash AND a.workspace_relative_path=@path
                AND a.source_tool_execution_id IS NOT DISTINCT FROM @tool
                AND a.source_channel_event_id IS NOT DISTINCT FROM @event
                AND a.native_source_attachment_id IS NOT DISTINCT FROM @native
                AND (@tool IS NULL OR EXISTS (
                    SELECT 1 FROM tool_executions t WHERE t.id=@tool AND t.run_id=@run
                        AND t.owner_user_id=@owner AND t.agent_id=@agent AND t.conversation_id=@conversation
                        AND t.provider_tool_name=@tool_name AND t.status='succeeded'
                        AND t.provider_result_content=@result AND t.exit_code=0 AND t.error IS NULL))
            FROM message_attachments a WHERE a.id=@id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", identity.Id);
        command.Parameters.AddWithValue("owner", identity.OwnerUserId);
        command.Parameters.AddWithValue("agent", identity.AgentId);
        command.Parameters.AddWithValue("conversation", identity.ConversationId);
        command.Parameters.AddWithValue("name", identity.FileName);
        command.Parameters.AddWithValue("kind", identity.Kind);
        command.Parameters.Add("media", NpgsqlDbType.Text).Value = (object?)identity.MediaType ?? DBNull.Value;
        command.Parameters.AddWithValue("length", identity.ByteLength);
        command.Parameters.AddWithValue("hash", identity.Sha256);
        command.Parameters.AddWithValue("path", identity.WorkspacePath);
        command.Parameters.Add("tool", NpgsqlDbType.Uuid).Value = (object?)identity.ToolExecutionId ?? DBNull.Value;
        command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)identity.RunId ?? DBNull.Value;
        command.Parameters.Add("event", NpgsqlDbType.Uuid).Value = (object?)identity.ChannelEventId ?? DBNull.Value;
        command.Parameters.Add("native", NpgsqlDbType.Text).Value = (object?)identity.NativeAttachmentId ?? DBNull.Value;
        command.Parameters.Add("tool_name", NpgsqlDbType.Text).Value = (object?)identity.ToolName ?? DBNull.Value;
        command.Parameters.Add("result", NpgsqlDbType.Text).Value = (object?)identity.ToolResult ?? DBNull.Value;
        return await command.ExecuteScalarAsync(token) as bool?;
    }
}
