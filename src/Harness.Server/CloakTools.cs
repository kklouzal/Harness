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
    bool? IncludeAudio = null);

internal interface ICloakToolService
{
    Task<bool> IsBoundAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken);
    Task<HarnessToolResult> ExecuteAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId,
        string workspace, string toolName, CloakToolArguments arguments,
        bool supportsImages, bool supportsVideos, bool supportsAudio, CancellationToken cancellationToken);
}

internal static class CloakTools
{
    internal const string StreamsName = "cloak_streams";
    internal const string UserName = "cloak_user";
    internal const string CaptureName = "cloak_capture";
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

    internal static readonly IReadOnlyList<HarnessToolDefinition> Definitions = [StreamsDefinition, UserDefinition, CaptureDefinition];

    internal static bool IsKnown(string name) => name is StreamsName or UserName or CaptureName;

    internal static bool TryParseArguments(string name, string json, out CloakToolArguments? arguments, out string? error)
    {
        arguments = null;
        if (!IsKnown(name))
        {
            error = "Unknown Cloak tool.";
            return false;
        }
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
        var bound = cloak is not null && await cloak.IsBoundAsync(ownerUserId, conversationId, cancellationToken);
        var language = languagePacksInstalled is not null && await languagePacksInstalled(cancellationToken);
        var next = WithMcp(HarnessToolCatalog.ForConversation(isSubagent, bound, Coding, language), mcp);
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
        return WithMcp(HarnessToolCatalog.ForConversation(isSubagent,
            (await CloakToolService.ReadBindingsAsync(connectionString, ownerUserId, conversationId, cancellationToken)).Count > 0,
            await CodingStore.IsCodingConversationAsync(connectionString, conversationId, cancellationToken),
            await LanguagePackStore.AnyInstalledAsync(connectionString, cancellationToken)), mcp);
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
