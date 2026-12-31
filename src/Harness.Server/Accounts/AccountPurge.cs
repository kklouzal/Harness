using Harness.Storage;
using Npgsql;

/// <summary>A purge step that cannot finish yet, with the bounded code an Administrator sees. Nothing further runs until it clears.</summary>
internal sealed class AccountPurgeBlockedException(string code, Exception? inner = null) : Exception(code, inner)
{
    internal string Code { get; } = code;
}

/// <summary>
/// Removes a deleting account's private data, only after <see cref="AccountLifecycle"/> proved its work settled (spec 16.3):
/// never to an Administrator, never to another owner. Each step is idempotent and the row's phase says where to resume:
/// database rows in dependency order (the account row last, in the transaction that moves the phase to its files), then the
/// owner's storage roots, then the redacted tombstone. Row-level security needs no bypass: every statement runs in the
/// owner's transaction as the serving role, and foreign-key cascades reach the rest, including the route tables that role
/// cannot write. Global service configuration has no cascade from an account, so it survives its creator.
/// </summary>
internal sealed class AccountPurge(
    IConfiguration configuration,
    WorkspaceSettings workspaces,
    ExecutionRootResolver roots,
    ConversationDeletionSettlement conversationDeletion,
    CodingService coding,
    IOwnerNativeStateRetirement nativeState,
    ILogger<AccountPurge> logger,
    OwnerRuntimeSettings? runtimeSettings = null,
    IStorageHelper? storageHelper = null)
{
    private const int ConversationsPerTransaction = 25;
    private const int RetirementBatch = 200;
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    internal async Task PurgeDatabaseAsync(Guid owner, CancellationToken cancellationToken)
    {
        await SettleRetirementsAsync(owner, cancellationToken);
        foreach (var agent in await ReadIdsAsync(owner, "SELECT id FROM agents WHERE owner_user_id=@owner ORDER BY id", cancellationToken))
            await DeleteAgentAsync(owner, agent, cancellationToken);
        // Bindings and conversations are gone with their agents, so nothing blocks a project now. Its share is unmounted
        // and left as it is: a repository on the user's own share is the user's data (docs/remote-storage.md).
        foreach (var project in await ReadIdsAsync(owner, "SELECT id FROM projects WHERE owner_user_id=@owner ORDER BY id", cancellationToken))
        {
            try { await coding.DeleteProjectAsync(owner, project, cancellationToken); }
            catch (Exception failure) when (failure is CodingConflictException or ProjectStorageOfflineException or StorageHelperException or RemoteStorageValidationException)
            {
                throw new AccountPurgeBlockedException("project_share_unavailable", failure);
            }
        }
        await DeleteAccountRowAsync(owner, cancellationToken);
    }

    // Exact copies waiting for physical cleanup need their rows and roots to be captured from, so this runs before any of that
    // goes. A copy that cannot be proved stays as an unresolved receipt, which the tombstone reports; its journal row has no
    // cascade from the account. An account's own files then go with its tree whatever their journal says, since the purge's
    // authority covers all of them; what stays is only what the journal alone can settle.
    private async Task SettleRetirementsAsync(Guid owner, CancellationToken cancellationToken)
    {
        var after = Guid.Empty;
        while (true)
        {
            var batch = new List<ManagedAttachmentRetirement>();
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
            await using (var read = new NpgsqlCommand($"""
                SELECT {ManagedAttachmentRetirements.ReceiptColumns} FROM managed_attachment_retirements
                WHERE owner_user_id=@owner AND completed_at IS NULL AND attachment_id>@after
                ORDER BY attachment_id LIMIT @batch
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                read.Parameters.AddWithValue("owner", owner);
                read.Parameters.AddWithValue("after", after);
                read.Parameters.AddWithValue("batch", RetirementBatch);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) batch.Add(ManagedAttachmentRetirement.ReadReceipt(reader));
            }
            if (batch.Count == 0) return;
            foreach (var copy in batch)
            {
                after = copy.Id;
                try { await ManagedAttachmentRetirements.CleanupAsync(_connectionString, roots, copy, explicitReconciliation: true, cancellationToken); }
                catch (AttachmentRetirementCleanupException failure)
                {
                    if (logger.IsEnabled(LogLevel.Information))
                        logger.LogInformation("Attachment retirement {AttachmentId} stays unresolved through account purge ({Code}).", copy.Id, failure.ErrorCode);
                }
                // A journal row cleanup refuses to trust (its identity changed, or it is not a managed copy) is an unresolved
                // receipt like any other (ledger ML6): the tombstone counts it, and it must not hold up the purge for good.
                catch (InvalidOperationException failure)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(failure, "Attachment retirement {AttachmentId} cannot be cleaned up and stays unresolved through account purge.", copy.Id);
                }
            }
        }
    }

    // The same lease a user's agent deletion takes: it joins any run still finishing in this process and excludes new ones.
    private async Task DeleteAgentAsync(Guid owner, Guid agent, CancellationToken cancellationToken)
    {
        var status = await conversationDeletion.ExecuteAgentAsync(owner, agent, async (_, commit, token) =>
        {
            if (!commit) return ConversationDeletionStatus.Confirmed;
            while (await DeleteConversationBatchAsync(owner, agent, token) > 0) { }
            await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token);
            await LockDeletingAccountAsync(ownerDb, owner, token);
            await using var delete = new NpgsqlCommand("DELETE FROM agents WHERE id=@agent AND owner_user_id=@owner", ownerDb.Connection, ownerDb.Transaction);
            delete.Parameters.AddWithValue("agent", agent);
            delete.Parameters.AddWithValue("owner", owner);
            await delete.ExecuteNonQueryAsync(token);
            await ownerDb.CommitAsync(token);
            return ConversationDeletionStatus.Confirmed;
        }, cancellationToken);
        if (status is not (ConversationDeletionStatus.Confirmed or ConversationDeletionStatus.NotFound))
            throw new AccountPurgeBlockedException(status == ConversationDeletionStatus.Active ? "run_still_finishing" : "browser_cleanup_unconfirmed");
    }

    // Bounded transactions, each under the account row, so a shared provider's removal or a channel change never waits for the
    // whole account: they serialize with this one batch at a time. The batch's subagent teams are locked before any row (the
    // account row included: every team writer's insert key-shares it), as every team writer does (SubagentStore.LockTeamsAsync):
    // the retirement sweep still runs for a deleting account's idle members. Returns the batch size (0: none left).
    private async Task<int> DeleteConversationBatchAsync(Guid owner, Guid agent, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var batch = new List<Guid>();
        await using (var select = new NpgsqlCommand(
            "SELECT id FROM conversations WHERE owner_user_id=@owner AND agent_id=@agent ORDER BY id LIMIT @batch",
            ownerDb.Connection, ownerDb.Transaction))
        {
            select.Parameters.AddWithValue("owner", owner);
            select.Parameters.AddWithValue("agent", agent);
            select.Parameters.AddWithValue("batch", ConversationsPerTransaction);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) batch.Add(reader.GetGuid(0));
        }
        if (batch.Count == 0) return 0;
        await SubagentStore.LockTeamsAsync(ownerDb.Connection, ownerDb.Transaction,
            await SubagentStore.TeamsReachedAsync(ownerDb.Connection, ownerDb.Transaction, owner, [.. batch], cancellationToken), cancellationToken);
        await LockDeletingAccountAsync(ownerDb, owner, cancellationToken);
        await using var delete = new NpgsqlCommand("DELETE FROM conversations WHERE owner_user_id=@owner AND id=ANY(@batch)",
            ownerDb.Connection, ownerDb.Transaction);
        delete.CommandTimeout = ConversationBranchSchema.DeleteTimeoutSeconds;
        delete.Parameters.AddWithValue("owner", owner);
        delete.Parameters.AddWithValue("batch", batch.ToArray());
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
        return batch.Count;
    }

    // Everything left that references the account, then the account. These statements name the rows other cascades would
    // reach in an order that could trip a non-cascading reference between them (a provider from its owner's defaults, a device
    // from its calls). The phase moves in this transaction, so a crash either repeats this or goes on to the files.
    private async Task DeleteAccountRowAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        // The account's feedback leaves its topics (harness_redact_deleted_feedback), so, as every topic change, before any row.
        await FeedbackCurationStore.LockTopicsAsync(ownerDb, cancellationToken);
        await LockDeletingAccountAsync(ownerDb, owner, cancellationToken);
        await using (var command = new NpgsqlCommand("""
            DELETE FROM provider_defaults WHERE owner_user_id=@owner;
            DELETE FROM companion_device_calls WHERE owner_user_id=@owner;
            DELETE FROM conversation_node_state WHERE owner_user_id=@owner;
            DELETE FROM exec_jobs WHERE owner_user_id=@owner;
            DELETE FROM cron_jobs WHERE owner_user_id=@owner;
            DELETE FROM channel_connection_maintenance WHERE owner_user_id=@owner;
            DELETE FROM user_execution_runtimes WHERE owner_user_id=@owner AND state='stopped';
            DELETE FROM users WHERE id=@owner AND state='deleting';
            UPDATE account_lifecycle_settlements SET phase='files', updated_at=clock_timestamp() WHERE user_id=@owner AND kind='delete';
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("owner", owner);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
    }

    private static async Task LockDeletingAccountAsync(OwnerTransaction ownerDb, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT state FROM users WHERE id=@owner FOR UPDATE", ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        if (await command.ExecuteScalarAsync(cancellationToken) is not AccountStates.Deleting)
            throw new InvalidOperationException("Only a deleting account's data is purged.");
    }

    private async Task<IReadOnlyList<Guid>> ReadIdsAsync(Guid owner, string sql, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        return ids;
    }

    /// <summary>
    /// Removes the owner's native home, workspace tree and control leaves. The native home goes through the owner's start gate and
    /// refuses until the runtime is proved stopped, which settlement already required. The trees go through descriptors, following
    /// no link. A backing store that is not mounted, or a mount still inside the tree, stops it: an absent tree on the wrong disk
    /// proves nothing, and walking into a share would delete the user's remote data. Quarantined retirement copies live outside
    /// every owner tree, apart from a remote project's, which stay on its share. All of it is safe to repeat.
    /// </summary>
    internal async Task DeleteFilesAsync(Guid owner, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(workspaces.ManagedRootPath, WorkspaceSettings.BackingMarkerName)))
            throw new AccountPurgeBlockedException("storage_unavailable");
        var ownerRoot = workspaces.OwnerRoot(owner);
        if (WorkspaceFileSystem.MountPointsBeneath(ownerRoot, File.ReadLines("/proc/self/mountinfo")).Any())
            throw new AccountPurgeBlockedException("share_still_mounted");
        await nativeState.RetireNativeStateAsync(owner, cancellationToken);
        try
        {
            // What remains is the root-owned skeleton only owner Pods leave, which this server has no authority to remove.
            if (!WorkspaceFileSystem.DeleteOwnTreeAt(ownerRoot))
                await (storageHelper ?? throw new AccountPurgeBlockedException("storage_unavailable")).RetireOwnerAsync(owner, cancellationToken);
            if (runtimeSettings is not null) WorkspaceFileSystem.DeleteTreeAt(Path.Combine(runtimeSettings.ServerControlRoot, owner.ToString("D")));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or StorageHelperException)
        {
            throw new AccountPurgeBlockedException("storage_unavailable", failure);
        }
    }

    /// <summary>The tombstone: identifiers, timestamps and the count of receipts still open, with an audit row in the same commit.</summary>
    internal async Task CompleteAsync(Guid owner, CancellationToken cancellationToken)
    {
        int unresolved;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FROM managed_attachment_retirements WHERE owner_user_id=@owner AND completed_at IS NULL", ownerDb.Connection, ownerDb.Transaction))
        {
            count.Parameters.AddWithValue("owner", owner);
            unresolved = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));
        }
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var complete = new NpgsqlCommand("""
            UPDATE account_lifecycle_settlements
            SET phase='completed', completed_at=clock_timestamp(), retry_at=NULL, blocker=NULL, unresolved_retirements=@unresolved, updated_at=clock_timestamp()
            WHERE user_id=@owner AND kind='delete' AND phase='files'
            """, connection, transaction))
        {
            complete.Parameters.AddWithValue("owner", owner);
            complete.Parameters.AddWithValue("unresolved", unresolved);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1) return;
        }
        await AccountStore.AuditAsync(connection, transaction, null, "account.delete.complete", owner, "account", "applied", new { unresolvedRetirements = unresolved }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
