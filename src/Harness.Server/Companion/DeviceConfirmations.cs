using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>One finding as a confirmation card and the API show it: kind, why, what it touches and the folders it can add.</summary>
/// <param name="Kind"><c>delete_outside_folders</c>, <c>catastrophic</c> or <c>protected_path</c>.</param>
internal sealed record DeviceConfirmationFinding(string Kind, string Reason, IReadOnlyList<string> Targets, IReadOnlyList<string> FolderChoices)
{
    internal const int MaxFindings = 8;
    internal const int MaxTargets = 4;
    internal const int MaxTargetLength = 300;
    internal const int MaxReasonLength = 300;
    internal const int MaxChoices = 8;

    /// <summary>
    /// The characters a finding's choices may take together. With the reason and targets, a finding is then at most 2,524
    /// characters of at most 3 UTF-8 bytes (control characters are shown as U+FFFD), so eight fit the column's 65,536 bytes.
    /// </summary>
    internal const int MaxChoicesLength = DeviceApprovedFolders.MaxPathLength;

    internal static string KindName(DeviceActionKind kind) => kind switch
    {
        DeviceActionKind.DeleteOutsideFolders => "delete_outside_folders",
        DeviceActionKind.Catastrophic => "catastrophic",
        DeviceActionKind.ProtectedPath => "protected_path",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// What a card stores and shows, bounded: at most eight findings, four targets each (shortened for display) and eight
    /// folder choices. A choice is a path the owner may add, so one too long to store is left out rather than shortened.
    /// A decision with more findings keeps the first seven and ends with one that says how many more there are, of the
    /// most serious kind among them, with no target or folder: so the card never offers a scope that would cover them.
    /// </summary>
    internal static IReadOnlyList<DeviceConfirmationFinding> From(DeviceActionDecision decision)
    {
        if (decision.Count <= MaxFindings) return [.. decision.Findings.Select(Stored)];
        var listed = decision.Findings.Take(MaxFindings - 1).Select(Stored).ToList();
        var more = decision.Count - listed.Count;
        var kind = decision.Findings.Skip(listed.Count).Select(finding => finding.Kind).OrderBy(Severity).First();
        listed.Add(new(KindName(kind),
            $"And {more} more {(more == 1 ? "action" : "actions")} that need approval, not listed here; read the whole command before approving it.",
            [], []));
        return listed;
    }

    private static DeviceConfirmationFinding Stored(DeviceActionFinding finding) => new(KindName(finding.Kind),
        Shown(finding.Reason, MaxReasonLength), [.. finding.Targets.Take(MaxTargets).Select(target => Shown(target, MaxTargetLength))],
        finding.Kind == DeviceActionKind.DeleteOutsideFolders ? StoredChoices(finding.FolderChoices) : []);

    // Text for the card: bounded, and with control characters (a terminal line's editing keys) shown as U+FFFD.
    private static string Shown(string text, int maximum) =>
        TextBounds.Ellipsize(string.Concat(TextBounds.Repair(text).Select(character => char.IsControl(character) ? '\uFFFD' : character)), maximum);

    /// <summary>
    /// The choices a card keeps: always the deepest, which a grant for this conversation takes, so the grant is never a wider
    /// folder than the target's own; with it the shallowest others that fit <see cref="MaxChoices"/> and
    /// <see cref="MaxChoicesLength"/>. None when the deepest cannot be stored.
    /// </summary>
    private static IReadOnlyList<string> StoredChoices(IReadOnlyList<string> choices)
    {
        if (choices.Count == 0 || !Storable(choices[^1])) return [];
        var kept = new List<string>();
        var length = choices[^1].Length;
        foreach (var choice in choices.Take(choices.Count - 1))
        {
            if (kept.Count == MaxChoices - 1) break;
            if (!Storable(choice) || length + choice.Length > MaxChoicesLength) continue;
            kept.Add(choice);
            length += choice.Length;
        }
        return [.. kept, choices[^1]];

        static bool Storable(string choice) => choice.Length <= DeviceApprovedFolders.MaxPathLength && TextBounds.IsPersistable(choice);
    }

    // The card's headline order: catastrophic, then protected path, then delete outside the folders.
    private static int Severity(DeviceActionKind kind) => kind switch
    {
        DeviceActionKind.Catastrophic => 0,
        DeviceActionKind.ProtectedPath => 1,
        _ => 2
    };

    /// <summary>
    /// The scopes a card offers: once and decline always; this conversation when every finding can be granted a folder
    /// (the deepest it offers); and adding a folder when there is one to add. Neither for a card any finding makes once-only.
    /// </summary>
    internal static (bool Conversation, IReadOnlyList<string> Folders) Scopes(IReadOnlyList<DeviceConfirmationFinding> findings, bool onceOnly) =>
        onceOnly ? (false, []) : (findings.All(finding => finding.FolderChoices.Count > 0),
            [.. findings.SelectMany(finding => finding.FolderChoices).Distinct(StringComparer.Ordinal)]);

    // The grant of an answer for this conversation: each finding's deepest choice, the folder that holds its targets.
    internal static string[] ConversationGrant(IReadOnlyList<DeviceConfirmationFinding> findings) =>
        [.. findings.Select(finding => finding.FolderChoices[^1]).Distinct(StringComparer.Ordinal)];
}

/// <summary>A refused confirmation answer or folder change, with the HTTP status and, for 400, the field at fault.</summary>
internal sealed class DeviceConfirmationException(string code, string message, int httpStatus, string? field = null) : Exception(message)
{
    internal string Code { get; } = code;
    internal int HttpStatus { get; } = httpStatus;
    internal string? Field { get; } = field;

    internal static DeviceConfirmationException Invalid(string field, string message) => new("invalid_request", message, StatusCodes.Status400BadRequest, field);
    internal static DeviceConfirmationException NotFound(string message) => new("not_found", message, StatusCodes.Status404NotFound);
    internal static DeviceConfirmationException Conflict(string code, string message) => new(code, message, StatusCodes.Status409Conflict);
}

/// <summary>Presents new device confirmations on another surface (channels); answers go to <see cref="DeviceConfirmationService.AnswerAsync"/>.</summary>
internal interface IDeviceConfirmationObserver
{
    Task CreatedAsync(DeviceConfirmationService.Created request, CancellationToken token);

    /// <summary>A confirmation stopped being pending. Best effort and after the row changed, as for MCP requests for input.</summary>
    Task ResolvedAsync(DeviceConfirmationService.Resolved request, CancellationToken token);
}

/// <summary>
/// A device's approved folders (docs/design/device-protections.md): deletes inside them run without asking. The owner edits
/// them in Devices; a confirmation's "add folder" adds one; the defaults are written once, when the device first reports its
/// home and OS. Paths follow the device's OS: Windows is case-insensitive and takes either separator. Every change takes the
/// device row's lock and advances <c>approved_folders_revision</c>, which is 0 until the list is first written, so an edit
/// made from a stale read is refused instead of losing a folder added meanwhile.
/// </summary>
internal static class DeviceApprovedFolders
{
    internal const int MaxFolders = 64;
    internal const int MaxPathLength = 1024;

    internal sealed record Folder(string Path, string CreatedBy, DateTime CreatedAt);

    /// <summary>A device's folders with what decides them: its reported OS and home, the defaults those give, and the list's revision.</summary>
    internal sealed record DeviceFolders(Guid DeviceId, string? Os, string? Home, IReadOnlyList<Folder> Folders, IReadOnlyList<string> Defaults,
        long Revision);

    // The OS as the policy reads it (DevicePathModel), so the stored list and the classification agree on it.
    internal static bool IsWindows(string? os) => DevicePathModel.For(os).IsWindows;

    /// <summary>
    /// The folder as stored, or null with the reason: an absolute path for the device's OS (a drive or UNC path on Windows,
    /// either separator), with no empty, <c>.</c> or <c>..</c> part, and one the policy lets be approved: never a root, the
    /// home folder or one above it, a system folder or anything in it, or a protected location
    /// (<see cref="DeviceActionPolicy.IsApprovableFolder"/>).
    /// </summary>
    internal static string? Normalize(string os, string? home, string? path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPathLength || !TextBounds.IsPersistable(path) || path.Any(char.IsControl))
        {
            error = $"A folder must be a path of at most {MaxPathLength} characters.";
            return null;
        }
        string normalized;
        string[] parts;
        if (IsWindows(os))
        {
            var text = path.Replace('/', '\\');
            var unc = text.StartsWith(@"\\", StringComparison.Ordinal);
            if (!unc && !(text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\'))
            {
                error = @"A folder must be an absolute Windows path, such as D:\Projects or \\server\share\folder.";
                return null;
            }
            normalized = text.TrimEnd('\\');
            parts = unc ? normalized[2..].Split('\\') : normalized.Split('\\');
            // A drive (D:) or a share (\\server\share) is a root.
            if (parts.Length <= (unc ? 2 : 1))
            {
                error = "A drive or share root cannot be an approved folder.";
                return null;
            }
        }
        else
        {
            if (!path.StartsWith('/'))
            {
                error = "A folder must be an absolute path, such as /home/me/Projects.";
                return null;
            }
            normalized = path.TrimEnd('/');
            parts = normalized.Length == 0 ? [] : normalized[1..].Split('/');
            if (parts.Length == 0)
            {
                error = "The root folder cannot be an approved folder.";
                return null;
            }
        }
        if (parts.Any(part => part is "" or "." or ".."))
        {
            error = "A folder must not contain empty, . or .. parts.";
            return null;
        }
        if (!DeviceActionPolicy.IsApprovableFolder(os, home ?? "", normalized))
        {
            error = "This folder cannot be approved: it is the home folder or one above it, a system folder or inside one, or a protected location.";
            return null;
        }
        return normalized;
    }

    internal static bool Same(string? os, string first, string second) =>
        IsWindows(os) ? string.Equals(first.Replace('/', '\\'), second.Replace('/', '\\'), DevicePathModel.Windows.Comparison)
            : string.Equals(first, second, DevicePathModel.For(os).Comparison);

    /// <summary>The device's folders, or null when the owner has no such device.</summary>
    internal static async Task<DeviceFolders?> ReadAsync(string connectionString, Guid owner, Guid device, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, token);
        return await ReadAsync(scope.Connection, owner, device, token);
    }

    private static async Task<DeviceFolders?> ReadAsync(NpgsqlConnection connection, Guid owner, Guid device, CancellationToken token)
    {
        string? os, home;
        long revision;
        await using (var read = new NpgsqlCommand("""
            SELECT platform, capability_summary->>'home', approved_folders_revision FROM companion_devices
            WHERE id=@device AND owner_user_id=@owner AND state <> 'pending'
            """, connection))
        {
            read.Parameters.AddWithValue("device", device);
            read.Parameters.AddWithValue("owner", owner);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            os = reader.IsDBNull(0) ? null : reader.GetString(0);
            home = reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1);
            revision = reader.GetInt64(2);
        }
        var folders = new List<Folder>();
        await using (var list = new NpgsqlCommand("""
            SELECT path, created_by, created_at FROM device_approved_folders
            WHERE device_id=@device AND owner_user_id=@owner ORDER BY path
            """, connection))
        {
            list.Parameters.AddWithValue("device", device);
            list.Parameters.AddWithValue("owner", owner);
            await using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) folders.Add(new(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2)));
        }
        return new(device, os, home, folders, os is null || home is null ? [] : DeviceActionPolicy.DefaultApprovedFolders(os, home), revision);
    }

    /// <summary>
    /// Replaces the owner's list for an active device that has reported its OS, when it is still at
    /// <paramref name="expectedRevision"/>. A folder already listed keeps how and when it was added. Null when the owner has
    /// no such device; refused when it has not reported its OS yet or the list changed since it was read.
    /// </summary>
    internal static async Task<DeviceFolders?> ReplaceAsync(string connectionString, Guid owner, Guid device, long expectedRevision,
        IReadOnlyList<string?> paths, CancellationToken token)
    {
        if (paths.Count > MaxFolders)
            throw DeviceConfirmationException.Invalid("folders", $"A device has at most {MaxFolders} approved folders.");
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, token);
        var connection = transaction.Connection;
        if (await LockAsync(connection, owner, device, token) is not var (os, home, revision)) return null;
        if (os is null)
            throw DeviceConfirmationException.Conflict("device_os_unknown",
                "This device has not reported its operating system yet. Connect it once, then edit its approved folders.");
        if (revision != expectedRevision)
            throw DeviceConfirmationException.Conflict("revision_conflict",
                "The approved folders changed since they were read (a confirmation may have added one). Reload them and try again.");
        var folders = new List<string>();
        for (var index = 0; index < paths.Count; index++)
        {
            var folder = Normalize(os, home, paths[index], out var error)
                ?? throw DeviceConfirmationException.Invalid($"folders[{index}]", error!);
            if (folders.Any(existing => Same(os, existing, folder)))
                throw DeviceConfirmationException.Invalid($"folders[{index}]", "This folder is listed twice.");
            folders.Add(folder);
        }
        await using (var replace = new NpgsqlCommand("""
            DELETE FROM device_approved_folders WHERE device_id=@device AND owner_user_id=@owner AND NOT (path = ANY(@paths));
            INSERT INTO device_approved_folders (device_id, owner_user_id, path, created_by)
            SELECT @device, @owner, folder, 'user' FROM unnest(@paths) folder
            ON CONFLICT (device_id, path) DO NOTHING;
            """, connection))
        {
            replace.Parameters.AddWithValue("device", device);
            replace.Parameters.AddWithValue("owner", owner);
            replace.Parameters.AddWithValue("paths", folders.ToArray());
            await replace.ExecuteNonQueryAsync(token);
        }
        await AdvanceAsync(connection, owner, device, token);
        var result = await ReadAsync(connection, owner, device, token);
        await transaction.CommitAsync(token);
        return result;
    }

    // Locks the active device's row, so changes to its folders are serialized, and reads what they depend on: its reported OS
    // and home and the list's revision. Null when the owner has no such active device.
    private static async Task<(string? Os, string? Home, long Revision)?> LockAsync(NpgsqlConnection connection, Guid owner, Guid device,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT platform, capability_summary->>'home', approved_folders_revision FROM companion_devices
            WHERE id=@device AND owner_user_id=@owner AND state='active'
            FOR UPDATE
            """, connection);
        command.Parameters.AddWithValue("device", device);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return (reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1), reader.GetInt64(2));
    }

    private static async Task AdvanceAsync(NpgsqlConnection connection, Guid owner, Guid device, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE companion_devices SET approved_folders_revision=approved_folders_revision + 1 WHERE id=@device AND owner_user_id=@owner
            """, connection);
        command.Parameters.AddWithValue("device", device);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// Adds one folder a confirmation offered, in the caller's transaction: false when the device already has
    /// <see cref="MaxFolders"/> other folders. A folder already listed (in any case on Windows) is not added twice. The caller
    /// has checked that the policy lets it be approved.
    /// </summary>
    internal static async Task<bool> AddAsync(NpgsqlConnection connection, Guid owner, Guid device, string folder, CancellationToken token)
    {
        if (await LockAsync(connection, owner, device, token) is not var (os, _, _))
            throw DeviceConfirmationException.Conflict("device_removed", "This device was removed, so no folder can be added to it.");
        var existing = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT path FROM device_approved_folders WHERE device_id=@device AND owner_user_id=@owner", connection))
        {
            list.Parameters.AddWithValue("device", device);
            list.Parameters.AddWithValue("owner", owner);
            await using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) existing.Add(reader.GetString(0));
        }
        if (existing.Any(path => Same(os, path, folder))) return true;
        if (existing.Count >= MaxFolders) return false;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO device_approved_folders (device_id, owner_user_id, path, created_by) VALUES (@device, @owner, @path, 'confirmation')
            """, connection))
        {
            insert.Parameters.AddWithValue("device", device);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("path", folder);
            await insert.ExecuteNonQueryAsync(token);
        }
        await AdvanceAsync(connection, owner, device, token);
        return true;
    }

    /// <summary>
    /// Writes the default folders in the caller's transaction (the device's hello) when its list was never written
    /// (revision 0) and it has none: <c>&lt;home&gt;/Harness</c> and the OS temp folders. The owner can remove them; they are
    /// not written again.
    /// </summary>
    internal static async Task SeedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid device, string os, string home,
        CancellationToken token)
    {
        if (string.IsNullOrEmpty(os) || string.IsNullOrEmpty(home)) return;
        var defaults = DeviceActionPolicy.DefaultApprovedFolders(os, home)
            .Where(folder => folder.Length is >= 2 and <= MaxPathLength && TextBounds.IsPersistable(folder)).Take(MaxFolders).ToArray();
        await using var command = new NpgsqlCommand("""
            WITH device AS (
                UPDATE companion_devices SET approved_folders_revision=1
                WHERE id=@device AND owner_user_id=@owner AND state='active' AND approved_folders_revision=0
                  AND NOT EXISTS (SELECT 1 FROM device_approved_folders WHERE device_id=@device AND owner_user_id=@owner)
                RETURNING id
            )
            INSERT INTO device_approved_folders (device_id, owner_user_id, path, created_by)
            SELECT device.id, @owner, folder, 'default' FROM device CROSS JOIN unnest(@folders) folder
            ON CONFLICT (device_id, path) DO NOTHING
            """, connection, transaction);
        command.Parameters.AddWithValue("device", device);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("folders", defaults);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// The folders a call on <paramref name="device"/> treats as approved: the device's own and this conversation's grants
    /// (answers "for this conversation"), which cover deletes in them exactly as an approved folder does. For a subagent's call
    /// <paramref name="conversation"/> is its main agent's, where the owner answers.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ForCallAsync(string connectionString, Guid owner, Guid conversation, Guid device,
        CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT path FROM device_approved_folders WHERE device_id=@device AND owner_user_id=@owner
            UNION
            SELECT unnest(granted_folders) FROM device_action_confirmations
            WHERE conversation_id=@conversation AND device_id=@device AND owner_user_id=@owner AND status='approved_conversation'
            """, scope.Connection);
        command.Parameters.AddWithValue("device", device);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        var folders = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) folders.Add(reader.GetString(0));
        return folders;
    }

    /// <summary>The approved folders of several devices, for the node notice.</summary>
    internal static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> ForDevicesAsync(NpgsqlConnection connection, Guid owner,
        IReadOnlyList<Guid> devices, CancellationToken token)
    {
        var result = new Dictionary<Guid, IReadOnlyList<string>>();
        if (devices.Count == 0) return result;
        await using var command = new NpgsqlCommand("""
            SELECT device_id, path FROM device_approved_folders WHERE device_id = ANY(@devices) AND owner_user_id=@owner ORDER BY device_id, path
            """, connection);
        command.Parameters.AddWithValue("devices", devices.ToArray());
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var device = reader.GetGuid(0);
            if (!result.TryGetValue(device, out var list)) result[device] = list = new List<string>();
            ((List<string>)list).Add(reader.GetString(1));
        }
        return result;
    }
}

/// <summary>
/// Confirmations of device calls (docs/design/device-protections.md): a call whose <see cref="DeviceActionPolicy"/> decision
/// needs the owner becomes a pending <c>device_action_confirmations</c> row tied to its conversation, run, tool execution and
/// device, shown as a card in the transcript (the conversation snapshot lists pending rows) and answered through
/// <see cref="AnswerAsync"/>: once, for this conversation, by adding a folder, or declined. The wait is bounded
/// (<c>Companion:ConfirmationTimeoutSeconds</c>, default 300) and then declined by itself. A subagent's call is asked in the
/// conversation of the main agent it works for, where the owner is, and an answer for this conversation counts for that agent and
/// all its subagents; runs nobody attends (cron runs and their subagents) are refused at once. A pending confirmation lives in this process: after a restart its row is closed. It is a
/// guardrail against accidents, not a sandbox.
/// </summary>
internal sealed class DeviceConfirmationService(IConfiguration configuration, AssistantDeltaBroadcaster broadcaster,
    IEnumerable<IDeviceConfirmationObserver> observers, ILogger<DeviceConfirmationService> logger,
    UserNotificationBroadcaster? attention = null) : IHostedService
{
    internal const string TimeoutSetting = "Companion:ConfirmationTimeoutSeconds";
    internal const int DefaultTimeoutSeconds = 300;
    internal const int MaxTimeoutSeconds = 900;
    internal const int MaxPendingPerConversation = 8;
    internal const int MaxSummaryLength = 2000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, Waiter> waiters = new();

    internal string ConnectionString { get; } = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    /// <summary>How long a confirmation waits for the owner (tests shorten it).</summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(configuration.GetValue<int?>(TimeoutSetting) is { } seconds
        ? seconds is >= 30 and <= MaxTimeoutSeconds ? seconds
            : throw new InvalidOperationException($"Configuration '{TimeoutSetting}' must be an integer from 30 to {MaxTimeoutSeconds} seconds.")
        : DefaultTimeoutSeconds);

    /// <summary>The device call a confirmation belongs to, with the conversation and run that make it.</summary>
    internal sealed record CallContext(Guid OwnerUserId, Guid ConversationId, Guid RunId, Guid ToolExecutionId, Guid DeviceId, string Node,
        string ToolName);

    /// <summary>
    /// A pending confirmation as created, for observers that present it elsewhere. <paramref name="AskedAt"/>: the conversation
    /// it is asked in and that conversation's run, which are the call's own unless a subagent makes it.
    /// </summary>
    internal sealed record Created(Guid Id, CallContext Context, string Summary, IReadOnlyList<DeviceConfirmationFinding> Findings, bool OnceOnly,
        DateTimeOffset ExpiresAt, (Guid Conversation, Guid Run) AskedAt);

    /// <summary>A confirmation that is no longer pending, with its final status and the conversation it was asked in.</summary>
    internal sealed record Resolved(Guid Id, Guid OwnerUserId, Guid ConversationId, string Status);

    /// <summary>Records an answer's other effects in the transaction that settles it, as <see cref="McpElicitationService.AnswerRecorder"/>.</summary>
    internal delegate Task<bool> AnswerRecorder(NpgsqlConnection connection, NpgsqlTransaction transaction, string status, CancellationToken token);

    /// <summary>
    /// How a confirmation ended for the call: <c>approved_once</c>, <c>approved_conversation</c> or <c>approved_folder</c> run
    /// it; <c>declined</c>, <c>expired</c>, <c>cancelled</c> (Harness stopping), <c>unattended</c> and <c>limit</c> do not.
    /// </summary>
    internal sealed record Outcome(string Status)
    {
        internal bool Approved => Status.StartsWith("approved_", StringComparison.Ordinal);
    }

    private sealed class Waiter(Guid owner)
    {
        internal Guid OwnerUserId { get; } = owner;
        internal TaskCompletionSource<string> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Asks the owner and waits for the answer. Cancelling <paramref name="token"/> (the run ended) closes the confirmation as
    /// cancelled and throws.
    /// </summary>
    internal async Task<Outcome> RequestAsync(CallContext context, string summary, DeviceActionDecision decision, CancellationToken token)
    {
        var findings = DeviceConfirmationFinding.From(decision);
        var onceOnly = decision.OnceOnly;
        var text = TextBounds.Ellipsize(TextBounds.Repair(summary.Trim() is { Length: > 0 } trimmed ? trimmed : context.ToolName), MaxSummaryLength);
        var id = Guid.NewGuid();
        var waiter = new Waiter(context.OwnerUserId);
        (Guid Conversation, Guid Run) asked;
        // The connection is held only to record the confirmation, not while it waits for the owner.
        await using (var ownerDb = await OwnerDb.BeginAsync(ConnectionString, context.OwnerUserId, token))
        {
            var connection = ownerDb.Connection;
            if (await RunAttendance.AskedAtAsync(connection, context.RunId, context.ConversationId, token) is not { } attended) return new("unattended");
            asked = attended;
            // Inserts of one conversation are serialized, so the limit holds under concurrent calls; a confirmation past its
            // expiry no longer counts (closing it is best effort).
            await using (var fence = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended('device-confirmation:' || @conversation::text, 0))", connection))
            {
                fence.Parameters.AddWithValue("conversation", asked.Conversation);
                await fence.ExecuteNonQueryAsync(token);
            }
            await using var insert = new NpgsqlCommand("""
                INSERT INTO device_action_confirmations (id, owner_user_id, conversation_id, run_conversation_id, run_id, tool_execution_id,
                    device_id, node, tool_name, summary, findings, once_only, expires_at)
                SELECT @id, @owner, @conversation, @run_conversation, @run, @execution, @device, @node, @tool, @summary, @findings, @once_only,
                    clock_timestamp() + @timeout
                WHERE (SELECT count(*) FROM device_action_confirmations WHERE conversation_id=@conversation AND status='pending'
                    AND expires_at > clock_timestamp()) < @limit
                """, connection);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", context.OwnerUserId);
            insert.Parameters.AddWithValue("conversation", asked.Conversation);
            insert.Parameters.AddWithValue("run_conversation", context.ConversationId);
            insert.Parameters.AddWithValue("run", context.RunId);
            insert.Parameters.AddWithValue("execution", context.ToolExecutionId);
            insert.Parameters.AddWithValue("device", context.DeviceId);
            insert.Parameters.AddWithValue("node", TextBounds.Ellipsize(context.Node, 300));
            insert.Parameters.AddWithValue("tool", context.ToolName);
            insert.Parameters.AddWithValue("summary", text);
            insert.Parameters.Add("findings", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(findings, Json);
            insert.Parameters.AddWithValue("once_only", onceOnly);
            insert.Parameters.AddWithValue("timeout", Timeout);
            insert.Parameters.AddWithValue("limit", MaxPendingPerConversation);
            if (await insert.ExecuteNonQueryAsync(token) == 0) return new("limit");
            // The owner's attention, as ask_user's question gets it (docs/notifications.md): a needs_input notification for
            // the waiting call, with no run, so it never takes the place of the run's own notification. The attention
            // worker publishes it and pushes it while the confirmation is pending.
            await using (var notify = new NpgsqlCommand("""
                INSERT INTO user_notification_events (owner_user_id, conversation_id, question_execution_id, kind, device_confirmation_id)
                VALUES (@owner, @conversation, @execution, 'needs_input', @id)
                """, connection))
            {
                notify.Parameters.AddWithValue("owner", context.OwnerUserId);
                notify.Parameters.AddWithValue("conversation", asked.Conversation);
                notify.Parameters.AddWithValue("execution", context.ToolExecutionId);
                notify.Parameters.AddWithValue("id", id);
                await notify.ExecuteNonQueryAsync(token);
            }
            // Waiting before the row is visible, so an answer that comes at once finds its call.
            waiters[id] = waiter;
            try { await ownerDb.CommitAsync(token); }
            catch
            {
                waiters.TryRemove(id, out _);
                throw;
            }
        }
        ShowChanged();
        var created = new Created(id, context, text, findings, onceOnly, DateTimeOffset.UtcNow + Timeout, asked);
        try
        {
            foreach (var observer in observers)
            {
                // Other surfaces are best effort: the web card is the durable one.
                try { await observer.CreatedAsync(created, token); }
                catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning("Presenting device confirmation {ConfirmationId} failed ({ErrorType})", id, exception.GetType().Name);
                }
            }
            return new(await waiter.Answer.Task.WaitAsync(Timeout, token));
        }
        catch (TimeoutException)
        {
            // The row decides: an answer committed just before the timer fired is the one that counts.
            if (!await CloseAsync(context.OwnerUserId, asked.Conversation, id, "expired", $"Not answered within {Timeout.TotalMinutes:0.#} minutes."))
                try { return new(await waiter.Answer.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)); }
                catch (TimeoutException) { }
            return new("expired");
        }
        catch (OperationCanceledException)
        {
            await CloseAsync(context.OwnerUserId, asked.Conversation, id, "cancelled", "The run ended before an answer.");
            throw;
        }
        finally
        {
            waiters.TryRemove(id, out _);
            ShowChanged();
        }

        // A subagent's card is in its own transcript too, at the call.
        void ShowChanged()
        {
            broadcaster.NotifyDurableStateChanged(context.OwnerUserId, asked.Conversation);
            if (asked.Conversation != context.ConversationId) broadcaster.NotifyDurableStateChanged(context.OwnerUserId, context.ConversationId);
        }
    }

    // Best effort and bounded: a row left pending expires on its own and the snapshot hides it. True when this closed it.
    private async Task<bool> CloseAsync(Guid owner, Guid conversationId, Guid id, string status, string resolution)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString, owner, timeout.Token);
            await using var command = new NpgsqlCommand("""
                UPDATE device_action_confirmations SET status=@status, resolution=@resolution, resolved_at=clock_timestamp()
                WHERE id=@id AND status='pending'
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("resolution", resolution);
            if (await command.ExecuteNonQueryAsync(timeout.Token) == 0) return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Closing device confirmation {ConfirmationId} failed ({ErrorType})", id, exception.GetType().Name);
            return false;
        }
        await NotifyResolvedAsync(new(id, owner, conversationId, status));
        return true;
    }

    private async Task NotifyResolvedAsync(Resolved resolved)
    {
        attention?.NotifyAttentionChanged(resolved.OwnerUserId);
        foreach (var observer in observers)
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await observer.ResolvedAsync(resolved, timeout.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Reporting the resolution of device confirmation {ConfirmationId} failed ({ErrorType})", resolved.Id,
                        exception.GetType().Name);
            }
    }

    // A lost acknowledgement can be checked after the waiter and the pending card are gone.
    internal async Task<string> ReadStatusAsync(Guid owner, Guid conversationId, Guid id, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT status FROM device_action_confirmations
            WHERE id=@id AND owner_user_id=@owner AND @conversation IN (conversation_id, run_conversation_id)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (string?)await command.ExecuteScalarAsync(token)
            ?? throw DeviceConfirmationException.NotFound("The confirmation was not found.");
    }

    /// <summary>The status a decision records.</summary>
    internal static string StatusOf(string decision) => decision switch
    {
        "once" => "approved_once",
        "conversation" => "approved_conversation",
        "folder" => "approved_folder",
        _ => "declined"
    };

    /// <summary>
    /// The owner's answer: <c>once</c>, <c>conversation</c>, <c>folder</c> (with one of the offered <paramref name="folder"/>s,
    /// added to the device's approved folders) or <c>decline</c>, from <paramref name="surface"/> (<c>web</c> or <c>channel</c>).
    /// <paramref name="record"/> writes its own effects in the same transaction; null when it did not apply (nothing was
    /// answered). Returns the resulting status.
    /// </summary>
    internal async Task<string?> AnswerAsync(Guid owner, Guid conversationId, Guid id, string? decision, string? folder, string surface,
        AnswerRecorder? record, CancellationToken token)
    {
        if (decision is not ("once" or "conversation" or "folder" or "decline"))
            throw DeviceConfirmationException.Invalid("decision", "decision must be once, conversation, folder or decline.");
        if (decision != "folder" && folder is not null)
            throw DeviceConfirmationException.Invalid("folder", "folder is sent only with the folder decision.");
        await using var ownerDb = await OwnerDb.BeginAsync(ConnectionString, owner, token);
        var connection = ownerDb.Connection;
        Guid device;
        bool onceOnly;
        IReadOnlyList<DeviceConfirmationFinding> findings;
        string? os, home;
        Guid asked;
        await using (var read = new NpgsqlCommand("""
            SELECT c.device_id, c.once_only, c.findings::text, c.status, c.expires_at > clock_timestamp(), d.platform, d.capability_summary->>'home',
                c.conversation_id
            FROM device_action_confirmations c JOIN companion_devices d ON d.id=c.device_id AND d.owner_user_id=c.owner_user_id
            WHERE c.id=@id AND c.owner_user_id=@owner AND @conversation IN (c.conversation_id, c.run_conversation_id)
            """, connection))
        {
            read.Parameters.AddWithValue("id", id);
            read.Parameters.AddWithValue("owner", owner);
            read.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw DeviceConfirmationException.NotFound("The confirmation was not found.");
            if (reader.GetString(3) != "pending" || !reader.GetBoolean(4))
                throw DeviceConfirmationException.Conflict("confirmation_closed", "This confirmation is no longer pending.");
            device = reader.GetGuid(0);
            onceOnly = reader.GetBoolean(1);
            findings = JsonSerializer.Deserialize<DeviceConfirmationFinding[]>(reader.GetString(2), Json)!;
            os = reader.IsDBNull(5) ? null : reader.GetString(5);
            home = reader.IsDBNull(6) ? null : reader.GetString(6);
            asked = reader.GetGuid(7);
        }
        var (conversation, folders) = DeviceConfirmationFinding.Scopes(findings, onceOnly);
        string[]? granted = null;
        if (decision == "conversation")
        {
            if (!conversation)
                throw DeviceConfirmationException.Invalid("decision", onceOnly
                    ? "This confirmation can only be approved once." : "This confirmation cannot be approved for the whole conversation.");
            granted = DeviceConfirmationFinding.ConversationGrant(findings);
            // A grant works as an approved folder, so it is held to the same rule.
            if (os is null || granted.Any(grant => !DeviceActionPolicy.IsApprovableFolder(os, home ?? "", grant)))
                throw DeviceConfirmationException.Invalid("decision", "This confirmation cannot be approved for the whole conversation; approve it once.");
        }
        else if (decision == "folder")
        {
            if (folders.Count == 0)
                throw DeviceConfirmationException.Invalid("decision", onceOnly
                    ? "This confirmation can only be approved once." : "This confirmation offers no folder to add.");
            if (folder is null || !folders.Contains(folder, StringComparer.Ordinal))
                throw DeviceConfirmationException.Invalid("folder", "folder must be one of the folders the confirmation offers.");
            if (os is null || !DeviceActionPolicy.IsApprovableFolder(os, home ?? "", folder))
                throw DeviceConfirmationException.Invalid("folder", "This folder cannot be approved; approve the call once instead.");
            granted = [folder];
        }
        if (!waiters.TryGetValue(id, out var waiter) || waiter.OwnerUserId != owner)
        {
            await CloseAsync(owner, asked, id, "cancelled", "The call that asked is no longer running.");
            throw DeviceConfirmationException.Conflict("confirmation_closed",
                "This confirmation is no longer active (its call ended or Harness restarted).");
        }
        var status = StatusOf(decision);
        var transaction = ownerDb.Transaction;
        if (record is not null && !await record(connection, transaction, status, token))
        {
            await ownerDb.CommitAsync(token);
            return null;
        }
        if (decision == "folder" && !await DeviceApprovedFolders.AddAsync(connection, owner, device, folder!, token))
            throw DeviceConfirmationException.Conflict("folder_limit",
                $"This device already has {DeviceApprovedFolders.MaxFolders} approved folders. Remove one in Devices, or approve once.");
        await using (var update = new NpgsqlCommand("""
            UPDATE device_action_confirmations SET status=@status, granted_folders=@granted, answered_by=@surface,
                resolution='Answered by the owner.', resolved_at=clock_timestamp()
            WHERE id=@id AND status='pending' AND expires_at > clock_timestamp()
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.Add("granted", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = (object?)granted ?? DBNull.Value;
            update.Parameters.AddWithValue("surface", surface);
            if (await update.ExecuteNonQueryAsync(token) == 0)
                throw DeviceConfirmationException.Conflict("confirmation_closed", "This confirmation is no longer pending.");
        }
        await ownerDb.CommitAsync(token);
        waiter.Answer.TrySetResult(status);
        await NotifyResolvedAsync(new(id, owner, asked, status));
        return status;
    }

    /// <summary>A pending confirmation as the conversation snapshot lists it (docs/api.md).</summary>
    /// <param name="Decisions">What the card offers, in order: once, conversation, folder, decline.</param>
    /// <param name="FolderChoices">The folders <c>folder</c> may add, shallowest first per finding.</param>
    /// <param name="Subagent">The title of the subagent whose call it is; null for the conversation's own.</param>
    internal sealed record View(Guid Id, Guid RunId, Guid ToolExecutionId, string ToolName, Guid DeviceId, string Node, string Summary,
        IReadOnlyList<DeviceConfirmationFinding> Findings, bool OnceOnly, IReadOnlyList<string> Decisions, IReadOnlyList<string> FolderChoices,
        DateTime CreatedAt, DateTime ExpiresAt, string? Subagent = null);

    // The conversation's own and those of its subagents, at any depth; in a subagent's conversation, that subagent's.

    internal static async Task<IReadOnlyList<View>> ListPendingAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT c.id, c.run_id, c.tool_execution_id, c.tool_name, c.device_id, c.node, c.summary, c.findings::text, c.once_only, c.created_at,
                c.expires_at, m.title
            FROM device_action_confirmations c LEFT JOIN team_members m ON m.conversation_id=c.run_conversation_id
            WHERE @conversation IN (c.conversation_id, c.run_conversation_id) AND c.owner_user_id=@owner
              AND c.status='pending' AND c.expires_at > clock_timestamp()
            ORDER BY c.created_at, c.id LIMIT @limit
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("limit", MaxPendingPerConversation);
        await using var reader = await command.ExecuteReaderAsync(token);
        var views = new List<View>();
        while (await reader.ReadAsync(token))
        {
            var findings = JsonSerializer.Deserialize<DeviceConfirmationFinding[]>(reader.GetString(7), Json)!;
            var onceOnly = reader.GetBoolean(8);
            var (conversation, folders) = DeviceConfirmationFinding.Scopes(findings, onceOnly);
            var decisions = new List<string>(4) { "once" };
            if (conversation) decisions.Add("conversation");
            if (folders.Count > 0) decisions.Add("folder");
            decisions.Add("decline");
            views.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetGuid(4), reader.GetString(5),
                reader.GetString(6), findings, onceOnly, decisions, folders, reader.GetDateTime(9), reader.GetDateTime(10),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }
        return views;
    }

    // Confirmations live in this process: rows a previous process left pending are closed at startup.
    public async Task StartAsync(CancellationToken token)
    {
        var closed = new List<Resolved>();
        foreach (var owner in await AccountDirectory.AllOwnersAsync(ConnectionString, token))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString, owner, token);
            await using var command = new NpgsqlCommand("""
                UPDATE device_action_confirmations SET status='cancelled', resolution='Harness restarted before an answer.',
                    resolved_at=clock_timestamp()
                WHERE status='pending' AND owner_user_id=@owner
                RETURNING id, conversation_id
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) closed.Add(new(reader.GetGuid(0), owner, reader.GetGuid(1), "cancelled"));
        }
        foreach (var resolved in closed) await NotifyResolvedAsync(resolved);
    }

    public Task StopAsync(CancellationToken token)
    {
        foreach (var waiter in waiters.Values) waiter.Answer.TrySetResult("cancelled");
        return Task.CompletedTask;
    }
}
