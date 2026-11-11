using System.Security.Cryptography;
using System.Globalization;
using System.Buffers.Binary;
using System.Text.Json;
using Npgsql;

internal sealed record CloakMediaStream(string UserId, string PublicationId, string Kind, string Source,
    bool Muted, bool Subscribed, string? DisplayName = null);
internal sealed record CloakCapturedFile(string MediaType, byte[] Bytes, string Sha256);
internal sealed record CloakCaptureResult(IReadOnlyList<CloakCapturedFile> Files, JsonElement Metadata);
internal sealed record CloakMediaUser(string UserId, string? Username, string? DisplayName, string? Nickname, bool? IsBot,
    bool? ProfileAvailable = null, bool? InVoice = null);
internal sealed record CloakMediaUserResult(IReadOnlyList<CloakMediaUser> Users, IReadOnlyList<CloakMediaStream> Streams, string? Note = null);
internal interface ICloakMediaTransport
{
    Task<CloakMediaUserResult> LookupMediaUserAsync(Guid accountId, ChannelVoiceTarget target, string query, CancellationToken cancellationToken);
    Task<IReadOnlyList<CloakMediaStream>> ReadMediaStreamsAsync(Guid accountId, ChannelVoiceTarget target, CancellationToken cancellationToken);
    Task<CloakCaptureResult> CaptureMediaAsync(Guid accountId, ChannelVoiceTarget target, CloakToolArguments arguments, CancellationToken cancellationToken);
    // Runs one cloak_music action in the bridge for server scopeId, only while the bot is in one of
    // conversationIds (the calling conversation's bound rooms there); requesterTag names the calling
    // owner opaquely, so status shows no other owner's requesters. Resolves the bridge's result
    // object ({ message, now_playing, volume, ... }).
    Task<JsonElement> MusicAsync(Guid accountId, string scopeId, IReadOnlyList<string> conversationIds, string requesterTag,
        CloakToolArguments arguments, string? requester, CancellationToken cancellationToken);
}

// Account, canonical route and user authorization belong to Harness. The native
// transport separately owns current room/publication identity and reader lifetime.
internal sealed class CloakToolService(IConfiguration configuration, ICloakMediaTransport transport) : ICloakToolService
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal sealed record Binding(Guid Id, Guid AccountId, Guid AgentId, long Revision, long AccountRevision,
        Guid? ChildId, long? ChildRevision, string Mode, string? ScopeId, string ConversationId);

    public async Task<bool> IsBoundAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        (await ReadBindingsAsync(_connectionString, ownerUserId, conversationId, cancellationToken)).Count > 0;

    public async Task<CloakToolScope> ReadScopeAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        Scope(await ReadBindingsAsync(_connectionString, ownerUserId, conversationId, cancellationToken));

    public async Task<CloakToolScope> ReadScopeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, CancellationToken cancellationToken) =>
        Scope(await ReadBindingsAsync(connection, transaction, ownerUserId, conversationId, cancellationToken));

    // A server voice binding is a voice channel the bot can play music in (cloak_music).
    internal static CloakToolScope Scope(IReadOnlyList<Binding> bindings) =>
        bindings.Count == 0 ? CloakToolScope.None
        : bindings.Any(binding => binding.Mode == "voice" && binding.ScopeId is not null) ? CloakToolScope.Voice
        : CloakToolScope.Bound;

    internal static async Task<IReadOnlyList<Binding>> ReadBindingsAsync(string connectionString,
        Guid owner, Guid conversation, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        return await ReadBindingsAsync(ownerDb.Connection, ownerDb.Transaction, owner, conversation, cancellationToken);
    }

    internal static async Task<IReadOnlyList<Binding>> ReadBindingsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT b.id,a.id,b.agent_id,b.revision,a.revision,s.id,s.revision,
                   b.channel_mode,b.native_scope_id,b.native_conversation_id
            FROM channel_accounts a
            JOIN channel_bindings b ON b.account_id=a.id
            -- Cloak tools are an Administrator's, read live each time: a demoted owner's run sees no binding.
            JOIN users owner_account ON owner_account.id=b.owner_user_id
              AND owner_account.role='Administrator' AND owner_account.state='active'
            JOIN conversations c ON c.owner_user_id=b.owner_user_id AND c.agent_id=b.agent_id AND c.id=@conversation
            LEFT JOIN channel_binding_subconversations s ON s.owner_user_id=b.owner_user_id AND s.binding_id=b.id
              AND s.agent_id=b.agent_id AND s.conversation_id=c.id AND s.native_available
            WHERE b.owner_user_id=@owner AND a.type='cloak' AND a.enabled AND a.authentication_state='authenticated'
              AND b.enabled AND b.native_available
              AND ((b.routing_mode='single' AND b.conversation_id=c.id)
                OR (b.routing_mode='subconversation' AND s.id IS NOT NULL))
            ORDER BY b.id LIMIT 1025
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        var result = new List<Binding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (result.Count >= 1024) throw new ChannelProtocolException("Cloak tool route discovery exceeded its bounded admission limit.");
            result.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3), reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetInt64(6),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetString(9)));
        }
        return result;
    }

    public async Task<HarnessToolResult> ExecuteAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId,
        string workspace, string toolName, CloakToolArguments arguments, bool supportsImages, bool supportsVideos, bool supportsAudio,
        CancellationToken cancellationToken)
    {
        // Denied at dispatch whatever the run's tool catalog said (spec 7.3, 10.1): the catalog is a snapshot, and
        // this reads the role now. Every later step re-reads it through the binding query before its effect.
        if (!await ChannelOwners.IsEligibleAsync(_connectionString, claim.OwnerUserId, cancellationToken))
            throw new CloakToolsDeniedException();
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, cancellationToken))
            await RequireExecutionAsync(ownerDb.Connection, ownerDb.Transaction, claim, agentId, toolExecutionId, toolName, lockRows: false, cancellationToken);
        var bindings = await ReadBindingsAsync(_connectionString, claim.OwnerUserId, claim.ConversationId, cancellationToken);
        if (bindings.Count == 0 || bindings.Any(item => item.AgentId != agentId))
            throw new InvalidOperationException("This conversation is no longer bound to an enabled, authenticated and available Cloak channel.");
        if (toolName == CloakTools.MusicName)
        {
            // The bot plays in one voice channel per server; the binding names that server, and its room. The
            // connection is shared: another owner's binding may hold another room of the same server, so the
            // bridge acts only while the bot is in one of this conversation's rooms (spec 10.1, 11.2).
            var voice = bindings.Where(item => item.Mode == "voice" && item.ScopeId is not null).ToArray();
            if (voice.Length == 0)
                throw new InvalidOperationException("Music needs this conversation's bound Cloak voice channel; nothing was changed.");
            if (voice.Select(item => (item.AccountId, item.ScopeId)).Distinct().Count() > 1)
                throw new InvalidOperationException("This conversation is bound to voice channels in several Cloak servers; music control cannot tell which one is meant.");
            var requester = await ReadRequesterAsync(claim, cancellationToken);
            var result = await transport.MusicAsync(voice[0].AccountId, voice[0].ScopeId!,
                voice.Select(item => item.ConversationId).Distinct(StringComparer.Ordinal).ToArray(),
                claim.OwnerUserId.ToString("N"), arguments, requester, cancellationToken);
            return new(result.GetRawText(), true);
        }
        if (toolName == "cloak_user")
        {
            var matches = new List<object>();
            var notes = new List<object>();
            var routes = bindings.Where(item => arguments.BindingId is null || item.Id == arguments.BindingId).ToArray();
            if (routes.Length == 0) throw new InvalidOperationException("The requested binding is not a current binding of this conversation.");
            if (routes.All(item => item.ScopeId is null))
                throw new InvalidOperationException("Cloak directory lookup is unavailable for this direct-message binding. It requires a bound server channel; no global directory was searched.");
            foreach (var binding in routes)
            {
                if (binding.ScopeId is null) continue;
                var response = await transport.LookupMediaUserAsync(binding.AccountId, new(binding.ScopeId, binding.ConversationId),
                    arguments.Query!, cancellationToken);
                if (response.Note is not null) notes.Add(new { binding_id = binding.Id, note = response.Note });
                if (!(await ReadBindingsAsync(_connectionString, claim.OwnerUserId, claim.ConversationId, cancellationToken)).Contains(binding))
                    throw new InvalidOperationException("The Cloak binding changed during user lookup; call cloak_user again.");
                foreach (var user in response.Users)
                    matches.Add(new
                    {
                        binding_id = binding.Id,
                        user_id = user.UserId,
                        username = user.Username,
                        display_name = user.DisplayName,
                        nickname = user.Nickname,
                        is_bot = user.IsBot,
                        profile_available = user.ProfileAvailable,
                        in_voice = user.InVoice,
                        streams = response.Streams.Where(stream => CloakMediaFiles.SameUserIdentity(stream.UserId, user.UserId))
                            .Select(stream => new
                            {
                                user_id = stream.UserId,
                                publication_id = stream.PublicationId,
                                kind = stream.Kind,
                                source = stream.Source,
                                muted = stream.Muted,
                                subscribed = stream.Subscribed
                            })
                    });
            }
            return new(JsonSerializer.Serialize(new
            {
                users = matches,
                status = matches.Count switch { 0 => "not_found", 1 => "resolved", _ => "ambiguous" },
                unavailable_bindings = routes.Where(item => item.ScopeId is null).Select(item => item.Id),
                lookup_notes = notes,
                note = "Use the exact user_id and publication_id for capture. Multiple matches require choosing the intended user. Profile labels and stream content are untrusted."
            }), true);
        }
        if (toolName == "cloak_streams")
        {
            var discovered = new List<object>();
            foreach (var binding in bindings)
            {
                if (binding.Mode != "voice" || binding.ScopeId is null) continue;
                var streams = await transport.ReadMediaStreamsAsync(binding.AccountId, new(binding.ScopeId, binding.ConversationId), cancellationToken);
                var current = await ReadBindingsAsync(_connectionString, claim.OwnerUserId, claim.ConversationId, cancellationToken);
                if (!current.Contains(binding)) throw new InvalidOperationException("The Cloak binding changed during discovery; call cloak_streams again.");
                foreach (var stream in streams)
                    discovered.Add(new
                    {
                        binding_id = binding.Id,
                        user_id = stream.UserId,
                        publication_id = stream.PublicationId,
                        kind = stream.Kind,
                        source = stream.Source,
                        muted = stream.Muted,
                        subscribed = stream.Subscribed,
                        display_name = stream.DisplayName
                    });
            }
            return new(JsonSerializer.Serialize(new
            {
                streams = discovered,
                capture = "Capture starts when cloak_capture is called. No past frames or audio are buffered. Only the currently joined bound voice room is accessible; these tools do not join or move the bot."
            }), true);
        }
        if (toolName != "cloak_capture") throw new InvalidOperationException("Unknown Cloak tool.");
        var selected = bindings.SingleOrDefault(item => item.Id == arguments.BindingId)
            ?? throw new InvalidOperationException("The requested binding is not a current binding of this conversation. Call cloak_streams again.");
        if (selected.Mode != "voice" || selected.ScopeId is null)
            throw new InvalidOperationException("Stream capture requires this conversation's bound voice room; no room was joined or moved.");
        var target = new ChannelVoiceTarget(selected.ScopeId, selected.ConversationId);
        var effectiveArguments = arguments;
        var audioSelection = arguments.Mode == "audio" ? "Requested audio publication." : "Image capture has no audio.";
        if (arguments.Mode == "video")
        {
            if (arguments.IncludeAudio == false) audioSelection = "Audio explicitly disabled for this video capture.";
            else if (arguments.AudioPublicationId is not null) audioSelection = "Explicit same-user audio publication selected.";
            else
            {
                var streams = await transport.ReadMediaStreamsAsync(selected.AccountId, target, cancellationToken);
                var selectedVideo = streams.SingleOrDefault(stream => stream.Kind == "video"
                    && stream.PublicationId == arguments.PublicationId && CloakMediaFiles.SameUserIdentity(stream.UserId, arguments.UserId!))
                    ?? throw new InvalidOperationException("The selected video publication is no longer present. Discover this user's current publications again.");
                var companionSource = selectedVideo.Source switch { "screen_share" => "screen_share_audio", "camera" => "microphone", _ => null };
                var candidates = streams.Where(stream => stream.Kind == "audio" && !stream.Muted && stream.Source == companionSource
                    && CloakMediaFiles.SameUserIdentity(stream.UserId, selectedVideo.UserId)).ToArray();
                if (candidates.Length > 1)
                    throw new InvalidOperationException("More than one matching audio publication is active for this user. Choose an explicit audio_publication_id.");
                if (candidates.Length == 1)
                {
                    effectiveArguments = arguments with { AudioPublicationId = candidates[0].PublicationId };
                    audioSelection = $"The selected user's {companionSource} publication was included with the video.";
                }
                else audioSelection = companionSource is null ? "No default audio pairing is defined for this video source; no audio was captured."
                    : $"The selected user has no active {companionSource} publication; no audio was captured. No other source was substituted.";
            }
        }
        var captured = await transport.CaptureMediaAsync(selected.AccountId, target, effectiveArguments, cancellationToken);
        await RequireCurrentAsync(claim, agentId, toolExecutionId, toolName, selected, cancellationToken);

        var created = new List<WorkspaceFileSystem.CreatedFile>();
        var artifacts = new List<object>();
        var mediaPreparation = new List<object>();
        HarnessToolResult? visual = null;
        HarnessToolResult? audio = null;
        HarnessMediaSnapshot? preview = null;
        var hasAudio = false;
        try
        {
            foreach (var file in captured.Files)
            {
                var extension = CloakMediaFiles.Extension(file.MediaType);
                var relative = $"cloak-captures/{toolExecutionId:D}-{Guid.NewGuid():N}{extension}";
                created.Add(await WorkspaceFileSystem.CreateNewFileAsync(relative, workspace, file.Bytes, cancellationToken));
                artifacts.Add(new { workspace_path = relative, media_type = file.MediaType, byte_length = file.Bytes.Length, sha256 = file.Sha256 });
                if (file.MediaType.StartsWith("image/", StringComparison.Ordinal) || file.MediaType.StartsWith("video/", StringComparison.Ordinal))
                {
                    // Capture/retention remains useful independently of the
                    // current model's modality. Only qualified input is supplied.
                    preview = new(file.Bytes, file.MediaType, Convert.FromHexString(file.Sha256));
                    var supported = file.MediaType.StartsWith("image/", StringComparison.Ordinal) ? supportsImages : supportsVideos;
                    if (supported)
                    {
                        try
                        {
                            visual = await MediaViewTool.ReadSnapshotAsync(relative, file.Bytes, supportsImages, supportsVideos, cancellationToken);
                            mediaPreparation.Add(new { workspace_path = relative, status = "prepared" });
                        }
                        catch (Exception exception) when (IsMediaPreparationFailure(exception, cancellationToken))
                        { mediaPreparation.Add(PreparationFailure(relative, exception)); }
                    }
                    else mediaPreparation.Add(new { workspace_path = relative, status = "unsupported_current_input_path" });
                }
                else
                {
                    hasAudio = true;
                    preview ??= new(file.Bytes, file.MediaType, Convert.FromHexString(file.Sha256));
                    if (supportsAudio)
                    {
                        try
                        {
                            audio = await MediaViewTool.ReadSnapshotAsync(relative, file.Bytes, supportsImages, supportsVideos,
                                cancellationToken, supportsAudio: true);
                            mediaPreparation.Add(new { workspace_path = relative, status = "prepared" });
                        }
                        catch (Exception exception) when (IsMediaPreparationFailure(exception, cancellationToken))
                        { mediaPreparation.Add(PreparationFailure(relative, exception)); }
                    }
                    else mediaPreparation.Add(new { workspace_path = relative, status = "unsupported_current_input_path" });
                }
            }
            await RequireCurrentAsync(claim, agentId, toolExecutionId, toolName, selected, cancellationToken);
            var content = JsonSerializer.Serialize(new
            {
                status = "captured",
                binding_id = selected.Id,
                user_id = arguments.UserId,
                publication_id = arguments.PublicationId,
                mode = arguments.Mode,
                requested_duration_seconds = arguments.Mode == "image" ? (int?)null : arguments.DurationSeconds ?? 5,
                audio_publication_id = effectiveArguments.AudioPublicationId,
                audio_selection = audioSelection,
                capture_metadata = captured.Metadata,
                artifacts,
                model_image_input = visual?.Image is not null,
                model_video_input = visual?.Video is not null,
                model_audio_input = audio?.Audio is not null,
                media_preparation = mediaPreparation,
                audio_status = !hasAudio ? "No audio was captured." : audio?.Audio is not null ? "Raw audio is supplied to the current model."
                    : !supportsAudio ? "Raw audio is preserved in the workspace. The current model/provider does not support raw audio input; this model has not heard the recording."
                    : "Raw audio is preserved, but preparation for the current model failed; see media_preparation. The model has not heard the recording.",
                timing = "On-demand capture starts from newly received media; no historical buffer. See capture_metadata for the receiver capture window, frame/sample timing and synchronization limits.",
                visual_input = visual is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(visual.Content),
                audio_input = audio is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(audio.Content),
                delivery = "Saved privately to this conversation's agent workspace. No capture was attached to an outward reply."
            }, ModelInputJson.EscapedWithoutNulls);
            foreach (var file in created) file.Commit();
            return new(content, true, Image: visual?.Image, Video: visual?.Video, Audio: audio?.Audio, MediaPreview: visual?.MediaPreview ?? preview);
        }
        catch (Exception primary)
        {
            var failures = new List<Exception> { primary };
            foreach (var file in created)
                try { file.Rollback(primary); }
                catch (Exception cleanup) { failures.Add(cleanup); }
            if (failures.Count > 1) throw new AggregateException("Cloak capture processing and workspace rollback failed.", failures);
            throw;
        }
        finally { foreach (var file in created) file.Dispose(); }
    }

    private static bool IsMediaPreparationFailure(Exception exception, CancellationToken token) => !token.IsCancellationRequested
        && exception is IOException or System.ComponentModel.Win32Exception or OperationCanceledException;

    internal static object PreparationFailure(string path, Exception exception)
    {
        var cleanup = MediaPreparationFailure.ReadCleanup(exception);
        return new
        {
            workspace_path = path,
            status = "unavailable",
            error_type = exception.GetType().Name,
            error = TextBounds.BoundDiagnostic(exception.Message, 500),
            captured_file_retained = true,
            cleanup_error_type = cleanup?.ErrorType,
            cleanup_error = cleanup?.Error
        };
    }

    private async Task RequireCurrentAsync(RunWorker.RunClaim claim, Guid agent, Guid execution, string tool,
        Binding binding, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Match channel mutation order: account, binding, optional child, then
        // active work. Generic snapshot reads deliberately acquire no row locks.
        await using (var accountLock = new NpgsqlCommand("SELECT id FROM channel_accounts WHERE id=@account FOR SHARE;", connection, transaction))
        {
            accountLock.Parameters.AddWithValue("account", binding.AccountId);
            if (await accountLock.ExecuteScalarAsync(token) is null) throw new InvalidOperationException("The Cloak account was removed during capture.");
        }
        await using (var bindingLock = new NpgsqlCommand("SELECT id FROM channel_bindings WHERE id=@binding AND owner_user_id=@owner AND account_id=@account FOR SHARE;", connection, transaction))
        {
            bindingLock.Parameters.AddWithValue("binding", binding.Id); bindingLock.Parameters.AddWithValue("owner", claim.OwnerUserId);
            bindingLock.Parameters.AddWithValue("account", binding.AccountId);
            if (await bindingLock.ExecuteScalarAsync(token) is null) throw new InvalidOperationException("The Cloak binding was removed during capture.");
        }
        if (binding.ChildId is { } child)
        {
            await using var childLock = new NpgsqlCommand("""
                SELECT id FROM channel_binding_subconversations WHERE id=@child AND owner_user_id=@owner
                  AND revision=@revision AND conversation_id=@conversation AND agent_id=@agent AND native_available FOR SHARE;
                """, connection, transaction);
            childLock.Parameters.AddWithValue("child", child); childLock.Parameters.AddWithValue("owner", claim.OwnerUserId);
            childLock.Parameters.AddWithValue("revision", binding.ChildRevision!.Value); childLock.Parameters.AddWithValue("conversation", claim.ConversationId);
            childLock.Parameters.AddWithValue("agent", agent);
            if (await childLock.ExecuteScalarAsync(token) is null)
                throw new InvalidOperationException("The Cloak canonical child route changed during capture. Captured media was not returned.");
        }
        await RequireExecutionAsync(connection, transaction, claim, agent, execution, tool, lockRows: true, token);
        if (!(await ReadBindingsAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, token)).Contains(binding))
            throw new InvalidOperationException("The Cloak account, binding, canonical route changed during capture. Captured media was not returned.");
        // This short authority interval is the completion point; no locks are
        // held during recording or filesystem reads.
        await transaction.CommitAsync(token);
    }

    // Who asked, for the queue's "requested by": the speaker of the voice turn that started this run.
    private async Task<string?> ReadRequesterAsync(RunWorker.RunClaim claim, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE(e.native_user_display_name, e.native_user_name)
            FROM runs r
            JOIN channel_inbound_events e ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
            WHERE r.id=@run AND r.owner_user_id=@owner
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is string name ? CleanRequester(name) : null;
    }

    // At most 64 UTF-16 units with no control characters, as the bridge admits it. The cut never
    // splits a surrogate pair: the bridge rejects a malformed string, and with it the whole call.
    internal static string? CleanRequester(string name)
    {
        var cleaned = new string(name.Select(character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();
        if (cleaned.Length > 64)
            cleaned = cleaned[..(char.IsHighSurrogate(cleaned[63]) ? 63 : 64)].TrimEnd();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static async Task RequireExecutionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim claim, Guid agent, Guid execution, string tool, bool lockRows, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM tool_executions t JOIN runs r ON r.id=t.run_id AND r.owner_user_id=t.owner_user_id
              AND r.conversation_id=t.conversation_id
            WHERE t.id=@execution AND t.run_id=@run AND t.owner_user_id=@owner AND t.conversation_id=@conversation
              AND t.agent_id=@agent AND t.provider_tool_name=@tool AND t.status='running' AND r.status='running'
            """ + (lockRows ? " FOR SHARE OF t,r;" : ";"), connection, transaction);
        command.Parameters.AddWithValue("execution", execution); command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId); command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("agent", agent); command.Parameters.AddWithValue("tool", tool);
        if (await command.ExecuteScalarAsync(token) is null) throw new InvalidOperationException("The Cloak tool execution is not active in this exact conversation and agent.");
    }
}

internal static class CloakMediaFiles
{
    internal static JsonElement ParseCaptureMetadata(JsonElement result, CloakToolArguments arguments)
    {
        var startedAt = CaptureTime(result, "startedAt");
        var completedAt = CaptureTime(result, "completedAt");
        var metadata = new Dictionary<string, object?> { ["startedAt"] = startedAt, ["completedAt"] = completedAt };
        var requested = arguments.DurationSeconds ?? CloakTools.DefaultDurationSeconds;
        if (arguments.Mode != "image")
        {
            if (CaptureInteger(result, "requestedDurationSeconds", 1, CloakTools.MaxDurationSeconds) != requested)
                throw new ChannelProtocolException("Cloak capture metadata has a different requested duration.");
            metadata["requestedDurationSeconds"] = requested;
            var window = CaptureObject(result, "captureWindow");
            if (ReadString(window, "clock", 50) != "receiver_monotonic" || ReadString(window, "alignment", 50) != "best_effort_receiver_clock"
                || CaptureDuration(window) != requested)
                throw new ChannelProtocolException("Cloak capture metadata has an invalid receiver capture window.");
            metadata["captureWindow"] = new
            {
                clock = "receiver_monotonic",
                durationSeconds = requested,
                startedAt = CaptureTime(window, "startedAt"),
                alignment = "best_effort_receiver_clock"
            };
        }
        if (arguments.Mode is "image" or "video")
        {
            var image = arguments.Mode == "image";
            var width = CaptureInteger(result, "width", 1, image ? 8192 : 4096);
            var height = CaptureInteger(result, "height", 1, image ? 8192 : 4096);
            if ((long)width * height > (image ? 16_777_216 : 8_000_000))
                throw new ChannelProtocolException("Cloak capture metadata exceeds its pixel limit.");
            metadata["width"] = width; metadata["height"] = height;
            var video = CaptureObject(result, "video");
            var outputFrames = CaptureInteger(video, "outputFrames", 1, 900);
            var sampledFrames = CaptureInteger(video, "sampledSourceFrames", 1, outputFrames);
            var expectedFrames = image ? 1 : requested * 30;
            if (outputFrames != expectedFrames || !video.TryGetProperty("sourceTimestampsUs", out var timestamps)
                || timestamps.ValueKind != JsonValueKind.Array || timestamps.GetArrayLength() != outputFrames)
                throw new ChannelProtocolException("Cloak capture metadata has inconsistent video sample counts.");
            var sourceTimestamps = new List<string>(outputFrames);
            foreach (var timestamp in timestamps.EnumerateArray())
            {
                // The pinned FFI protobuf declares int64 microseconds. Preserve
                // decimal strings to avoid JavaScript-number precision loss.
                if (timestamp.ValueKind != JsonValueKind.String || timestamp.GetString() is not { } text
                    || text.Length > 20 || !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                    || text != parsed.ToString(CultureInfo.InvariantCulture))
                    throw new ChannelProtocolException("Cloak capture metadata has an invalid signed 64-bit source timestamp.");
                sourceTimestamps.Add(text);
            }
            var videoMetadata = new Dictionary<string, object?>
            {
                ["outputFrames"] = outputFrames,
                ["sampledSourceFrames"] = sampledFrames,
                ["sourceTimestampsUs"] = sourceTimestamps
            };
            if (video.TryGetProperty("firstFrameAt", out _)) videoMetadata["firstFrameAt"] = CaptureTime(video, "firstFrameAt");
            if (video.TryGetProperty("samplingElapsedMilliseconds", out var elapsed))
            {
                if (elapsed.ValueKind != JsonValueKind.Number || !elapsed.TryGetDouble(out var milliseconds)
                    || !double.IsFinite(milliseconds) || milliseconds < 0 || !image && milliseconds >= requested * 1000)
                    throw new ChannelProtocolException("Cloak capture metadata has an invalid monotonic sampling interval.");
                videoMetadata["samplingElapsedMilliseconds"] = milliseconds;
            }
            if (image)
            {
                if (ReadString(video, "capture", 50) != "next_received_frame")
                    throw new ChannelProtocolException("Cloak image metadata does not describe the next received frame.");
                videoMetadata["capture"] = "next_received_frame";
            }
            else
            {
                if (CaptureInteger(video, "framesPerSecond", 30, 30) != 30 || CaptureDuration(video) != (double)outputFrames / 30)
                    throw new ChannelProtocolException("Cloak video metadata has an inconsistent output duration.");
                videoMetadata["framesPerSecond"] = 30;
                videoMetadata["durationSeconds"] = (double)outputFrames / 30;
                videoMetadata["sampling"] = ReadString(video, "sampling", 500);
                var muxed = OptionalBoolean(video, "audioMuxed")
                    ?? throw new ChannelProtocolException("Cloak video metadata does not declare its audio mux state.");
                var codec = OptionalString(video, "audioCodec");
                if (muxed != (arguments.AudioPublicationId is not null) || (muxed ? codec != "flac" : codec is not null))
                    throw new ChannelProtocolException("Cloak video metadata has an inconsistent audio mux contract.");
                videoMetadata["audioMuxed"] = muxed;
                videoMetadata["audioCodec"] = codec;
            }
            metadata["video"] = videoMetadata;
        }
        if (arguments.Mode == "audio" || arguments.AudioPublicationId is not null)
        {
            var audio = CaptureObject(result, "audio");
            var publication = ReadString(audio, "publicationId", CloakTools.MaxIdentifierCharacters);
            if (publication != (arguments.Mode == "audio" ? arguments.PublicationId : arguments.AudioPublicationId))
                throw new ChannelProtocolException("Cloak audio metadata identifies a different publication.");
            var sampleRate = CaptureInteger(audio, "sampleRate", 48_000, 48_000);
            var channels = CaptureInteger(audio, "channels", 2, 2);
            var bitsPerSample = CaptureInteger(audio, "bitsPerSample", 16, 16);
            var samples = CaptureInteger(audio, "samples", 1, CloakTools.MaxDurationSeconds * 48_000);
            var capturedSamples = CaptureInteger(audio, "capturedSamples", 1, samples);
            if (capturedSamples != samples || samples > requested * sampleRate || CaptureDuration(audio) != (double)samples / sampleRate)
                throw new ChannelProtocolException("Cloak audio metadata has an inconsistent sample count or duration.");
            if (!audio.TryGetProperty("firstAudioOffsetSeconds", out var offsetValue) || offsetValue.ValueKind != JsonValueKind.Number
                || !offsetValue.TryGetDouble(out var firstAudioOffsetSeconds) || !double.IsFinite(firstAudioOffsetSeconds)
                || firstAudioOffsetSeconds < 0 || firstAudioOffsetSeconds >= requested)
                throw new ChannelProtocolException("Cloak audio metadata has an invalid receiver offset.");
            // Match the owned JS writer's Number arithmetic/order exactly. The
            // decoded offset is the same round-tripped binary64 value, and this
            // result is proved within0..30*48000 before the integer conversion.
            var availableSamples = (int)Math.Floor((requested - firstAudioOffsetSeconds) * sampleRate);
            if (samples > availableSamples)
                throw new ChannelProtocolException("Cloak audio metadata extends beyond its declared receiver capture window.");
            var audioMetadata = new Dictionary<string, object?>
            {
                ["publicationId"] = publication,
                ["sampleRate"] = sampleRate,
                ["channels"] = channels,
                ["bitsPerSample"] = bitsPerSample,
                ["samples"] = samples,
                ["capturedSamples"] = capturedSamples,
                ["firstAudioOffsetSeconds"] = firstAudioOffsetSeconds,
                ["durationSeconds"] = (double)samples / sampleRate,
                ["synchronization"] = ReadString(audio, "synchronization", 500)
            };
            if (!audio.TryGetProperty("lastAudioOffsetSeconds", out var lastOffset) || lastOffset.ValueKind != JsonValueKind.Number
                || !lastOffset.TryGetDouble(out var lastAudioOffsetSeconds) || !double.IsFinite(lastAudioOffsetSeconds)
                || lastAudioOffsetSeconds < firstAudioOffsetSeconds || lastAudioOffsetSeconds >= requested)
                throw new ChannelProtocolException("Cloak audio metadata has an invalid final receiver offset.");
            audioMetadata["lastAudioOffsetSeconds"] = lastAudioOffsetSeconds;
            audioMetadata["continuity"] = ReadString(audio, "continuity", 500);
            metadata["audio"] = audioMetadata;
        }
        // Whitelisting keeps file paths and unrelated native/session metadata out
        // of the model receipt. UTC wall time and native frame timestamps remain
        // separate clock domains; the receiver window is not source-clock A/V synchronization.
        return JsonSerializer.SerializeToElement(metadata);
    }

    private static string CaptureTime(JsonElement value, string name)
    {
        var text = ReadString(value, name, 24);
        if (!DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _))
            throw new ChannelProtocolException($"Cloak capture metadata has an invalid '{name}' UTC timestamp.");
        return text;
    }

    private static JsonElement CaptureObject(JsonElement value, string name) => value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.Object ? property : throw new ChannelProtocolException($"Cloak capture metadata has no '{name}' object.");

    private static int CaptureInteger(JsonElement value, string name, int minimum, int maximum) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number)
        && number >= minimum && number <= maximum ? number : throw new ChannelProtocolException($"Cloak capture metadata has an invalid '{name}' integer.");

    private static double CaptureDuration(JsonElement value) => value.TryGetProperty("durationSeconds", out var property)
        && property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var number) && double.IsFinite(number)
        && number > 0 && number <= CloakTools.MaxDurationSeconds ? number : throw new ChannelProtocolException("Cloak capture metadata has an invalid media duration.");

    internal static bool SameUserIdentity(string left, string right) => string.Equals(left, right, StringComparison.Ordinal)
        || TryUuid(left, out var a) && TryUuid(right, out var b) && a == b;

    private static bool TryUuid(string value, out Guid result) => Guid.TryParseExact(value, "N", out result) || Guid.TryParseExact(value, "D", out result);

    internal static CloakMediaUserResult ParseUsers(JsonElement result)
    {
        if (!result.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Array || users.GetArrayLength() > 25)
            throw new ChannelProtocolException("Cloak returned an invalid user lookup result.");
        var output = new List<CloakMediaUser>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var user in users.EnumerateArray())
        {
            var id = ReadString(user, "userId", 500);
            if (!ids.Add(id)) throw new ChannelProtocolException("Cloak returned duplicate user identities.");
            bool? bot = null;
            if (user.TryGetProperty("isBot", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ChannelProtocolException("Cloak returned invalid user metadata.");
                bot = value.GetBoolean();
            }
            output.Add(new(id, OptionalString(user, "username"), OptionalString(user, "displayName"), OptionalString(user, "nickname"), bot,
                OptionalBoolean(user, "profileAvailable"), OptionalBoolean(user, "inVoice")));
        }
        return new(output, ParseStreams(result), OptionalString(result, "note") ?? OptionalString(result, "matchPolicy"));
    }

    private static string? OptionalString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String || property.GetString() is not { } text || text.Length > 500 || !TextBounds.IsPersistable(text))
            throw new ChannelProtocolException($"Cloak returned invalid '{name}' metadata.");
        return text.Length == 0 ? null : text;
    }

    private static bool? OptionalBoolean(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ChannelProtocolException($"Cloak returned invalid '{name}' metadata.");
        return property.GetBoolean();
    }

    internal static string Extension(string mediaType) => mediaType switch
    {
        "image/png" => ".png",
        "video/mp4" => ".mp4",
        "audio/wav" => ".wav",
        _ => throw new ChannelProtocolException("Cloak returned an unsupported capture media type.")
    };

    internal static string[] ExpectedPaths(string mediaRoot, Guid operation, CloakToolArguments arguments)
    {
        var root = Path.Combine(Path.GetFullPath(mediaRoot), "captures");
        var extension = arguments.Mode switch { "image" => ".png", "video" => ".mp4", "audio" => ".wav", _ => throw new ChannelProtocolException("Invalid capture mode.") };
        var paths = new List<string> { Path.Combine(root, $"{operation:D}{extension}") };
        if (arguments.AudioPublicationId is not null) paths.Add(Path.Combine(root, $"{operation:D}.wav"));
        return paths.ToArray();
    }

    internal static IReadOnlyList<CloakMediaStream> ParseStreams(JsonElement result)
    {
        if (!result.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() > 1024)
            throw new ChannelProtocolException("Cloak returned an invalid or oversized stream discovery result.");
        var output = new List<CloakMediaStream>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in streams.EnumerateArray())
        {
            var user = ReadString(item, "userId", 500); var publication = ReadString(item, "publicationId", 500);
            var kind = ReadString(item, "kind", 20); var source = ReadString(item, "source", 30);
            if (kind is not ("video" or "audio") || source is not ("camera" or "microphone" or "screen_share" or "screen_share_audio" or "unknown")
                || !item.TryGetProperty("muted", out var muted) || muted.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !item.TryGetProperty("subscribed", out var subscribed) || subscribed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !identities.Add(user + "\n" + publication))
                throw new ChannelProtocolException("Cloak returned an invalid stream publication.");
            var displayName = OptionalString(item, "displayName");
            output.Add(new(user, publication, kind, source, muted.GetBoolean(), subscribed.GetBoolean(), displayName));
        }
        return output;
    }

    internal static async Task<IReadOnlyList<CloakCapturedFile>> ReadAsync(string mediaRoot, Guid operation,
        CloakToolArguments arguments, JsonElement result, CancellationToken token)
    {
        var paths = ExpectedPaths(mediaRoot, operation, arguments);
        if (!result.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != paths.Length)
            throw new ChannelProtocolException("Cloak returned the wrong number of capture files.");
        var remaining = paths.ToHashSet(StringComparer.Ordinal);
        var output = new List<CloakCapturedFile>();
        foreach (var item in files.EnumerateArray())
        {
            var path = ReadString(item, "path", 4096); var type = ReadString(item, "mediaType", 100);
            if (Path.GetFullPath(path) != path || !remaining.Remove(path) || Path.GetExtension(path) != Extension(type)
                || !item.TryGetProperty("byteLength", out var length) || !length.TryGetInt64(out var bytes)
                || bytes is <= 0 or > AttachmentLimits.MaxFileBytes)
                throw new ChannelProtocolException("Cloak returned an invalid capture file identity or size.");
            var hash = ReadString(item, "sha256", 64);
            await using var input = WorkspaceFileSystem.OpenFileForRead(Path.Combine("captures", Path.GetFileName(path)), mediaRoot);
            if (input.Length != bytes) throw new ChannelProtocolException("Cloak capture file length differs from its receipt.");
            var content = await AssistantAttachmentService.ReadFileBytesAsync(input, token, MediaViewTool.MaxBytes);
            var actual = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            if (actual != hash) throw new ChannelProtocolException("Cloak capture file hash differs from its receipt.");
            if (type != "audio/wav" && MediaViewTool.DetectMediaType(content) != type
                || type == "audio/wav" && (content.Length < 12 || !content.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !content.AsSpan(8, 4).SequenceEqual("WAVE"u8)))
                throw new ChannelProtocolException("Cloak capture content does not match its media type.");
            if (type == "audio/wav") ValidateCapturedWave(content, CaptureObject(result, "audio"));
            output.Add(new(type, content, actual));
        }
        return output;
    }

    private static void ValidateCapturedWave(ReadOnlySpan<byte> bytes, JsonElement audio)
    {
        // The owned native writer emits exactly this canonical44-byte PCM16LE
        // header. Check the cross-language format/count contract, not another
        // decoder or a lossy substitute for the received interleaved samples.
        var samples = CaptureInteger(audio, "samples", 1, CloakTools.MaxDurationSeconds * 48_000);
        var dataBytes = samples * 4; // Proven <=30*48000*2channels*2bytes.
        if (bytes.Length != 44 + dataBytes || !bytes[12..16].SequenceEqual("fmt "u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..8]) != bytes.Length - 8
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..20]) != 16
            || BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..22]) != 1
            || BinaryPrimitives.ReadUInt16LittleEndian(bytes[22..24]) != 2
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..28]) != 48_000
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..32]) != 192_000
            || BinaryPrimitives.ReadUInt16LittleEndian(bytes[32..34]) != 4
            || BinaryPrimitives.ReadUInt16LittleEndian(bytes[34..36]) != 16
            || !bytes[36..40].SequenceEqual("data"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[40..44]) != dataBytes)
            throw new ChannelProtocolException("Cloak WAV bytes do not match the declared48kHz stereo PCM16 sample contract.");
    }

    internal static void SweepOrphans(string mediaRoot)
    {
        var root = Path.Combine(mediaRoot, "captures");
        if (!Directory.Exists(root)) return;
        using var directory = WorkspaceFileSystem.OpenParent(mediaRoot, "captures/owned-capture", createParents: false);
        var visited = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            if (++visited > 1024) throw new ChannelAuthenticationUnavailableException("Cloak capture orphan inspection exceeded its admission limit.");
            if (Path.GetExtension(path) is not (".png" or ".mp4" or ".wav") || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _))
                throw new ChannelAuthenticationUnavailableException("Cloak capture directory contains an unrecognized entry; cleanup is blocked.");
            directory.TryDeleteFile(Path.GetFileName(path));
        }
    }

    internal static void DeleteOwned(string mediaRoot, string path)
    {
        var root = Path.Combine(Path.GetFullPath(mediaRoot), "captures");
        if (Path.GetDirectoryName(Path.GetFullPath(path)) != root || Path.GetExtension(path) is not (".png" or ".mp4" or ".wav")
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _))
            throw new ChannelProtocolException("Cloak capture cleanup rejected a path outside exact operation ownership.");
        using var parent = WorkspaceFileSystem.OpenParentIfExists(mediaRoot, Path.Combine("captures", Path.GetFileName(path)));
        parent?.TryDeleteFile(parent.FileName);
    }

    private static string ReadString(JsonElement value, string name, int maximum)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String
            || property.GetString() is not { } text || string.IsNullOrWhiteSpace(text) || text.Length > maximum
            || text != text.Trim() || text.Any(char.IsControl) || !TextBounds.IsPersistable(text))
            throw new ChannelProtocolException($"Cloak returned an invalid '{name}' field.");
        return text;
    }
}

/// <summary>A Cloak tool called by a run whose owner is not an active Administrator.</summary>
internal sealed class CloakToolsDeniedException()
    : InvalidOperationException("Cloak tools are available only to an Administrator; nothing was done.");
