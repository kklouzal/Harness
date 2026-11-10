using System.Text.Json;

/// <summary>
/// Agent git tools of coding conversations (GAP-REPORT §4.4), split by mutability:
/// <c>git_inspect</c> reads, <c>git_checkpoint</c> changes history or files, <c>git_sync</c>
/// integrates the base branch and carries conflict state. They are advertised only through the
/// coding overlay of the catalogue; a subagent child receives <c>git_inspect</c> only because the
/// parent conversation owns its branch's history. Every parser admits arguments before effects
/// and returns an actionable error, so the tools opt out of TensorFold decoder enforcement of
/// their string bounds like the other runtime-validated tools.
/// </summary>
internal static class GitTools
{
    internal const string InspectName = "git_inspect";
    internal const string CheckpointName = "git_checkpoint";
    internal const string SyncName = "git_sync";
    internal const int MaxPaths = 50;
    internal const int MaxPathLength = 1024;
    internal const int MaxMessageLength = CodingSchema.MaximumCheckpointLabelLength;
    internal const int DefaultLimit = 20;
    internal const int MaxLimit = 100;
    internal const int DefaultMaxBytes = 32 * 1024;
    internal const int MinMaxBytes = 1024;
    internal const int MaxMaxBytes = 128 * 1024;

    internal static bool IsKnown(string name) => name is InspectName or CheckpointName or SyncName;

    internal sealed record Arguments(
        string Tool,
        string Action,
        string? Against = null,
        Guid? CheckpointId = null,
        string? Commit = null,
        IReadOnlyList<string>? Paths = null,
        bool StatOnly = false,
        int Limit = DefaultLimit,
        int MaxBytes = DefaultMaxBytes,
        string? Message = null,
        string? Strategy = null,
        string? Ref = null,
        string? Source = null)
    {
        /// <summary>Calls that can change files or history; Harness snapshots after their group.</summary>
        internal bool Mutating => Tool != InspectName;
    }

    private static object PathsSchema(string description) => new
    {
        type = "array",
        maxItems = MaxPaths,
        items = new { type = "string", minLength = 1, maxLength = MaxPathLength },
        description
    };

    private static object CheckpointSchema(string description) => new
    {
        type = "string",
        minLength = 36,
        maxLength = 36,
        description
    };

    private const string InspectDescription =
        "Review this coding conversation's git state before committing to a direction or after commands touched the repository: " +
        "status (branch, ahead/behind the base branch, changed files, conflict state), diff (the working tree against the base, " +
        "the last commit or a checkpoint, by path, bounded with a stat summary), history (checkpoints and turn commits with stats) " +
        "or show (one checkpoint or commit). Read-only; also available in Plan mode.";

    internal static readonly HarnessToolDefinition InspectDefinition = new(
        InspectName,
        InspectDescription,
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "status", "diff", "history", "show" }, description = "What to inspect." },
                against = new
                {
                    type = "string",
                    @enum = new[] { "base", "head", "checkpoint" },
                    description = "diff only: base (default; everything this branch changed), head (uncommitted changes since the last commit) or checkpoint (needs checkpoint_id)."
                },
                checkpoint_id = CheckpointSchema("diff with against=checkpoint, or show: a checkpoint ID from history."),
                commit = new { type = "string", minLength = 7, maxLength = 40, description = "show only: a commit hash (7-40 hex digits) instead of checkpoint_id." },
                paths = PathsSchema("diff only: limit to these workspace-relative paths."),
                stat_only = new { type = "boolean", description = "diff/show: only the stat summary, no patch." },
                limit = new { type = "integer", minimum = 1, maximum = MaxLimit, description = "history only: newest checkpoints to list; default 20." },
                max_bytes = new { type = "integer", minimum = MinMaxBytes, maximum = MaxMaxBytes, description = "diff/show: patch text bound in bytes; default 32768." }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // An agent that delegates (docs/design/subagents.md#isolated-worktree-members): diff ref names an isolated subagent
    // (its work not yet merged here). Fixed per conversation, like the plain definition.
    internal static readonly HarnessToolDefinition DelegatorInspectDefinition = new(
        InspectName,
        InspectDescription,
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "status", "diff", "history", "show" }, description = "What to inspect." },
                against = new
                {
                    type = "string",
                    @enum = new[] { "base", "head", "checkpoint" },
                    description = "diff only: base (default; everything this branch changed), head (uncommitted changes since the last commit) or checkpoint (needs checkpoint_id)."
                },
                checkpoint_id = CheckpointSchema("diff with against=checkpoint, or show: a checkpoint ID from history."),
                commit = new { type = "string", minLength = 7, maxLength = 40, description = "show only: a commit hash (7-40 hex digits) instead of checkpoint_id." },
                paths = PathsSchema("diff only: limit to these workspace-relative paths."),
                stat_only = new { type = "boolean", description = "diff/show: only the stat summary, no patch." },
                limit = new { type = "integer", minimum = 1, maximum = MaxLimit, description = "history only: newest checkpoints to list; default 20." },
                max_bytes = new { type = "integer", minimum = MinMaxBytes, maximum = MaxMaxBytes, description = "diff/show: patch text bound in bytes; default 32768." },
                // Named by the subagent tool's description (an isolated subagent's handle): no property description, every
                // token here is paid on every call of every coding agent that can delegate (implementation-r4.md).
                @ref = new { type = "string" }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition CheckpointDefinition = new(
        CheckpointName,
        "Mark a milestone or undo file changes in this coding conversation: save commits the current work to the branch with " +
        "message (beyond the automatic turn commits); restore with paths puts just those files back to checkpoint_id (or the last " +
        "commit when omitted); restore without paths rolls every file this conversation changed after checkpoint_id back to it. " +
        "Harness records a safety point first, so the user can redo a restore. Not available in Plan mode.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "save", "restore" }, description = "save a milestone or restore files." },
                message = new { type = "string", minLength = 1, maxLength = MaxMessageLength, description = "save only: the milestone's one-line summary." },
                checkpoint_id = CheckpointSchema("restore: the checkpoint to restore from (git_inspect history lists them)."),
                paths = PathsSchema("restore only: workspace-relative paths to restore; omit to roll back every changed file.")
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    private const string SyncDescription =
        "Bring the current base branch into this conversation's branch when it is behind or a pull request conflicts: start " +
        "(rebase by default, or strategy merge) reports any conflicts; after editing the conflicted files to remove every " +
        "conflict marker, continue; abort returns to the state before start. Start needs no uncommitted changes (save a " +
        "milestone with git_checkpoint first). Not available in Plan mode.";

    internal static readonly HarnessToolDefinition SyncDefinition = new(
        SyncName,
        SyncDescription,
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "start", "continue", "abort" }, description = "Drive the sync." },
                strategy = new { type = "string", @enum = new[] { "rebase", "merge" }, description = "start only: rebase (default) or merge." }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // An agent that delegates: start with source squash-merges an isolated subagent's branch into this one.
    internal static readonly HarnessToolDefinition DelegatorSyncDefinition = new(
        SyncName,
        SyncDescription,
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "start", "continue", "abort" }, description = "Drive the sync." },
                strategy = new { type = "string", @enum = new[] { "rebase", "merge" }, description = "start only: rebase (default) or merge." },
                source = new { type = "string" }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly IReadOnlyList<HarnessToolDefinition> Definitions = [InspectDefinition, CheckpointDefinition, SyncDefinition];

    // A coding conversation that can delegate (it has the subagent tool): the same tools with ref and source.
    internal static readonly IReadOnlyList<HarnessToolDefinition> DelegatorDefinitions =
        [DelegatorInspectDefinition, CheckpointDefinition, DelegatorSyncDefinition];

    internal static readonly IReadOnlyList<HarnessToolDefinition> ChildDefinitions = [InspectDefinition];

    internal static bool TryParseArguments(string name, string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 4
            });
        }
        catch (JsonException)
        {
            error = $"{name} arguments must be valid JSON.";
            return false;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"{name} arguments must be a JSON object.";
                return false;
            }
            var allowed = name switch
            {
                InspectName => new[] { "action", "against", "checkpoint_id", "commit", "paths", "stat_only", "limit", "max_bytes", "ref" },
                CheckpointName => ["action", "message", "checkpoint_id", "paths"],
                SyncName => ["action", "strategy", "source"],
                _ => throw new ArgumentException("Unknown git tool.", nameof(name))
            };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                {
                    error = $"{name} arguments contain unsupported property '{TextBounds.BoundDiagnostic(property.Name, 100)}'; accepted: {string.Join(", ", allowed)}.";
                    return false;
                }
                if (!seen.Add(property.Name))
                {
                    error = $"{name} arguments contain duplicate property '{TextBounds.BoundDiagnostic(property.Name, 100)}'.";
                    return false;
                }
            }
            var actions = name switch
            {
                InspectName => new[] { "status", "diff", "history", "show" },
                CheckpointName => ["save", "restore"],
                _ => ["start", "continue", "abort"]
            };
            if (!root.TryGetProperty("action", out var actionValue) || actionValue.ValueKind != JsonValueKind.String
                || actionValue.GetString() is not { } action || !actions.Contains(action, StringComparer.Ordinal))
            {
                error = $"{name} action must be one of: {string.Join(", ", actions)}.";
                return false;
            }
            string? Only(params string[] fields)
            {
                var stray = seen.Where(field => field != "action" && !fields.Contains(field, StringComparer.Ordinal)).ToArray();
                return stray.Length == 0 ? null
                    : $"{name} action {action} does not accept {string.Join(", ", stray)}; remove {(stray.Length == 1 ? "it" : "them")}.";
            }
            if (!TryCheckpoint(root, out var checkpointId, out error, name)) return false;
            if (!TryPaths(root, out var paths, out error, name)) return false;
            switch (name)
            {
                case InspectName:
                    error = action switch
                    {
                        "status" => Only(),
                        "diff" => Only("against", "checkpoint_id", "paths", "stat_only", "max_bytes", "ref"),
                        "history" => Only("limit"),
                        _ => Only("checkpoint_id", "commit", "stat_only", "max_bytes")
                    };
                    if (error is not null) return false;
                    string? against = null;
                    if (root.TryGetProperty("against", out var againstValue))
                    {
                        against = againstValue.ValueKind == JsonValueKind.String ? againstValue.GetString() : null;
                        if (against is not ("base" or "head" or "checkpoint"))
                        {
                            error = $"{name} against must be base, head or checkpoint.";
                            return false;
                        }
                    }
                    if (!TryReference(root, "ref", out var reference, out error, name)) return false;
                    if (reference is not null && (against is not null || checkpointId.HasValue))
                    {
                        error = $"{name} diff with ref compares that subagent's work with what was already merged here; remove against and checkpoint_id.";
                        return false;
                    }
                    if (action == "diff" && (against == "checkpoint") != checkpointId.HasValue)
                    {
                        error = checkpointId.HasValue
                            ? $"{name} diff with checkpoint_id needs against=checkpoint."
                            : $"{name} diff against=checkpoint needs checkpoint_id (git_inspect history lists checkpoints).";
                        return false;
                    }
                    string? commit = null;
                    if (root.TryGetProperty("commit", out var commitValue))
                    {
                        commit = commitValue.ValueKind == JsonValueKind.String ? commitValue.GetString() : null;
                        if (commit is null || commit.Length is < 7 or > 40 || !commit.All(char.IsAsciiHexDigit))
                        {
                            error = $"{name} commit must be 7 to 40 hexadecimal digits.";
                            return false;
                        }
                        commit = commit.ToLowerInvariant();
                    }
                    if (action == "show" && checkpointId.HasValue == (commit is not null))
                    {
                        error = $"{name} show needs exactly one of checkpoint_id or commit.";
                        return false;
                    }
                    var statOnly = false;
                    if (root.TryGetProperty("stat_only", out var statValue))
                    {
                        if (statValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            error = $"{name} stat_only must be true or false.";
                            return false;
                        }
                        statOnly = statValue.GetBoolean();
                    }
                    if (!TryInteger(root, "limit", 1, MaxLimit, DefaultLimit, out var limit, out error, name)) return false;
                    if (!TryInteger(root, "max_bytes", MinMaxBytes, MaxMaxBytes, DefaultMaxBytes, out var maxBytes, out error, name)) return false;
                    arguments = new(name, action, action == "diff" && reference is null ? against ?? "base" : null, checkpointId, commit, paths,
                        statOnly, limit, maxBytes, Ref: reference);
                    return true;
                case CheckpointName:
                    error = action == "save" ? Only("message") : Only("checkpoint_id", "paths");
                    if (error is not null) return false;
                    string? message = null;
                    if (action == "save")
                    {
                        message = root.TryGetProperty("message", out var messageValue) && messageValue.ValueKind == JsonValueKind.String
                            ? messageValue.GetString()?.Trim() : null;
                        if (string.IsNullOrEmpty(message) || message.Length > MaxMessageLength || !TextBounds.IsPersistable(message)
                            || message.Any(char.IsControl))
                        {
                            error = $"{name} save needs message: one line of 1 to {MaxMessageLength} characters.";
                            return false;
                        }
                    }
                    else if (paths is null && checkpointId is null)
                    {
                        error = $"{name} restore needs checkpoint_id (to roll back every changed file) or paths (to restore files from the last commit).";
                        return false;
                    }
                    arguments = new(name, action, CheckpointId: checkpointId, Paths: paths, Message: message);
                    return true;
                default:
                    error = action == "start" ? Only("strategy", "source") : Only();
                    if (error is not null) return false;
                    string? strategy = null;
                    if (root.TryGetProperty("strategy", out var strategyValue))
                    {
                        strategy = strategyValue.ValueKind == JsonValueKind.String ? strategyValue.GetString() : null;
                        if (strategy is not ("rebase" or "merge"))
                        {
                            error = $"{name} strategy must be rebase or merge.";
                            return false;
                        }
                    }
                    if (!TryReference(root, "source", out var source, out error, name)) return false;
                    arguments = new(name, action, Strategy: action == "start" ? strategy ?? "rebase" : null, Source: source);
                    return true;
            }
        }
    }

    // A subagent handle (lowercased; a leading @ is dropped), or parent for an isolated subagent's own source branch.
    private static bool TryReference(JsonElement root, string property, out string? reference, out string? error, string name)
    {
        reference = null;
        error = null;
        if (!root.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null) return true;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().TrimStart('@').ToLowerInvariant() : null;
        if (text is null || !(SubagentTools.IsHandle(text) || text == SubagentTools.ParentAddress))
        {
            error = $"{name} {property} must be a subagent handle (from subagent create or status){(property == "source" ? ", or parent" : "")}.";
            return false;
        }
        reference = text;
        return true;
    }

    private static bool TryCheckpoint(JsonElement root, out Guid? checkpointId, out string? error, string name)
    {
        checkpointId = null;
        error = null;
        if (!root.TryGetProperty("checkpoint_id", out var value)) return true;
        if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "D", out var parsed))
        {
            error = $"{name} checkpoint_id must be a checkpoint ID (a UUID) from git_inspect history.";
            return false;
        }
        checkpointId = parsed;
        return true;
    }

    private static bool TryPaths(JsonElement root, out IReadOnlyList<string>? paths, out string? error, string name)
    {
        paths = null;
        error = null;
        if (!root.TryGetProperty("paths", out var value)) return true;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > MaxPaths)
        {
            error = $"{name} paths must be an array of 1 to {MaxPaths} workspace-relative paths.";
            return false;
        }
        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            var path = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPathLength || !TextBounds.IsPersistable(path)
                || path.Any(char.IsControl))
            {
                error = $"{name} paths must be nonempty strings of at most {MaxPathLength} characters.";
                return false;
            }
            list.Add(path);
        }
        paths = list;
        return true;
    }

    private static bool TryInteger(JsonElement root, string property, int minimum, int maximum, int fallback, out int value,
        out string? error, string name)
    {
        value = fallback;
        error = null;
        if (!root.TryGetProperty(property, out var element)) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out value) || value < minimum || value > maximum)
        {
            error = $"{name} {property} must be an integer from {minimum} to {maximum}.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// A model-supplied path as a root-relative git path: an absolute path inside the conversation's
    /// own root is accepted (as by the file tools), anything escaping the root is refused.
    /// </summary>
    internal static string? RelativePath(string path, string root)
    {
        var relative = WorkspacePathNormalization.Normalize(path, root, out _).Replace('\\', '/');
        if (Path.IsPathFullyQualified(relative)) return null;
        var resolved = new List<string>();
        foreach (var segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (resolved.Count == 0) return null;
                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }
            resolved.Add(segment);
        }
        return resolved.Count == 0 ? "." : string.Join('/', resolved);
    }
}
