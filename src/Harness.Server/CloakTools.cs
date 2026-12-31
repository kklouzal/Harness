using System.Text.Json;
using Npgsql;

internal sealed record CloakToolArguments(
    Guid? BindingId = null,
    string? UserId = null,
    string? PublicationId = null,
    string? Mode = null,
    int? DurationSeconds = null,
    string? AudioPublicationId = null,
    string? Query = null,
    bool? IncludeAudio = null,
    // cloak_music only (CloakTools.MusicDefinition).
    string? MusicAction = null,
    string? Url = null,
    string? When = null,
    int? Level = null,
    int? Change = null,
    int? Number = null,
    string? Kind = null);

internal interface ICloakToolService
{
    Task<bool> IsBoundAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken);
    // Which Cloak tools the conversation gets: cloak_music needs a bound server voice channel.
    async Task<CloakToolScope> ReadScopeAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        await IsBoundAsync(ownerUserId, conversationId, cancellationToken) ? CloakToolScope.Bound : CloakToolScope.None;
    // The same read inside the caller's owner transaction; a service without its own reads it as above.
    Task<CloakToolScope> ReadScopeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, CancellationToken cancellationToken) => ReadScopeAsync(ownerUserId, conversationId, cancellationToken);
    Task<HarnessToolResult> ExecuteAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId,
        string workspace, string toolName, CloakToolArguments arguments,
        bool supportsImages, bool supportsVideos, bool supportsAudio, CancellationToken cancellationToken);
}

internal enum CloakToolScope { None, Bound, Voice }

internal static class CloakTools
{
    internal const string StreamsName = "cloak_streams";
    internal const string UserName = "cloak_user";
    internal const string CaptureName = "cloak_capture";
    internal const string MusicName = "cloak_music";
    internal const int MaxMusicQueryCharacters = 200;
    internal const int MaxMusicUrlCharacters = 2048;
    internal static readonly string[] MusicActions =
        ["search", "play", "playlist", "pause", "resume", "skip", "clear", "shuffle", "volume", "remove", "status"];
    internal const int MaxIdentifierCharacters = 256;
    internal const int MaxDurationSeconds = 30;
    internal const int DefaultDurationSeconds = 5;

    internal static readonly HarnessToolDefinition StreamsDefinition = new(
        StreamsName,
        "List the live Cloak streams (screens, cameras, audio) in this conversation's bound channels, with " +
        "binding_id, user_id, publication_id and source type. Call it when someone asks who is streaming or " +
        "sharing a screen, or asks you to look at, watch or listen to a stream; use cloak_user to resolve a " +
        "named person, choose the requested source, then call cloak_capture. Ask if ambiguous. Listing " +
        "captures nothing and does not join channels.",
        JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition UserDefinition = new(
        UserName,
        "Look up a person in this conversation's bound Cloak channels by name or name prefix, mention or ID. " +
        "Call it whenever a request refers to someone (\"Tater's screen\", \"Neo's camera\", \"who is " +
        "tat?\"). Returns stable user identity and their current stream publications; pass the chosen " +
        "user_id and publication_id to cloak_capture to see or hear a screen, camera or sound. Narrow with " +
        "binding_id; if several people match, choose from the candidates or ask. Lookup captures no media " +
        "and you cannot know what a stream shows without cloak_capture; metadata alone is not visual " +
        "evidence.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters, description = "Person's name, mention or stable user ID." },
                binding_id = new { type = "string", format = "uuid", description = "Optional current binding ID to narrow the search." }
            },
            required = new[] { "query" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition CaptureDefinition = new(
        CaptureName,
        "See or hear a live Cloak stream now, using binding_id, user_id and publication_id from cloak_user " +
        "or cloak_streams: image for a still frame of a screen or camera, video for motion, audio for " +
        "sounds, music or speech. Capture starts when called; there is no past footage or buffering. " +
        "Arguments by mode: image takes no duration_seconds or include_audio; audio takes duration_seconds " +
        "(1-30, default 5) only; video takes duration_seconds, include_audio (default true: the same user's " +
        "matching stream audio) and audio_publication_id (selects that audio explicitly), and samples up to " +
        "30 fps. Audio is also saved as WAV; separate publications are not guaranteed in sync. Files are " +
        "kept, but only inputs the current model supports are supplied (images/video need its visual path, " +
        "sound needs real audio input); no transcript substitutes for sound. Check the receipt; never claim " +
        "unseen/unheard evidence.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                binding_id = new { type = "string", format = "uuid", description = "Current conversation binding ID from cloak_streams." },
                user_id = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters },
                publication_id = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters, description = "Video publication for image/video; audio publication for audio." },
                mode = new { type = "string", @enum = new[] { "image", "video", "audio" } },
                duration_seconds = new { type = "integer", minimum = 1, maximum = MaxDurationSeconds, description = "Clip seconds for video/audio (default 5); never send it for image." },
                include_audio = new { type = "boolean", description = "Only for mode video (default true); never send it for image or audio. False requests video only and forbids audio_publication_id." },
                audio_publication_id = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters, description = "Video only: optional same-user audio publication, captured separately." }
            },
            required = new[] { "binding_id", "user_id", "publication_id", "mode" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // Advertised only in a conversation bound to a Cloak server voice channel; the bridge plays the
    // music (src/Harness.CloakAdapter/voice-music.mjs, docs/channels.md "Voice music").
    internal static readonly HarnessToolDefinition MusicDefinition = new(
        MusicName,
        "Plays and controls the music in this voice channel (YouTube and YouTube Music), the only way to " +
        "play, queue, pause, skip, change or check it: call it for any such request, however casual: play " +
        "some music, find me something by an artist, put on a song, next song, stop the music, turn it down, " +
        "what is playing? Not for talk about music in general.\nTo play something: call search with what " +
        "they asked for in a few words (kind playlist for a genre or mood mix), then call play with the url " +
        "of the best candidate (playlist for a youtube_playlist candidate: play queues only its first song); " +
        "skip search only for a link. Prefer actual music: youtube_music_song results, official or Topic " +
        "channels, originals over covers or remixes unless asked. If no candidate is a confident match, say " +
        "what you found and ask, or search again.\nActions: search (query, kind); play (url, or query to " +
        "take the first result unseen); playlist (url or query); play and playlist take when: last " +
        "(default), next, now (replaces the current song); pause (keeps the place; a plain \"stop\" is " +
        "pause); resume; skip; clear (only when asked to clear or empty the queue); shuffle; volume (level " +
        "1-10, 10 is full track level, or change: 1 or 2 for a bit louder, -1 or -2 for a bit quieter); " +
        "remove (track number from status); status (now and recently played, queue, volume, failures).\nAnswer in " +
        "one short sentence naming what you chose; never read links aloud.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = MusicActions },
                query = new { type = "string", minLength = 1, maxLength = MaxMusicQueryCharacters, description = "search: what to look for; play/playlist: take the first result instead of url." },
                kind = new { type = "string", @enum = new[] { "song", "playlist" }, description = "search: song (default) or playlist." },
                url = new { type = "string", minLength = 1, maxLength = MaxMusicUrlCharacters, description = "play/playlist: a search candidate url or a YouTube link." },
                when = new { type = "string", @enum = new[] { "last", "next", "now" }, description = "play/playlist: queue position; default last." },
                level = new { type = "integer", minimum = 1, maximum = 10, description = "volume: the new level." },
                change = new { type = "integer", minimum = -9, maximum = 9, description = "volume: relative steps; negative is quieter." },
                number = new { type = "integer", minimum = 2, maximum = 10000, description = "remove: track number from status." }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly IReadOnlyList<HarnessToolDefinition> Definitions = [StreamsDefinition, UserDefinition, CaptureDefinition];
    internal static readonly IReadOnlyList<HarnessToolDefinition> VoiceDefinitions = [MusicDefinition];

    internal static bool IsKnown(string name) => name is StreamsName or UserName or CaptureName or MusicName;

    internal static bool TryParseArguments(string name, string json, out CloakToolArguments? arguments, out string? error)
    {
        arguments = null;
        if (!IsKnown(name))
        {
            error = "Unknown Cloak tool.";
            return false;
        }
        if (name == MusicName) return TryParseMusicArguments(json, out arguments, out error);
        if (!AttachmentToolJson.TryParseObject(json, name,
                name == StreamsName ? [] : name == UserName ? ["query", "binding_id"]
                    : ["binding_id", "user_id", "publication_id", "mode", "duration_seconds", "audio_publication_id", "include_audio"],
                out var document, out error)) return false;
        using (document)
        {
            if (name == StreamsName)
            {
                arguments = new();
                return true;
            }
            var root = document.RootElement;
            if (name == UserName)
            {
                if (!AttachmentToolJson.TryRequiredString(root, name, "query", MaxIdentifierCharacters,
                        true, out var query, out error)) return false;
                Guid? optionalBinding = null;
                if (root.TryGetProperty("binding_id", out _))
                {
                    if (!AttachmentToolJson.TryRequiredString(root, name, "binding_id", 36, false, out var selectedBinding, out error)) return false;
                    if (!Guid.TryParseExact(selectedBinding, "D", out var id) || id == Guid.Empty)
                    {
                        error = "cloak_user binding_id must be a nonempty UUID from discovery.";
                        return false;
                    }
                    optionalBinding = id;
                }
                arguments = new(BindingId: optionalBinding, Query: query);
                return true;
            }
            if (!AttachmentToolJson.TryRequiredString(root, name, "binding_id", 36, false, out var binding, out error)
                || !AttachmentToolJson.TryRequiredString(root, name, "user_id", MaxIdentifierCharacters, false, out var user, out error)
                || !AttachmentToolJson.TryRequiredString(root, name, "publication_id", MaxIdentifierCharacters, false, out var publication, out error)
                || !AttachmentToolJson.TryRequiredString(root, name, "mode", 5, false, out var mode, out error)) return false;
            if (!Guid.TryParseExact(binding, "D", out var bindingId) || bindingId == Guid.Empty)
            {
                error = "cloak_capture binding_id must be a nonempty UUID from cloak_streams.";
                return false;
            }
            if (mode is not ("image" or "video" or "audio"))
            {
                error = "cloak_capture mode must be image, video or audio.";
                return false;
            }
            int? duration = mode == "image" ? null : DefaultDurationSeconds;
            if (root.TryGetProperty("duration_seconds", out var value))
            {
                if (mode == "image" || value.ValueKind != JsonValueKind.Number
                    || !value.TryGetInt32(out var seconds) || seconds is < 1 or > MaxDurationSeconds)
                {
                    error = "cloak_capture duration_seconds must be an integer from 1 to 30 for video/audio; omit it for image.";
                    return false;
                }
                duration = seconds;
            }
            string? audio = null;
            bool? includeAudio = mode == "video" ? true : null;
            if (root.TryGetProperty("include_audio", out var include))
            {
                if (mode != "video" || include.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "cloak_capture include_audio must be boolean and is only valid for video.";
                    return false;
                }
                includeAudio = include.GetBoolean();
            }
            if (root.TryGetProperty("audio_publication_id", out _))
            {
                if (mode != "video" || includeAudio == false)
                {
                    error = "cloak_capture audio_publication_id is only valid for video with audio enabled.";
                    return false;
                }
                if (!AttachmentToolJson.TryRequiredString(root, name, "audio_publication_id", MaxIdentifierCharacters,
                        false, out audio, out error)) return false;
            }
            arguments = new(bindingId, user, publication, mode, duration, audio, IncludeAudio: includeAudio);
            return true;
        }
    }

    // Which fields each action takes: play/playlist exactly one of query or url (and optional when),
    // volume exactly one of level or change, remove a number, the rest nothing.
    private static bool TryParseMusicArguments(string json, out CloakToolArguments? arguments, out string? error)
    {
        arguments = null;
        if (!AttachmentToolJson.TryParseObject(json, MusicName,
                ["action", "query", "kind", "url", "when", "level", "change", "number"], out var document, out error)) return false;
        using (document)
        {
            var root = document.RootElement;
            if (!AttachmentToolJson.TryRequiredString(root, MusicName, "action", 16, false, out var action, out error)) return false;
            if (!MusicActions.Contains(action))
            {
                error = $"cloak_music action must be one of {string.Join(", ", MusicActions)}.";
                return false;
            }
            string[] allowed = action switch
            {
                "search" => ["action", "query", "kind"],
                "play" or "playlist" => ["action", "query", "url", "when"],
                "volume" => ["action", "level", "change"],
                "remove" => ["action", "number"],
                _ => ["action"]
            };
            foreach (var property in root.EnumerateObject())
                if (!allowed.Contains(property.Name))
                {
                    error = $"cloak_music {action} does not take {property.Name}.";
                    return false;
                }
            string? query = null, url = null, when = null, kind = null;
            if (root.TryGetProperty("query", out _)
                && !AttachmentToolJson.TryRequiredString(root, MusicName, "query", MaxMusicQueryCharacters, true, out query, out error)) return false;
            if (root.TryGetProperty("url", out _)
                && !AttachmentToolJson.TryRequiredString(root, MusicName, "url", MaxMusicUrlCharacters, false, out url, out error)) return false;
            if (root.TryGetProperty("kind", out _))
            {
                if (!AttachmentToolJson.TryRequiredString(root, MusicName, "kind", 8, false, out kind, out error)) return false;
                if (kind is not ("song" or "playlist"))
                {
                    error = "cloak_music kind must be song or playlist.";
                    return false;
                }
            }
            if (action == "search" && query is null)
            {
                error = "cloak_music search needs query.";
                return false;
            }
            if (root.TryGetProperty("when", out _))
            {
                if (!AttachmentToolJson.TryRequiredString(root, MusicName, "when", 4, false, out when, out error)) return false;
                if (when is not ("last" or "next" or "now"))
                {
                    error = "cloak_music when must be last, next or now.";
                    return false;
                }
            }
            if (action is "play" or "playlist" && (query is null) == (url is null))
            {
                error = $"cloak_music {action} needs exactly one of query (what to search for) or url.";
                return false;
            }
            if (!TryOptionalInteger(root, "level", 1, 10, out var level, out error)
                || !TryOptionalInteger(root, "change", -9, 9, out var change, out error)
                || !TryOptionalInteger(root, "number", 2, 10_000, out var number, out error)) return false;
            if (action == "volume" && (level is null) == (change is null))
            {
                error = "cloak_music volume needs exactly one of level (1-10) or change (-9 to 9).";
                return false;
            }
            if (action == "remove" && number is null)
            {
                error = "cloak_music remove needs number (2 or more, from status).";
                return false;
            }
            arguments = new(Query: query, MusicAction: action, Url: url, When: when, Level: level, Change: change, Number: number,
                Kind: kind);
            return true;
        }
    }

    private static bool TryOptionalInteger(JsonElement root, string name, int minimum, int maximum, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var parsed) || parsed < minimum || parsed > maximum)
        {
            error = $"cloak_music {name} must be an integer from {minimum} to {maximum}.";
            return false;
        }
        value = parsed;
        return true;
    }
}

/// <summary>An availability read of the tool catalog, run inside the refresh's one owner transaction.</summary>
internal delegate Task<bool> ToolAvailabilityProbe(NpgsqlConnection connection, NpgsqlTransaction transaction,
    CancellationToken cancellationToken);

// A boundary snapshot of the actual conversation's binding. Children use their
// own conversation ID; a parent's channel is never inherited implicitly. The run's
// MCP tools (its snapshot, docs/mcp.md) follow the built-in tools.
// With a connection string, each refresh reads the Cloak scope and every probe in one owner
// transaction (independent statements, each with its own snapshot, as separate connections had);
// without one only the Cloak service's own read applies.
internal sealed class ConversationToolCatalog(bool isSubagent, ICloakToolService? cloak,
    Guid ownerUserId, Guid conversationId, ToolAvailabilityProbe? languagePacksInstalled = null,
    McpRunCatalog? mcp = null, ToolAvailabilityProbe? nodeTools = null,
    ToolAvailabilityProbe? sshTools = null, IReadOnlySet<string>? disabledTools = null, string? connectionString = null,
    ToolAvailabilityProbe? audioTools = null, bool delegates = false, ToolAvailabilityProbe? ebayTools = null,
    McpRunSelection? mcpSelection = null)
{
    // The tools without MCP's, as last refreshed.
    private IReadOnlyList<HarnessToolDefinition> own = HarnessToolCatalog.ForConversation(isSubagent, false, delegates: delegates);
    private readonly IReadOnlySet<string> disabled = disabledTools ?? ChannelToolSwitches.Empty;
    private readonly string? connectionString = connectionString
        ?? (languagePacksInstalled is null && nodeTools is null && sshTools is null && audioTools is null && ebayTools is null ? null
            : throw new ArgumentException("Tool availability probes need the database.", nameof(connectionString)));

    internal IReadOnlyList<HarnessToolDefinition> Tools { get; private set; } = HarnessToolCatalog.ForConversation(isSubagent, false, delegates: delegates);

    internal McpRunCatalog Mcp { get; private set; } = mcp ?? McpRunCatalog.Empty;

    /// <summary>The revision of a selection the user saved after the run's snapshot, as of the last refresh.</summary>
    internal long? NewMcpRevision { get; private set; }

    internal void UseMcp(McpRunCatalog catalog)
    {
        Mcp = catalog;
        Tools = WithMcp(own, catalog);
    }

    // Set once the run resolved a coding worktree root (it does not change during a run), and whether that worktree is the
    // conversation's own (an isolated subagent member's; always for a root).
    internal bool Coding { get; set; }
    internal bool OwnWorktree { get; set; }

    // What decides the tools, as the owner last set it: read for each step, beside its other reads (BeginRefresh).
    private readonly record struct Availability(CloakToolScope Scope, bool Language, bool Nodes, bool Ssh, bool Audio, bool Ebay, long? NewMcpRevision);
    private StepRead<Availability>? availability;

    /// <summary>Begins to read what the next step's <see cref="RefreshAsync"/> applies.</summary>
    internal void BeginRefresh(CancellationToken cancellationToken) => (availability ??= new(ReadAsync)).Begin(cancellationToken);

    /// <param name="recent">What was read, or begun, a moment ago will do.</param>
    internal async Task<bool> RefreshAsync(CancellationToken cancellationToken, bool recent = false)
    {
        if (!recent) BeginRefresh(cancellationToken);
        var read = await (availability ??= new(ReadAsync)).GetAsync(cancellationToken);
        NewMcpRevision = read.NewMcpRevision;
        own = ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(isSubagent, read.Scope != CloakToolScope.None, Coding, read.Language,
            read.Scope == CloakToolScope.Voice, read.Nodes, read.Ssh, read.Audio, delegates, OwnWorktree, read.Ebay), disabled);
        var next = WithMcp(own, Mcp);
        var changed = !HarnessToolCatalog.StructurallyEqual(Tools, next);
        if (changed) Tools = next;
        return changed;
    }

    private async Task<Availability> ReadAsync(CancellationToken cancellationToken)
    {
        var scope = CloakToolScope.None;
        bool language = false, nodes = false, ssh = false, audio = false, ebay = false;
        long? newMcpRevision = null;
        if (connectionString is null)
        {
            if (cloak is not null) scope = await cloak.ReadScopeAsync(ownerUserId, conversationId, cancellationToken);
        }
        else if (cloak is not null || languagePacksInstalled is not null || nodeTools is not null || sshTools is not null
            || audioTools is not null || ebayTools is not null || mcpSelection is not null)
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
            var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
            if (cloak is not null)
                scope = await cloak.ReadScopeAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
            language = languagePacksInstalled is not null && await languagePacksInstalled(connection, transaction, cancellationToken);
            // Checked at the same points as the language tools, so it changes only at owner events.
            nodes = nodeTools is not null && await nodeTools(connection, transaction, cancellationToken);
            ssh = sshTools is not null && await sshTools(connection, transaction, cancellationToken);
            audio = audioTools is not null && await audioTools(connection, transaction, cancellationToken);
            ebay = ebayTools is not null && await ebayTools(connection, transaction, cancellationToken);
            newMcpRevision = mcpSelection is null ? null : await mcpSelection.NewRevisionAsync(connection, transaction, cancellationToken);
        }
        return new(scope, language, nodes, ssh, audio, ebay, newMcpRevision);
    }

    internal static IReadOnlyList<HarnessToolDefinition> WithMcp(IReadOnlyList<HarnessToolDefinition> tools, McpRunCatalog mcp) =>
        mcp.Tools.Count == 0 ? tools : Array.AsReadOnly(tools.Concat(mcp.Tools).ToArray());

    // Counting has no transport lifecycle dependency. Use the execution
    // service's authoritative database predicate without constructing a channel
    // runtime (whose outbox itself needs context counting). MCP tools come from
    // runId's snapshot, or the conversation's latest claimed run.
    internal static async Task<IReadOnlyList<HarnessToolDefinition>> ResolveAsync(bool isSubagent, string connectionString,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken, Guid? runId = null, bool delegates = false)
    {
        McpRunCatalog mcp;
        bool nodes;
        bool ssh;
        bool audio;
        bool ebay;
        IReadOnlySet<string> disabled;
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken))
        {
            var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
            mcp = await McpRunCatalog.LoadAsync(connection, transaction, ownerUserId, conversationId, runId, cancellationToken);
            var (defaultNode, nodeScope) = await NodeSelectionStore.ReadSnapshotAsync(connection, transaction, ownerUserId, conversationId, runId, cancellationToken);
            nodes = await NodeSelectionStore.HasNodeToolsAsync(connection, transaction, ownerUserId, defaultNode, nodeScope, cancellationToken);
            ssh = await SshStore.HasEnabledHostsAsync(connection, transaction, ownerUserId, cancellationToken);
            audio = await AudioGenerationAvailability.ConfiguredAsync(connection, transaction, cancellationToken);
            ebay = await EbaySettingsStore.ConfiguredAsync(connection, transaction, cancellationToken);
            disabled = await ChannelToolSwitches.ReadSnapshotAsync(connection, transaction, ownerUserId, conversationId, runId, cancellationToken);
        }
        var scope = CloakToolService.Scope(
            await CloakToolService.ReadBindingsAsync(connectionString, ownerUserId, conversationId, cancellationToken));
        var (coding, ownWorktree) = await CodingStore.CodingCatalogAsync(connectionString, ownerUserId, conversationId, cancellationToken);
        return WithMcp(ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(isSubagent, scope != CloakToolScope.None,
            coding, await LanguagePackStore.AnyInstalledAsync(connectionString, cancellationToken), scope == CloakToolScope.Voice, nodes, ssh,
            audio, delegates, ownWorktree, ebay), disabled), mcp);
    }
}

internal sealed class ConversationRuntimeSystemMessage(IProviderRuntimeSystemMessageCapability inner,
    Func<IReadOnlyList<HarnessToolDefinition>> effectiveTools) : IProviderRuntimeSystemMessageCapability
{
    public IReadOnlyList<HarnessToolDefinition> RuntimeSystemMessageTools => effectiveTools();
    public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        inner.ProbeRuntimeSystemMessageAsync(provider, effectiveTools(), cancellationToken);
    public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider,
        IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) =>
        inner.ProbeRuntimeSystemMessageAsync(provider, tools, cancellationToken);
}
