using System.Text;
using Npgsql;

/// <summary>
/// The coding side of channel replies (docs/channels.md#coding-bindings): a channel-originated run's
/// final reply waits (bounded) until its turn commit was attempted, then carries a compact summary
/// of the turn commit (files, line counts, branch, the open pull request) and, when the binding asks
/// for it, the commit's bounded patch as a <c>.diff</c> file. Only names and counts from git and the
/// commit's own patch leave Harness here; tool output and reasoning never do.
/// </summary>
internal sealed class CodingChannelReplies(GitEngine engine, CodingStore store, ILogger<CodingChannelReplies> logger,
    UpstreamStore? upstream = null) : IChannelTurnChangeSource
{
    internal const int MaximumListedFiles = 10;
    internal const int MaximumPathCharacters = 160;
    internal const int MaximumDiffBytes = 256 * 1024;

    // Bounds a reply's wait for a settlement that never comes (a restart between the run's
    // success and its turn commit); the reply is then sent without a change summary.
    internal const int SettlementWaitSeconds = 120;

    // The summary runs in the outbox's single producer pass: each git read is short-bounded so a
    // slow or stalling share delays every channel's deliveries by seconds, not minutes; a reply
    // whose read timed out states that its list or diff is unavailable.
    internal static readonly TimeSpan GitReadTimeout = TimeSpan.FromSeconds(15);

    public string AwaitingSql(string run) => $"""
        (EXISTS(SELECT 1 FROM project_branches awaiting_branch WHERE awaiting_branch.conversation_id = {run}.conversation_id)
         AND NOT EXISTS(SELECT 1 FROM coding_turn_settlements awaiting_settlement WHERE awaiting_settlement.run_id = {run}.id)
         AND COALESCE({run}.completed_at, {run}.created_at) > clock_timestamp() - interval '{SettlementWaitSeconds} seconds')
        """;

    public async Task<ChannelTurnChanges?> ReadAsync(Guid ownerUserId, Guid runId, bool includeFile,
        CancellationToken cancellationToken)
    {
        TurnCommit? turn = null;
        await using (var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT k.commit_sha, k.files_changed, k.insertions, k.deletions,
                   b.conversation_id, b.project_id, b.agent_id, b.branch_name
            FROM coding_checkpoints k
            JOIN project_branches b ON b.conversation_id = k.conversation_id
            WHERE k.run_id = @run AND k.kind = 'turn' AND b.owner_user_id = @owner
            ORDER BY k.sequence DESC LIMIT 1;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                turn = new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                    reader.GetGuid(4), reader.GetGuid(5), reader.GetGuid(6), reader.GetString(7));
        }
        if (turn is null) return null;

        var root = ExecRootDescriptor.Project(ownerUserId, turn.AgentId, turn.ProjectId);
        var lines = new List<string>
        {
            $"Changed {turn.FilesChanged} {(turn.FilesChanged == 1 ? "file" : "files")}, +{turn.Insertions}/-{turn.Deletions}, on {turn.BranchName} (commit {turn.Commit[..12]})."
        };
        try
        {
            var (paths, complete) = await ChangedPathsAsync(root, turn.Commit, cancellationToken);
            foreach (var path in paths.Take(MaximumListedFiles)) lines.Add("- " + DisplayPath(path));
            var listed = Math.Min(paths.Count, MaximumListedFiles);
            var remaining = complete ? paths.Count - listed : Math.Max(turn.FilesChanged - listed, 1);
            if (remaining > 0) lines.Add($"- … and {remaining} more");
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            lines.Add("(The file list is unavailable: " + Diagnostic(failure) + ")");
            Warn(failure, "list the changed files", runId);
        }
        try
        {
            if (upstream is not null
                && await upstream.GetPullRequestAsync(ownerUserId, turn.ConversationId, cancellationToken)
                    is { State: "open", Number: { } number, HtmlUrl: { } url })
                lines.Add($"Pull request #{number}: {url}");
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The reply goes without the link.
            Warn(failure, "read the pull request", runId);
        }

        ChannelGeneratedFile? file = null;
        if (includeFile)
        {
            try
            {
                file = await DiffFileAsync(root, turn, cancellationToken);
            }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lines.Add("(The diff could not be attached: " + Diagnostic(failure) + ")");
                Warn(failure, "read the turn's patch", runId);
            }
        }
        return new(string.Join('\n', lines), file);
    }

    // Names only (no renames, matching the commit's shortstat count). A listing cut by the runner's
    // output bound keeps its complete entries and reports the rest as a count.
    private async Task<(IReadOnlyList<string> Paths, bool Complete)> ChangedPathsAsync(ExecRootDescriptor root, string commit,
        CancellationToken cancellationToken)
    {
        var result = await engine.RunAsync(root, ["diff-tree", "-r", "-z", "--name-only", "--no-renames", commit + "^", commit],
            token: cancellationToken, timeout: GitReadTimeout);
        if (result.Status != "succeeded")
            throw new GitOperationException($"git diff-tree {result.Status}" + (result.ExitCode is { } code ? $" (exit {code})" : ""));
        var records = Encoding.UTF8.GetString(result.Stdout).Split('\0');
        // The final record is empty after a complete listing, or partial after a cut one.
        return (records[..^1].Where(record => record.Length > 0).ToArray(), !result.StdoutTruncated);
    }

    private async Task<ChannelGeneratedFile?> DiffFileAsync(ExecRootDescriptor root, TurnCommit turn,
        CancellationToken cancellationToken)
    {
        var (patch, truncated) = await engine.CommitPatchAsync(root, turn.Commit, MaximumDiffBytes, cancellationToken, GitReadTimeout);
        if (patch.Length == 0) return null;
        var content = !truncated ? patch : [
            .. patch,
            .. Encoding.UTF8.GetBytes(
                $"\n[Harness: this diff was cut at {MaximumDiffBytes / 1024} KiB; the complete change is commit {turn.Commit} on {turn.BranchName}.]\n")
        ];
        var name = $"{turn.BranchName["harness/".Length..]}-{turn.Commit[..12]}.diff";
        return new(name, "text/x-diff", content);
    }

    // Paths are repository content: control characters cannot forge lines, and long names are cut
    // without splitting a surrogate pair.
    internal static string DisplayPath(string path)
    {
        var builder = new StringBuilder(Math.Min(path.Length, MaximumPathCharacters + 1));
        foreach (var rune in path.EnumerateRunes())
            builder.Append(Rune.IsControl(rune) ? new Rune('?') : rune);
        var text = builder.ToString();
        return TextBounds.Ellipsize(text, MaximumPathCharacters);
    }

    private static string Diagnostic(Exception failure) => TextBounds.BoundDiagnostic(failure.Message.ReplaceLineEndings(" "), 200);

    private void Warn(Exception failure, string operation, Guid runId)
    {
        if (logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning(failure, "Channel reply for run {RunId} could not {Operation}", runId, operation);
    }

    private sealed record TurnCommit(string Commit, int FilesChanged, int Insertions, int Deletions, Guid ConversationId,
        Guid ProjectId, Guid AgentId, string BranchName);
}
