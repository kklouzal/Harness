using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>The analysed source of a worktree: its HEAD commit and the worktree tree (private index).</summary>
internal sealed record ProjectSourceIdentity(string Commit, string Tree, bool Dirty);

/// <summary>A check's stored state, as the analyzer needs it to decide whether a scoped run can merge.</summary>
internal sealed record StoredCheckState(string Pack, string Check, string Status, string? Tree, string? Coverage, bool Truncated);

/// <summary>The last attempted analysis of a worktree and the newest tree Harness recorded for it.</summary>
internal sealed record ProjectAnalysisState(ProjectSourceIdentity? Attempted, string? PacksKey, bool Complete, long Revision,
    IReadOnlyList<StoredCheckState> Checks, string? LatestCheckpointTree, int LatestCheckpointSequence);

internal sealed record SummaryFile(string Path, int Error, int Warning, int Information, int Hint);

internal sealed record SummaryItem(string Path, int Line, int Column, string Severity, string Message, string? Source, string? Code);

internal sealed record SummaryCheck(string Pack, string Check, string Status, string? Coverage, bool Current, bool Truncated);

/// <summary>
/// The precomputed summary of a worktree's cache, stored with the analysis so a turn's frame and its
/// change detection read one row. <c>Key</c> hashes what the frame reports about the problems (not
/// the identity or time), so an analysis that finds the same problems at a new commit is no change.
/// </summary>
internal sealed record ProjectDiagnosticsSummary(string Commit, string Tree, bool Dirty, DateTime AnalyzedAt,
    LanguageDiagnosticTotals Totals, int Files, IReadOnlyList<SummaryFile> TopFiles, IReadOnlyList<SummaryItem> Samples,
    IReadOnlyList<SummaryCheck> Checks);

/// <summary>
/// The summary a turn's frame renders, with its change key and the freshness inputs: the checkpoint
/// that was newest when the analysis captured the worktree, and the newest one now.
/// </summary>
internal sealed record ProjectSummaryState(ProjectDiagnosticsSummary Summary, string Key, long Revision, int AnalysedCheckpointSequence,
    int LatestCheckpointSequence, string? LatestCheckpointTree)
{
    /// <summary>
    /// Harness recorded a checkpoint after the analysis whose files differ from the analysed tree. A
    /// difference to an older checkpoint is not staleness: the analysis then saw newer, uncheckpointed files.
    /// </summary>
    internal bool FilesChangedSince => LatestCheckpointSequence > AnalysedCheckpointSequence && LatestCheckpointTree != Summary.Tree;
}

internal sealed record ProjectDiagnosticsPageFilter(string? Path, int MaximumSeverity, int Limit, ProjectDiagnosticsCursor? Cursor);

internal sealed record ProjectDiagnosticsCursor(long Revision, string Path, int Line, int Column, long Id)
{
    internal string Encode() => Convert.ToBase64String(Encoding.UTF8.GetBytes(
        string.Join('\n', Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), Line.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Column.ToString(System.Globalization.CultureInfo.InvariantCulture), Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Path)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static ProjectDiagnosticsCursor? Decode(string text)
    {
        if (text.Length is 0 or > 2_048) return null;
        try
        {
            var padded = text.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var parts = LanguagePackText.StrictUtf8.GetString(Convert.FromBase64String(padded)).Split('\n', 5);
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            return parts.Length == 5
                   && long.TryParse(parts[0], System.Globalization.NumberStyles.None, invariant, out var revision)
                   && int.TryParse(parts[1], System.Globalization.NumberStyles.None, invariant, out var line)
                   && int.TryParse(parts[2], System.Globalization.NumberStyles.None, invariant, out var column)
                   && long.TryParse(parts[3], System.Globalization.NumberStyles.None, invariant, out var id)
                   && ProjectDiagnostics.IsRootRelativePath(parts[4])
                ? new(revision, parts[4], line, column, id)
                : null;
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException) { return null; }
    }
}

internal sealed record PagedDiagnostic(long Id, string Pack, string Check, string Path, int Line, int Column, int Severity, string Message,
    string? Source, string? Code);

internal sealed record StoredCheck(string Pack, string Check, string Status, string? Message, DateTime AttemptedAt, long DurationMs,
    string? Commit, string? Tree, DateTime? AnalyzedAt, string? Coverage, int? AnalyzedFiles, bool Truncated, LanguageDiagnosticTotals Totals);

internal sealed record ProjectDiagnosticsPage(ProjectSummaryState Summary, IReadOnlyList<StoredCheck> Checks, IReadOnlyList<PagedDiagnostic> Items,
    ProjectDiagnosticsCursor? Next)
{
    /// <summary>Not current for the files on disk: files changed since the analysis, or a check's results are older than it.</summary>
    internal bool Stale => Summary.FilesChangedSince || Checks.Any(check => !IsCurrent(check));

    /// <summary>The check's results are the analysed tree's; a skipped check without any does not apply to it.</summary>
    internal bool IsCurrent(StoredCheck check) => check.Tree == Summary.Summary.Tree || check is { Tree: null, Status: "skipped" };
}

/// <summary>
/// Persistence of the project-diagnostics cache (ledger §B2). One analysis row per worktree (its
/// conversation's branch record) holds the last attempted source identity and the precomputed
/// summary; check rows hold each pack check's latest status and the identity of the items they
/// store; items are bounded per check. Everything cascades with the branch record and is deleted
/// when the worktree is removed (<see cref="CodingStore.SetWorktreeStateAsync"/>).
/// </summary>
internal sealed class ProjectDiagnosticsStore(string connectionString)
{
    internal const int MaximumTopFiles = 5;
    internal const int MaximumSamples = 5;

    // The summary keeps what the frame shows: paths and sample messages at the frame's widths, labels
    // at the item bound. Worst case (every character escaped as \uXXXX) the files and samples take
    // under 16 KiB; each check adds about 200 bytes, so 64 KiB holds more than 200 checks.
    private const int MaximumSummaryBytes = 65_536;
    private static readonly JsonSerializerOptions SummaryJson = new(JsonSerializerDefaults.Web);

    internal static readonly string SchemaSql = $$"""
        CREATE TABLE IF NOT EXISTS project_diagnostic_analyses (
            conversation_id uuid PRIMARY KEY REFERENCES project_branches(conversation_id) ON DELETE CASCADE,
            commit_sha text NOT NULL CHECK (commit_sha ~ '{{CodingSchema.ShaPattern}}'),
            tree_sha text NOT NULL CHECK (tree_sha ~ '{{CodingSchema.ShaPattern}}'),
            dirty boolean NOT NULL,
            packs_key text NOT NULL CHECK (packs_key ~ '^[0-9a-f]{64}$'),
            complete boolean NOT NULL,
            attempted_at timestamptz NOT NULL,
            duration_ms bigint NOT NULL CHECK (duration_ms >= 0),
            checkpoint_sequence integer NOT NULL CHECK (checkpoint_sequence >= 0),
            summary jsonb NOT NULL CHECK (jsonb_typeof(summary) = 'object' AND octet_length(summary::text) <= {{MaximumSummaryBytes}}),
            summary_key text NOT NULL CHECK (summary_key ~ '^[0-9a-f]{64}$'),
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0)
        );

        CREATE TABLE IF NOT EXISTS project_diagnostic_checks (
            conversation_id uuid NOT NULL REFERENCES project_diagnostic_analyses(conversation_id) ON DELETE CASCADE,
            pack_id text NOT NULL CHECK (pack_id ~ '^[a-z][a-z0-9-]{0,31}$'),
            check_id text NOT NULL CHECK (check_id ~ '^[a-z][a-z0-9_.-]{0,63}$'),
            status text NOT NULL CHECK (status IN ('ok', 'timeout', 'failed', 'unavailable', 'skipped')),
            message text CHECK (message IS NULL OR char_length(message) BETWEEN 1 AND {{CodingSchema.MaximumDiagnosticMessageLength}}),
            attempted_at timestamptz NOT NULL,
            duration_ms bigint NOT NULL CHECK (duration_ms >= 0),
            commit_sha text CHECK (commit_sha IS NULL OR commit_sha ~ '{{CodingSchema.ShaPattern}}'),
            tree_sha text CHECK (tree_sha IS NULL OR tree_sha ~ '{{CodingSchema.ShaPattern}}'),
            analyzed_at timestamptz,
            coverage text CHECK (coverage IS NULL OR coverage IN ('root', 'files', 'open_files')),
            analyzed_files integer CHECK (analyzed_files IS NULL OR analyzed_files >= 0),
            truncated boolean NOT NULL DEFAULT false,
            error_count integer NOT NULL DEFAULT 0 CHECK (error_count >= 0),
            warning_count integer NOT NULL DEFAULT 0 CHECK (warning_count >= 0),
            information_count integer NOT NULL DEFAULT 0 CHECK (information_count >= 0),
            hint_count integer NOT NULL DEFAULT 0 CHECK (hint_count >= 0),
            PRIMARY KEY (conversation_id, pack_id, check_id),
            CHECK ((commit_sha IS NULL) = (tree_sha IS NULL) AND (tree_sha IS NULL) = (analyzed_at IS NULL)
                AND (tree_sha IS NULL) = (coverage IS NULL))
        );

        CREATE TABLE IF NOT EXISTS project_diagnostic_items (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            conversation_id uuid NOT NULL,
            pack_id text NOT NULL,
            check_id text NOT NULL,
            path text NOT NULL CHECK (char_length(path) BETWEEN 1 AND {{ProjectDiagnostics.MaximumPathLength}}),
            line integer NOT NULL CHECK (line >= 0),
            column_number integer NOT NULL CHECK (column_number >= 0),
            severity smallint NOT NULL CHECK (severity BETWEEN 0 AND 3),
            message text NOT NULL CHECK (char_length(message) BETWEEN 1 AND {{ProjectDiagnostics.MaximumMessageLength}}),
            source text CHECK (source IS NULL OR char_length(source) BETWEEN 1 AND {{ProjectDiagnostics.MaximumLabelLength}}),
            code text CHECK (code IS NULL OR char_length(code) BETWEEN 1 AND {{ProjectDiagnostics.MaximumLabelLength}}),
            FOREIGN KEY (conversation_id, pack_id, check_id)
                REFERENCES project_diagnostic_checks(conversation_id, pack_id, check_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS project_diagnostic_items_page_idx
            ON project_diagnostic_items(conversation_id, path, line, column_number, id);
        CREATE INDEX IF NOT EXISTS project_diagnostic_items_check_idx
            ON project_diagnostic_items(conversation_id, pack_id, check_id, path);

        -- The per-turn summary frame of a coding conversation (ProjectDiagnosticsFrames): same anchor
        -- and window as the coding notice; summary_key is the state the conversation last saw.
        CREATE TABLE IF NOT EXISTS project_diagnostic_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            summary_key text NOT NULL CHECK (summary_key ~ '^[0-9a-f]{64}$'),
            content text NOT NULL CHECK (octet_length(content) BETWEEN 1 AND {{ProjectDiagnosticsFrames.MaximumContentBytes}}),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (scope_id, window_key, anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS project_diagnostic_frames_anchor_idx ON project_diagnostic_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS project_diagnostic_frames_run_idx ON project_diagnostic_frames(run_id);
        """;

    /// <summary>Deletes a worktree's cache; part of the worktree-removal statement.</summary>
    internal const string DeleteSql = "DELETE FROM project_diagnostic_analyses WHERE conversation_id = @id";

    internal async Task<ProjectAnalysisState> LoadStateAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT a.commit_sha, a.tree_sha, a.dirty, a.packs_key, a.complete, a.revision, k.tree_sha, coalesce(k.sequence, 0)
            FROM (SELECT 1) one LEFT JOIN project_diagnostic_analyses a ON a.conversation_id = @c
            LEFT JOIN LATERAL (SELECT tree_sha, sequence FROM coding_checkpoints WHERE conversation_id = @c
                               ORDER BY sequence DESC LIMIT 1) k ON true;
            SELECT pack_id, check_id, status, tree_sha, coverage, truncated FROM project_diagnostic_checks
            WHERE conversation_id = @c ORDER BY pack_id, check_id;
            """, connection);
        command.Parameters.AddWithValue("c", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var attempted = reader.IsDBNull(0) ? null : new ProjectSourceIdentity(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2));
        var packsKey = reader.IsDBNull(3) ? null : reader.GetString(3);
        var complete = !reader.IsDBNull(4) && reader.GetBoolean(4);
        var revision = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
        var latest = reader.IsDBNull(6) ? null : reader.GetString(6);
        var sequence = reader.GetInt32(7);
        await reader.NextResultAsync(cancellationToken);
        var checks = new List<StoredCheckState>();
        while (await reader.ReadAsync(cancellationToken))
            checks.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetBoolean(5)));
        return new(attempted, packsKey, complete, revision, checks, latest, sequence);
    }

    /// <summary>The stored summary and the newest recorded worktree tree, in one round trip; null before any analysis.</summary>
    internal async Task<ProjectSummaryState?> LoadSummaryAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        return await LoadSummaryAsync(connection, ownerDb.Transaction, conversationId, cancellationToken);
    }

    private static async Task<ProjectSummaryState?> LoadSummaryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT a.summary::text, a.summary_key, a.revision, a.checkpoint_sequence, coalesce(k.sequence, 0), k.tree_sha
            FROM project_diagnostic_analyses a
            LEFT JOIN LATERAL (SELECT tree_sha, sequence FROM coding_checkpoints WHERE conversation_id = a.conversation_id
                               ORDER BY sequence DESC LIMIT 1) k ON true
            WHERE a.conversation_id = @c;
            """, connection, transaction);
        command.Parameters.AddWithValue("c", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSummary(reader) : null;
    }

    /// <summary>
    /// A turn frame's single read: the stored summary (as <see cref="LoadSummaryAsync(Guid, Guid, CancellationToken)"/>)
    /// and the project's language-pack selection (null: every installed pack), so a worktree without a
    /// summary is queued for its first analysis only when a pack applies. <c>Exists</c> is false
    /// without a branch record.
    /// </summary>
    internal async Task<(bool Exists, ProjectSummaryState? Summary, IReadOnlyList<string>? SelectedPacks)> LoadFrameStateAsync(
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT a.summary::text, a.summary_key, a.revision, a.checkpoint_sequence, coalesce(k.sequence, 0), k.tree_sha,
                   a.conversation_id IS NOT NULL, p.language_packs
            FROM project_branches b JOIN projects p ON p.id = b.project_id
            LEFT JOIN project_diagnostic_analyses a ON a.conversation_id = b.conversation_id
            LEFT JOIN LATERAL (SELECT tree_sha, sequence FROM coding_checkpoints WHERE conversation_id = b.conversation_id
                               ORDER BY sequence DESC LIMIT 1) k ON a.conversation_id IS NOT NULL
            WHERE b.conversation_id = @c;
            """, connection);
        command.Parameters.AddWithValue("c", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (false, null, null);
        return (true, reader.GetBoolean(6) ? ReadSummary(reader) : null, reader.IsDBNull(7) ? null : reader.GetFieldValue<string[]>(7));
    }

    // Columns 0-5: summary, summary_key, revision, checkpoint_sequence, latest checkpoint sequence and tree.
    private static ProjectSummaryState ReadSummary(NpgsqlDataReader reader)
    {
        var summary = JsonSerializer.Deserialize<ProjectDiagnosticsSummary>(reader.GetString(0), SummaryJson)
                      ?? throw new InvalidOperationException("A stored project-diagnostics summary is empty.");
        return new(summary, reader.GetString(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt32(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    internal async Task DeleteAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(DeleteSql, connection);
        command.Parameters.AddWithValue("id", conversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Records one analysis in one transaction: the attempted identity, every check outcome (results
    /// replace or merge into the stored items; failures keep the stored items with their older
    /// identity) and the recomputed summary. <paramref name="reportedAllChecks"/>: a whole-root run
    /// answered, so stored project checks it did not report no longer exist. <paramref name="complete"/>:
    /// every check answered ok or skipped (an explicit request retries an incomplete identity). False
    /// when the worktree is no longer present (nothing is written).
    /// </summary>
    internal async Task<bool> PersistAsync(Guid ownerUserId, Guid conversationId, ProjectSourceIdentity identity, string packsKey,
        IReadOnlyList<string> applicablePacks, bool reportedAllChecks, bool complete, string? previousTree, IReadOnlyList<CheckOutcome> outcomes,
        DateTime attemptedAt, long durationMs, int checkpointSequence, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var guard = new NpgsqlCommand("""
            SELECT 1 FROM project_branches b JOIN coding_conversations cc ON cc.conversation_id = b.conversation_id
            WHERE b.conversation_id = @c AND b.owner_user_id = @owner AND b.worktree_state = 'present' FOR SHARE OF b;
            """, connection, transaction))
        {
            guard.Parameters.AddWithValue("c", conversationId);
            guard.Parameters.AddWithValue("owner", ownerUserId);
            if (await guard.ExecuteScalarAsync(cancellationToken) is null) return false;
        }
        await using (var analysis = new NpgsqlCommand("""
            INSERT INTO project_diagnostic_analyses(conversation_id, commit_sha, tree_sha, dirty, packs_key, complete, attempted_at,
                duration_ms, checkpoint_sequence, summary, summary_key)
            VALUES (@c, @commit, @tree, @dirty, @packs, @complete, @at, @duration, @sequence, '{}'::jsonb, repeat('0', 64))
            ON CONFLICT (conversation_id) DO UPDATE SET commit_sha = EXCLUDED.commit_sha, tree_sha = EXCLUDED.tree_sha,
                dirty = EXCLUDED.dirty, packs_key = EXCLUDED.packs_key, complete = EXCLUDED.complete,
                attempted_at = EXCLUDED.attempted_at, duration_ms = EXCLUDED.duration_ms,
                checkpoint_sequence = EXCLUDED.checkpoint_sequence,
                revision = project_diagnostic_analyses.revision + 1;
            DELETE FROM project_diagnostic_checks WHERE conversation_id = @c AND NOT (pack_id = ANY(@applicable));
            """, connection, transaction))
        {
            analysis.Parameters.AddWithValue("c", conversationId);
            analysis.Parameters.AddWithValue("commit", identity.Commit);
            analysis.Parameters.AddWithValue("tree", identity.Tree);
            analysis.Parameters.AddWithValue("dirty", identity.Dirty);
            analysis.Parameters.AddWithValue("packs", packsKey);
            analysis.Parameters.AddWithValue("complete", complete);
            analysis.Parameters.AddWithValue("at", attemptedAt);
            analysis.Parameters.AddWithValue("duration", durationMs);
            analysis.Parameters.AddWithValue("sequence", checkpointSequence);
            analysis.Parameters.AddWithValue("applicable", applicablePacks.ToArray());
            await analysis.ExecuteNonQueryAsync(cancellationToken);
        }
        if (reportedAllChecks)
        {
            // A whole-root run reports every check that applies; others no longer exist.
            await using var absent = new NpgsqlCommand("""
                DELETE FROM project_diagnostic_checks WHERE conversation_id = @c AND check_id <> @server
                  AND NOT ((pack_id, check_id) IN (SELECT * FROM unnest(@packs::text[], @checks::text[])));
                """, connection, transaction);
            var reported = outcomes.Where(outcome => outcome.Check != ProjectDiagnostics.LanguageServerCheck).ToArray();
            absent.Parameters.AddWithValue("c", conversationId);
            absent.Parameters.AddWithValue("server", ProjectDiagnostics.LanguageServerCheck);
            absent.Parameters.AddWithValue("packs", reported.Select(outcome => outcome.Pack).ToArray());
            absent.Parameters.AddWithValue("checks", reported.Select(outcome => outcome.Check).ToArray());
            await absent.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var outcome in outcomes)
            await PersistCheckAsync(connection, transaction, conversationId, identity, previousTree, outcome, attemptedAt, cancellationToken);
        var summary = await SummarizeAsync(connection, transaction, conversationId, identity, attemptedAt, cancellationToken);
        await using (var update = new NpgsqlCommand("""
            UPDATE project_diagnostic_analyses SET summary = @summary, summary_key = @key WHERE conversation_id = @c;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("c", conversationId);
            update.Parameters.Add(new NpgsqlParameter("summary", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(summary, SummaryJson) });
            update.Parameters.AddWithValue("key", SummaryKey(summary));
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task PersistCheckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId,
        ProjectSourceIdentity identity, string? previousTree, CheckOutcome outcome, DateTime attemptedAt, CancellationToken cancellationToken)
    {
        // The attempt itself: status, message, time and duration. The stored results stay as they are, or go
        // when the check does not apply to the root any more.
        await using (var attempt = new NpgsqlCommand("""
            INSERT INTO project_diagnostic_checks(conversation_id, pack_id, check_id, status, message, attempted_at, duration_ms)
            VALUES (@c, @pack, @check, @status, @message, @at, @duration)
            ON CONFLICT (conversation_id, pack_id, check_id) DO UPDATE SET status = EXCLUDED.status, message = EXCLUDED.message,
                attempted_at = EXCLUDED.attempted_at, duration_ms = EXCLUDED.duration_ms;
            UPDATE project_diagnostic_checks SET commit_sha = @commit, tree_sha = @tree, analyzed_at = @at
            WHERE @advance AND conversation_id = @c AND pack_id = @pack AND check_id = @check AND tree_sha IS NOT NULL;
            DELETE FROM project_diagnostic_items WHERE @clear AND conversation_id = @c AND pack_id = @pack AND check_id = @check;
            UPDATE project_diagnostic_checks SET commit_sha = NULL, tree_sha = NULL, analyzed_at = NULL, coverage = NULL,
                analyzed_files = NULL, truncated = false, error_count = 0, warning_count = 0, information_count = 0, hint_count = 0
            WHERE @clear AND conversation_id = @c AND pack_id = @pack AND check_id = @check;
            """, connection, transaction))
        {
            attempt.Parameters.AddWithValue("c", conversationId);
            attempt.Parameters.AddWithValue("pack", outcome.Pack);
            attempt.Parameters.AddWithValue("check", outcome.Check);
            attempt.Parameters.AddWithValue("status", outcome.Status);
            attempt.Parameters.Add(new NpgsqlParameter("message", NpgsqlDbType.Text) { Value = (object?)outcome.Message ?? DBNull.Value });
            attempt.Parameters.AddWithValue("at", attemptedAt);
            attempt.Parameters.AddWithValue("duration", outcome.DurationMs);
            attempt.Parameters.AddWithValue("commit", identity.Commit);
            attempt.Parameters.AddWithValue("tree", identity.Tree);
            attempt.Parameters.AddWithValue("advance", outcome.AdvanceIdentity && outcome.Results is null);
            attempt.Parameters.AddWithValue("clear", outcome.NotApplicable);
            await attempt.ExecuteNonQueryAsync(cancellationToken);
        }
        if (outcome.Results is not { } results) return;
        var coverage = results.Coverage;
        var totals = results.Totals;
        var truncated = results.Truncated;
        int[]? removed = null;
        var overflow = false;
        if (results.ReplacePaths is { } paths)
        {
            // A scoped result merges only into a complete whole-root result of the previous identity.
            await using var stored = new NpgsqlCommand("""
                SELECT tree_sha, coverage, truncated, error_count, warning_count, information_count, hint_count
                FROM project_diagnostic_checks WHERE conversation_id = @c AND pack_id = @pack AND check_id = @check;
                """, connection, transaction);
            stored.Parameters.AddWithValue("c", conversationId);
            stored.Parameters.AddWithValue("pack", outcome.Pack);
            stored.Parameters.AddWithValue("check", outcome.Check);
            await using var reader = await stored.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var mergeable = !reader.IsDBNull(0) && reader.GetString(0) == previousTree && reader.GetString(1) == ProjectDiagnosticCoverage.Root
                            && !reader.GetBoolean(2);
            var old = mergeable ? new[] { reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6) } : null;
            await reader.DisposeAsync();
            if (old is not null)
            {
                removed = new int[4];
                await using var delete = new NpgsqlCommand("""
                    DELETE FROM project_diagnostic_items WHERE conversation_id = @c AND pack_id = @pack AND check_id = @check
                      AND path = ANY(@paths) RETURNING severity;
                    """, connection, transaction);
                delete.Parameters.AddWithValue("c", conversationId);
                delete.Parameters.AddWithValue("pack", outcome.Pack);
                delete.Parameters.AddWithValue("check", outcome.Check);
                delete.Parameters.AddWithValue("paths", paths.ToArray());
                await using (var deleted = await delete.ExecuteReaderAsync(cancellationToken))
                    while (await deleted.ReadAsync(cancellationToken)) removed[deleted.GetInt16(0)]++;
                coverage = ProjectDiagnosticCoverage.Root;
                totals = new(old[0] - removed[0] + totals.Error, old[1] - removed[1] + totals.Warning,
                    old[2] - removed[2] + totals.Information, old[3] - removed[3] + totals.Hint);
                // The stored result was complete (not truncated), so its totals are its item count.
                overflow = old.Sum() - removed.Sum() + results.Items.Count > ProjectDiagnostics.MaximumItemsPerCheck;
                truncated |= overflow;
            }
        }
        if (removed is null)
        {
            await using var clear = new NpgsqlCommand("""
                DELETE FROM project_diagnostic_items WHERE conversation_id = @c AND pack_id = @pack AND check_id = @check;
                """, connection, transaction);
            clear.Parameters.AddWithValue("c", conversationId);
            clear.Parameters.AddWithValue("pack", outcome.Pack);
            clear.Parameters.AddWithValue("check", outcome.Check);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var record = new NpgsqlCommand("""
            UPDATE project_diagnostic_checks SET commit_sha = @commit, tree_sha = @tree, analyzed_at = @at, coverage = @coverage,
                analyzed_files = @files, truncated = @truncated, error_count = @error, warning_count = @warning,
                information_count = @information, hint_count = @hint
            WHERE conversation_id = @c AND pack_id = @pack AND check_id = @check;
            INSERT INTO project_diagnostic_items(conversation_id, pack_id, check_id, path, line, column_number, severity, message, source, code)
            SELECT @c, @pack, @check, item.* FROM unnest(@paths::text[], @lines::integer[], @columns::integer[], @severities::smallint[],
                @messages::text[], @sources::text[], @codes::text[]) AS item;
            """, connection, transaction))
        {
            record.Parameters.AddWithValue("c", conversationId);
            record.Parameters.AddWithValue("pack", outcome.Pack);
            record.Parameters.AddWithValue("check", outcome.Check);
            record.Parameters.AddWithValue("commit", identity.Commit);
            record.Parameters.AddWithValue("tree", identity.Tree);
            record.Parameters.AddWithValue("at", attemptedAt);
            record.Parameters.AddWithValue("coverage", coverage);
            record.Parameters.Add(new NpgsqlParameter("files", NpgsqlDbType.Integer) { Value = (object?)results.AnalyzedFiles ?? DBNull.Value });
            record.Parameters.AddWithValue("truncated", truncated);
            record.Parameters.AddWithValue("error", totals.Error);
            record.Parameters.AddWithValue("warning", totals.Warning);
            record.Parameters.AddWithValue("information", totals.Information);
            record.Parameters.AddWithValue("hint", totals.Hint);
            record.Parameters.AddWithValue("paths", results.Items.Select(item => item.Path).ToArray());
            record.Parameters.AddWithValue("lines", results.Items.Select(item => item.Line).ToArray());
            record.Parameters.AddWithValue("columns", results.Items.Select(item => item.Column).ToArray());
            record.Parameters.AddWithValue("severities", results.Items.Select(item => (short)item.Severity).ToArray());
            record.Parameters.AddWithValue("messages", results.Items.Select(item => item.Message).ToArray());
            record.Parameters.Add(new NpgsqlParameter("sources", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = results.Items.Select(item => item.Source).ToArray() });
            record.Parameters.Add(new NpgsqlParameter("codes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = results.Items.Select(item => item.Code).ToArray() });
            await record.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!overflow) return;
        // A merge keeps the per-check item bound: the lowest-ranked items go (the order the packs
        // truncate in); the totals still count every finding and the result is marked truncated.
        await using var trim = new NpgsqlCommand("""
            DELETE FROM project_diagnostic_items WHERE id IN (
                SELECT id FROM project_diagnostic_items WHERE conversation_id = @c AND pack_id = @pack AND check_id = @check
                ORDER BY severity, path, line, column_number, id OFFSET @maximum);
            """, connection, transaction);
        trim.Parameters.AddWithValue("c", conversationId);
        trim.Parameters.AddWithValue("pack", outcome.Pack);
        trim.Parameters.AddWithValue("check", outcome.Check);
        trim.Parameters.AddWithValue("maximum", ProjectDiagnostics.MaximumItemsPerCheck);
        await trim.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<ProjectDiagnosticsSummary> SummarizeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, ProjectSourceIdentity identity, DateTime analyzedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT coalesce(sum(error_count), 0)::integer, coalesce(sum(warning_count), 0)::integer,
                   coalesce(sum(information_count), 0)::integer, coalesce(sum(hint_count), 0)::integer
            FROM project_diagnostic_checks WHERE conversation_id = @c;
            SELECT count(DISTINCT path)::integer FROM project_diagnostic_items WHERE conversation_id = @c;
            SELECT path, count(*) FILTER (WHERE severity = 0)::integer, count(*) FILTER (WHERE severity = 1)::integer,
                   count(*) FILTER (WHERE severity = 2)::integer, count(*) FILTER (WHERE severity = 3)::integer
            FROM project_diagnostic_items WHERE conversation_id = @c GROUP BY path
            ORDER BY 2 DESC, 3 DESC, count(*) DESC, path LIMIT {MaximumTopFiles};
            SELECT path, line, column_number, severity, message, source, code FROM project_diagnostic_items WHERE conversation_id = @c
            ORDER BY severity, path, line, column_number, id LIMIT {MaximumSamples};
            SELECT pack_id, check_id, status, coverage, coalesce(tree_sha = @tree, status = 'skipped'), truncated FROM project_diagnostic_checks
            WHERE conversation_id = @c ORDER BY pack_id, check_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("c", conversationId);
        command.Parameters.AddWithValue("tree", identity.Tree);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var totals = new LanguageDiagnosticTotals(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var files = reader.GetInt32(0);
        await reader.NextResultAsync(cancellationToken);
        var top = new List<SummaryFile>();
        while (await reader.ReadAsync(cancellationToken))
            top.Add(new(TextBounds.BoundDiagnostic(reader.GetString(0), ProjectDiagnosticsFrames.MaximumPath), reader.GetInt32(1), reader.GetInt32(2),
                reader.GetInt32(3), reader.GetInt32(4)));
        await reader.NextResultAsync(cancellationToken);
        var samples = new List<SummaryItem>();
        while (await reader.ReadAsync(cancellationToken))
            samples.Add(new(TextBounds.BoundDiagnostic(reader.GetString(0), ProjectDiagnosticsFrames.MaximumPath), reader.GetInt32(1), reader.GetInt32(2),
                ProjectDiagnostics.SeverityNames[reader.GetInt16(3)],
                TextBounds.BoundDiagnostic(reader.GetString(4).ReplaceLineEndings(" "), ProjectDiagnosticsFrames.MaximumSampleMessage),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        await reader.NextResultAsync(cancellationToken);
        var checks = new List<SummaryCheck>();
        while (await reader.ReadAsync(cancellationToken))
            checks.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetBoolean(4), reader.GetBoolean(5)));
        return new(identity.Commit, identity.Tree, identity.Dirty, analyzedAt, totals, files, top, samples, checks);
    }

    /// <summary>
    /// The change key: what the frame says about the problems (totals, top files, samples, which checks
    /// are not current or incomplete), not the analysed identity or time.
    /// </summary>
    internal static string SummaryKey(ProjectDiagnosticsSummary summary)
    {
        var semantic = new
        {
            summary.Totals,
            summary.Files,
            summary.TopFiles,
            summary.Samples,
            checks = summary.Checks.Select(check => new { check.Pack, check.Check, check.Status, check.Coverage, check.Current, check.Truncated })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(semantic, SummaryJson))).ToLowerInvariant();
    }

    /// <summary>A page of the cached problems (path, line, column order) with every check's state.</summary>
    internal async Task<ProjectDiagnosticsPage?> PageAsync(Guid ownerUserId, Guid conversationId, ProjectDiagnosticsPageFilter filter,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (await LoadSummaryAsync(connection, transaction, conversationId, cancellationToken) is not { } summary) return null;
        if (filter.Cursor is { } stale && stale.Revision != summary.Revision)
            throw new ArgumentException("The cached results changed since this cursor was issued; call again without cursor.");
        var checks = new List<StoredCheck>();
        await using (var command = new NpgsqlCommand("""
            SELECT pack_id, check_id, status, message, attempted_at, duration_ms, commit_sha, tree_sha, analyzed_at, coverage, analyzed_files,
                   truncated, error_count, warning_count, information_count, hint_count
            FROM project_diagnostic_checks WHERE conversation_id = @c ORDER BY pack_id, check_id;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("c", conversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                checks.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetDateTime(4), reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetDateTime(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetInt32(10), reader.GetBoolean(11),
                    new(reader.GetInt32(12), reader.GetInt32(13), reader.GetInt32(14), reader.GetInt32(15))));
        }
        var items = new List<PagedDiagnostic>();
        await using (var command = new NpgsqlCommand("""
            SELECT id, pack_id, check_id, path, line, column_number, severity, message, source, code
            FROM project_diagnostic_items
            WHERE conversation_id = @c AND severity <= @severity
              AND (@path::text IS NULL OR path = @path OR starts_with(path, @path || '/'))
              AND (NOT @after OR (path, line, column_number, id) > (@cursor_path, @cursor_line, @cursor_column, @cursor_id))
            ORDER BY path, line, column_number, id LIMIT @limit;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("c", conversationId);
            command.Parameters.AddWithValue("severity", (short)filter.MaximumSeverity);
            command.Parameters.Add(new NpgsqlParameter("path", NpgsqlDbType.Text) { Value = (object?)filter.Path ?? DBNull.Value });
            command.Parameters.AddWithValue("after", filter.Cursor is not null);
            command.Parameters.AddWithValue("cursor_path", filter.Cursor?.Path ?? "");
            command.Parameters.AddWithValue("cursor_line", filter.Cursor?.Line ?? 0);
            command.Parameters.AddWithValue("cursor_column", filter.Cursor?.Column ?? 0);
            command.Parameters.AddWithValue("cursor_id", filter.Cursor?.Id ?? 0L);
            command.Parameters.AddWithValue("limit", filter.Limit + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                items.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                    reader.GetInt32(5), reader.GetInt16(6), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
        await transaction.CommitAsync(cancellationToken);
        ProjectDiagnosticsCursor? next = null;
        if (items.Count > filter.Limit)
        {
            items.RemoveAt(items.Count - 1);
            var last = items[^1];
            next = new(summary.Revision, last.Path, last.Line, last.Column, last.Id);
        }
        return new(summary, checks, items, next);
    }
}
