using System.Runtime.Versioning;
using Npgsql;

/// <summary>
/// Expires the command and MCP output Harness saves under an execution root's <c>.harness/</c>: long foreground output,
/// background command logs and MCP results (docs/execution.md, docs/mcp.md). Nothing else removes them, not even deleting
/// their conversation. One directory belongs to one call and goes as a whole, <see cref="Retention"/> after the last write
/// in it. Device outputs have their own setting (<see cref="MediaRetentionService"/>).
/// </summary>
internal sealed class SavedOutputRetention(
    IConfiguration configuration, ExecutionRootResolver roots, TimeProvider time, ILogger<SavedOutputRetention> logger)
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private const string JobsDirectory = ".harness/exec-jobs";
    private static readonly string[] OutputDirectories = [".harness/exec-output", McpToolExecutor.OutputDirectory];

    /// <summary>One pass over every account; the number of calls whose output was removed. A root that fails is logged and
    /// tried again in the next pass; one on a share that is offline just waits for it.</summary>
    internal async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) return 0;
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var removed = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
        {
            var (places, live) = await ReadAsync(connectionString, owner, cancellationToken);
            foreach (var (agent, worktree) in places)
            {
                try
                {
                    var root = worktree is { } conversation ? await roots.ResolveAsync(owner, agent, conversation, cancellationToken)
                        : roots.Agent(owner, agent);
                    removed += Sweep(root.ServerPath, live, time.GetUtcNow(), cancellationToken);
                }
                catch (ProjectStorageOfflineException) { }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception,
                        "Expired command output of agent {AgentId} could not be removed; the next storage pass tries again", agent);
                }
            }
        }
        return removed;
    }

    // Every agent workspace and present worktree of the account, and its jobs whose processes may still write: a service can
    // be quiet for longer than the retention.
    private static async Task<(List<(Guid Agent, Guid? Worktree)> Places, HashSet<Guid> Live)> ReadAsync(
        string connectionString, Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, NULL::uuid FROM agents WHERE owner_user_id=@owner
            UNION ALL
            SELECT agent_id, conversation_id FROM project_branches WHERE owner_user_id=@owner AND worktree_state='present';
            SELECT id FROM exec_jobs WHERE owner_user_id=@owner
              AND (status IN ('queued','running') OR (started_at IS NOT NULL AND process_settled_at IS NULL));
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var places = new List<(Guid, Guid?)>();
        while (await reader.ReadAsync(cancellationToken)) places.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
        await reader.NextResultAsync(cancellationToken);
        var live = new HashSet<Guid>();
        while (await reader.ReadAsync(cancellationToken)) live.Add(reader.GetGuid(0));
        return (places, live);
    }

    /// <summary>Removes the expired output of one execution root; the number of calls. No link is followed, and a name that
    /// is not Harness's own stays, as does a conversation's emptied job directory, where a job may be starting.</summary>
    [SupportedOSPlatform("linux")]
    internal static int Sweep(string root, IReadOnlySet<Guid> liveJobs, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var directory in OutputDirectories)
            using (var executions = Open(root, directory)) removed += RemoveExpired(executions, "N", null);
        using var jobs = Open(root, JobsDirectory);
        if (jobs is null) return removed;
        foreach (var conversation in jobs.EnumerateEntryNames().Where(name => Guid.TryParseExact(name, "D", out _)).ToArray())
            using (var logs = OpenDirectory(jobs, conversation)) removed += RemoveExpired(logs, "D", liveJobs);
        return removed;

        int RemoveExpired(WorkspaceFileSystem.DirectoryHandle? parent, string format, IReadOnlySet<Guid>? keep)
        {
            var count = 0;
            foreach (var name in parent?.EnumerateEntryNames().ToArray() ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(name, format, out var id) || keep?.Contains(id) == true) continue;
                using (var output = OpenDirectory(parent!, name))
                    if (output is null || now - LastWrite(output) < Retention) continue;
                parent!.DeleteTree(name);
                count++;
            }
            return count;
        }
    }

    private static WorkspaceFileSystem.DirectoryHandle? Open(string root, string directory)
    {
        using var parent = WorkspaceFileSystem.OpenParentIfExists(root, directory);
        return parent is null ? null : OpenDirectory(parent, Path.GetFileName(directory));
    }

    private static WorkspaceFileSystem.DirectoryHandle? OpenDirectory(WorkspaceFileSystem.DirectoryHandle parent, string name) =>
        parent.Inspect(name).Kind == WorkspaceFileSystem.EntryKind.Directory ? parent.TryOpenExistingDirectory(name) : null;

    // The newest change of the directory or anything directly in it: a log is written long after its directory was made.
    private static DateTimeOffset LastWrite(WorkspaceFileSystem.DirectoryHandle directory) =>
        DateTimeOffset.FromUnixTimeSeconds(directory.EnumerateEntryNames().Append(".").Max(name => directory.Identity(name)?.ModificationSeconds ?? 0));
}
