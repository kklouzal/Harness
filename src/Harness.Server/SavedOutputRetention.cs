using Npgsql;

/// <summary>
/// Expires the command and MCP output Harness saves under an execution root's <c>.harness/</c>: long foreground output,
/// background command logs and MCP results (docs/execution.md, docs/mcp.md). Otherwise they stay as long as their root, in an
/// agent workspace also after their conversation was deleted. One directory belongs to one call and goes as a whole,
/// <see cref="Retention"/> after the last write in it. Device outputs have their own setting (<see cref="MediaRetentionService"/>).
/// </summary>
internal sealed class SavedOutputRetention(
    IConfiguration configuration, ExecutionRootResolver roots, TimeProvider time, ILogger<SavedOutputRetention> logger)
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private const string JobsDirectory = ".harness/exec-jobs";
    private static readonly string[] OutputDirectories = [".harness/exec-output", McpToolExecutor.OutputDirectory];

    /// <summary>One pass over every account; the number of calls whose output was removed. What fails is logged and tried
    /// again in the next pass; a root on a share that is offline just waits for it.</summary>
    internal async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var removed = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
        {
            var (places, kept) = await ReadAsync(connectionString, owner, (time.GetUtcNow() - Retention).UtcDateTime, cancellationToken);
            foreach (var (agent, worktree) in places)
            {
                try
                {
                    var root = worktree is { } conversation ? await roots.ResolveAsync(owner, agent, conversation, cancellationToken)
                        : roots.Agent(owner, agent);
                    var (count, failure) = Sweep(root.ServerPath, kept, time.GetUtcNow(), cancellationToken);
                    removed += count;
                    if (failure is not null && logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure,
                        "Some saved command output of agent {AgentId} could not be checked or removed; the next storage pass tries again", agent);
                }
                catch (ProjectStorageOfflineException) { }
            }
        }
        return removed;
    }

    // Every agent workspace and present worktree of the account, and the jobs whose log stays whatever its age: a service can
    // be quiet for longer than the retention, and its log is wanted when it ends.
    private static async Task<(List<(Guid Agent, Guid? Worktree)> Places, HashSet<Guid> Kept)> ReadAsync(
        string connectionString, Guid owner, DateTime cutoff, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, NULL::uuid FROM agents WHERE owner_user_id=@owner
            UNION ALL
            SELECT agent_id, conversation_id FROM project_branches WHERE owner_user_id=@owner AND worktree_state='present';
            SELECT id FROM exec_jobs WHERE owner_user_id=@owner
              AND (status IN ('queued','running') OR (started_at IS NOT NULL AND process_settled_at IS NULL) OR completed_at > @cutoff);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("cutoff", cutoff);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var places = new List<(Guid, Guid?)>();
        while (await reader.ReadAsync(cancellationToken)) places.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
        await reader.NextResultAsync(cancellationToken);
        var kept = new HashSet<Guid>();
        while (await reader.ReadAsync(cancellationToken)) kept.Add(reader.GetGuid(0));
        return (places, kept);
    }

    /// <summary>Removes the expired output of one execution root: the number of calls, and the first failure. One that fails
    /// (a command can close its directory) does not keep the others. No link is followed, and a name that is not Harness's own
    /// stays, as does a conversation's emptied job directory, where a job may be starting.</summary>
    internal static (int Removed, Exception? Failure) Sweep(string root, IReadOnlySet<Guid> keptJobs, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // In the filesystem's own unit: where that keeps them, a command can set a time past the year 9999, which DateTimeOffset refuses.
        var cutoff = (now - Retention).ToUnixTimeSeconds();
        var (removed, failure) = (0, (Exception?)null);
        foreach (var directory in OutputDirectories)
            Try(() =>
            {
                using var executions = Open(root, directory);
                RemoveExpired(executions, "N", null);
            });
        Try(() =>
        {
            using var jobs = Open(root, JobsDirectory);
            foreach (var (conversation, _) in Entries(jobs, "D"))
                Try(() =>
                {
                    using var logs = OpenDirectory(jobs!, conversation);
                    RemoveExpired(logs, "D", keptJobs);
                });
        });
        return (removed, failure);

        void RemoveExpired(WorkspaceFileSystem.DirectoryHandle? parent, string format, IReadOnlySet<Guid>? keep)
        {
            foreach (var (name, id) in Entries(parent, format))
            {
                if (keep?.Contains(id) == true) continue;
                Try(() =>
                {
                    using (var output = OpenDirectory(parent!, name))
                        if (output is null || LastWrite(output) > cutoff) return;
                    parent!.DeleteTree(name);
                    removed++;
                });
            }
        }

        void Try(Action step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { step(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failure ??= exception; }
        }
    }

    // The entries named exactly as Harness writes an ID: parsing alone also takes upper case and surrounding white space.
    private static (string Name, Guid Id)[] Entries(WorkspaceFileSystem.DirectoryHandle? directory, string format) =>
        [.. (directory?.EnumerateEntryNames() ?? []).Select(name => (Name: name, Id: Guid.TryParseExact(name, format, out var id) ? id : default))
            .Where(entry => entry.Id.ToString(format) == entry.Name)];

    private static WorkspaceFileSystem.DirectoryHandle? Open(string root, string directory)
    {
        using var parent = WorkspaceFileSystem.OpenParentIfExists(root, directory);
        return parent is null ? null : OpenDirectory(parent, Path.GetFileName(directory));
    }

    private static WorkspaceFileSystem.DirectoryHandle? OpenDirectory(WorkspaceFileSystem.DirectoryHandle parent, string name) =>
        parent.Inspect(name).Kind == WorkspaceFileSystem.EntryKind.Directory ? parent.TryOpenExistingDirectory(name) : null;

    // The newest change of the directory or anything directly in it, in Unix seconds: a log is written long after its
    // directory was made.
    private static long LastWrite(WorkspaceFileSystem.DirectoryHandle directory) =>
        directory.EnumerateEntryNames().Append(".").Max(name => directory.Identity(name)?.ModificationSeconds ?? 0);
}
