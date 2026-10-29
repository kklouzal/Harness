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
        "Find live Cloak streams when asked to inspect someone's screen, camera or audio in this conversation's " +
        "bound channels. Lists current users and actual publications with binding_id, user_id, publication_id " +
        "and source type. Use cloak_user to resolve a named/mentioned person; choose the requested source, then use cloak_capture; ask for clarification if " +
        "ambiguous. Listing captures nothing and does not join channels.",
        JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false }));

    internal static readonly HarnessToolDefinition UserDefinition = new(
        UserName,
        "Resolve a Cloak user by name, mention or ID when a request refers to a person in this conversation's " +
        "bound channels. Returns stable user identity and their current stream publications. Use binding_id " +
        "to narrow the channel; if multiple people match, choose using the returned candidates or ask the user. " +
        "Pass the selected user_id and publication_id to cloak_capture to inspect a screen, camera or sound. " +
        "Identity lookup captures no media; metadata alone is not visual evidence.",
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
        "Inspect a live Cloak stream selected from cloak_user or cloak_streams: image for a still frame, video for motion, " +
        "audio for sounds, music or speech. Capture starts when called; there is no past footage or background buffering. " +
        "Use binding/user/publication IDs from discovery. Clips last 1-30 seconds (default 5), video samples up to 30 fps; omit duration " +
        "for image. Video includes matching same-user stream audio by default when available; include_audio:false " +
        "requests video only. audio_publication_id explicitly selects audio instead. Audio is also saved as WAV; " +
        "separate publications have no guaranteed synchronization. Capture files are retained even if the current " +
        "model cannot analyze a modality. Only supported current-model inputs are supplied: images/video require " +
        "the provider's corresponding visual path; raw audio requires actual audio-input support and exact admission. " +
        "No transcript substitutes for sound. Check the receipt for capture/input outcomes; do not claim unseen/unheard evidence.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                binding_id = new { type = "string", format = "uuid", description = "Current conversation binding ID from cloak_streams." },
                user_id = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters },
                publication_id = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters, description = "Video publication for image/video; audio publication for audio." },
                mode = new { type = "string", @enum = new[] { "image", "video", "audio" } },
                duration_seconds = new { type = "integer", minimum = 1, maximum = MaxDurationSeconds, description = "Video/audio only; default 5 seconds." },
                include_audio = new { type = "boolean", description = "Video only; defaults true, includes matching available stream audio. False requests video-only and forbids audio_publication_id." },
                audio_publication_id = new { type = "string", minLength = 1, maxLength = MaxIdentifierCharacters, description = "Video only: optional same-user audio publication, captured separately." }
            },
            required = new[] { "binding_id", "user_id", "publication_id", "mode" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // Advertised only in a conversation bound to a Cloak server voice channel; the bridge plays the
    // music (src/Harness.CloakAdapter/voice-music.mjs, docs/channels.md "Voice music").
    internal static readonly HarnessToolDefinition MusicDefinition = new(
        MusicName,
        "Control the music the Cloak bot plays in this voice channel from YouTube and YouTube Music: find, play or queue " +
        "songs and playlists, pause, resume, skip, clear, shuffle, change the music volume, remove a queued track, or report " +
        "what is playing. Call it whenever someone asks for any of this, however casually it is worded: \"play some music\", " +
        "\"put on <song, artist or genre>\", \"find me something by <artist>\", \"search for <song>\", \"play <song> by <artist>\", " +
        "\"add <song> to the queue\", \"play <song> next\", \"next song\", \"skip this\", \"pause the music\", \"stop the music\", " +
        "\"unpause\", \"keep playing\", \"turn it up\", \"quieter\", \"shuffle\", \"clear the queue\", \"what song is this?\", " +
        "\"what's next?\", \"remove number three\". Do not call it for questions about music in general that neither change nor " +
        "ask about what is playing here.\n" +
        "Finding something to play: when someone asks to find, search for or play a song, artist, album, genre or mood, call " +
        "search with their words as query, choose the candidate that best matches what they asked for, then call play with " +
        "that candidate's url (or playlist with a youtube_playlist candidate's url). Prefer actual music: youtube_music_song " +
        "results, official artist channels and \"<artist> - Topic\" channels, the original over covers, remixes, lyric or " +
        "reaction videos unless those were asked for. Take a non-music video only when it clearly matches the request better " +
        "(a podcast, a speech, a sound effect, ambience). For a genre or mood (\"some jazz\", \"music to study to\"), a long mix " +
        "video or search with kind \"playlist\" suits better than one song. If no candidate is a confident match, say what you " +
        "found and ask, or search again with better words. Skip search only when the request already is a link.\n" +
        "Actions:\n" +
        "- search: query (required) and kind: \"song\" (default; YouTube Music songs and YouTube videos) or \"playlist\". " +
        "Returns candidates (source, title, artist or channel, length, views, url) and queues nothing.\n" +
        "- play: queue one song by url (a search candidate's, or a YouTube or YouTube Music link someone gave). query instead " +
        "plays the first YouTube result unseen; use it only for an exact song and artist when speed matters. when: \"last\" " +
        "(default: the end of the queue, which starts at once if nothing is playing), \"next\" (right after the current song), " +
        "or \"now\" (replaces the current song at once: \"play X now\", \"switch to X\", \"play X instead\").\n" +
        "- playlist: queue a whole playlist by url (a youtube_playlist candidate's or a playlist link), or by query (the first " +
        "YouTube playlist found). Takes when.\n" +
        "- pause: keeps the place. Use it for \"stop the music\", \"stop\", \"hold on\", \"quiet for a second\".\n" +
        "- resume: \"resume\", \"unpause\", \"continue\", \"keep playing\".\n" +
        "- skip: the next track.\n" +
        "- clear: stops playing and empties the queue. Only when someone explicitly asks to clear or empty the queue, or to stop " +
        "and get rid of everything; a plain \"stop\" is pause.\n" +
        "- shuffle: shuffles the upcoming tracks.\n" +
        "- volume: the music volume from 1 to 10 (10 is the song's own level; your voice is not affected). Pass level for an " +
        "absolute value (\"volume five\", \"all the way up\" is 10), or change for a relative one: +1 or +2 for \"a bit louder\" " +
        "or \"turn it up\", -1 or -2 for \"a bit quieter\" or \"turn it down\", more for \"a lot\".\n" +
        "- remove: takes track number (2 or more, as numbered by status) out of the queue; call status first when the number " +
        "is not known.\n" +
        "- status: what is playing, its position and state, the volume, the numbered upcoming tracks and recent tracks that " +
        "could not play.\n" +
        "Music plays only in the voice channel the bot is in. Results have a message saying what happened; play and the other " +
        "actions also return the music's state. Answer in one short sentence (the music dims while you speak), naming the song " +
        "you chose; do not read links aloud, and mention track numbers only when asked.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = MusicActions },
                query = new { type = "string", minLength = 1, maxLength = MaxMusicQueryCharacters, description = "search: what to look for. play/playlist: search and take the first result, instead of url." },
                kind = new { type = "string", @enum = new[] { "song", "playlist" }, description = "search: song (default) or playlist." },
                url = new { type = "string", minLength = 1, maxLength = MaxMusicUrlCharacters, description = "play/playlist: a search candidate's url or a YouTube or YouTube Music link." },
                when = new { type = "string", @enum = new[] { "last", "next", "now" }, description = "play/playlist: where it goes in the queue; default last." },
                level = new { type = "integer", minimum = 1, maximum = 10, description = "volume: the new level." },
                change = new { type = "integer", minimum = -9, maximum = 9, description = "volume: steps up (positive) or down (negative) from the current level." },
                number = new { type = "integer", minimum = 2, maximum = 10000, description = "remove: the track's number from status." }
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

// A boundary snapshot of the actual conversation's binding. Children use their
// own conversation ID; a parent's channel is never inherited implicitly. The run's
// MCP tools (its claim-time snapshot, docs/mcp.md) follow the built-in tools.
internal sealed class ConversationToolCatalog(bool isSubagent, ICloakToolService? cloak,
    Guid ownerUserId, Guid conversationId, Func<CancellationToken, Task<bool>>? languagePacksInstalled = null,
    McpRunCatalog? mcp = null)
{
    private readonly McpRunCatalog mcp = mcp ?? McpRunCatalog.Empty;

    internal IReadOnlyList<HarnessToolDefinition> Tools { get; private set; } = HarnessToolCatalog.ForConversation(isSubagent, false);

    // Set once the run resolved a coding worktree root (it does not change during a run).
    internal bool Coding { get; set; }

    internal async Task<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        var scope = cloak is null ? CloakToolScope.None : await cloak.ReadScopeAsync(ownerUserId, conversationId, cancellationToken);
        var language = languagePacksInstalled is not null && await languagePacksInstalled(cancellationToken);
        var next = WithMcp(HarnessToolCatalog.ForConversation(isSubagent, scope != CloakToolScope.None, Coding, language,
            scope == CloakToolScope.Voice), mcp);
        var changed = !HarnessToolCatalog.StructurallyEqual(Tools, next);
        if (changed) Tools = next;
        return changed;
    }

    internal static IReadOnlyList<HarnessToolDefinition> WithMcp(IReadOnlyList<HarnessToolDefinition> tools, McpRunCatalog mcp) =>
        mcp.Tools.Count == 0 ? tools : Array.AsReadOnly(tools.Concat(mcp.Tools).ToArray());

    // Counting has no transport lifecycle dependency. Use the execution
    // service's authoritative database predicate without constructing a channel
    // runtime (whose outbox itself needs context counting). MCP tools come from
    // runId's snapshot, or the conversation's latest claimed run.
    internal static async Task<IReadOnlyList<HarnessToolDefinition>> ResolveAsync(bool isSubagent, string connectionString,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken, Guid? runId = null)
    {
        McpRunCatalog mcp;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            mcp = await McpRunCatalog.LoadAsync(connection, null, ownerUserId, conversationId, runId, cancellationToken);
        }
        var scope = CloakToolService.Scope(
            await CloakToolService.ReadBindingsAsync(connectionString, ownerUserId, conversationId, cancellationToken));
        return WithMcp(HarnessToolCatalog.ForConversation(isSubagent, scope != CloakToolScope.None,
            await CodingStore.IsCodingConversationAsync(connectionString, conversationId, cancellationToken),
            await LanguagePackStore.AnyInstalledAsync(connectionString, cancellationToken), scope == CloakToolScope.Voice), mcp);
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
