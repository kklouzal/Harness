using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class ChannelRuntimeWakeSignal : CoalescingWakeSignal;

internal sealed record CloakRuntimeAccount(
    ChannelAccountContext Context,
    long Revision,
    CloakAccountConfiguration Configuration);

internal sealed record CloakForumTarget(string ScopeId, string ConversationId);

internal sealed record CloakVoiceTargetConfiguration(
    string ScopeId,
    string ConversationId,
    IReadOnlyList<string> AllowedSpeakerIds);

internal sealed record CloakVoiceConfiguration(
    string? FollowUserId,
    IReadOnlyList<CloakVoiceTargetConfiguration> Targets);

internal sealed class CloakRuntimeControl(
    IServiceProvider services,
    ChannelRuntimeWakeSignal wakeSignal)
{
    internal void Signal() => wakeSignal.Signal();

    internal Task StopAccountAsync(Guid accountId, CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .StopAccountAsync(accountId, cancellationToken);

    internal Task SetTypingAsync(
        Guid accountId,
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .SetTypingAsync(accountId, indicator, isTyping, cancellationToken);

    internal Task SetActivityAsync(
        Guid accountId,
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .SetActivityAsync(accountId, target, activity, cancellationToken);

    internal Task DownloadAttachmentAsync(
        Guid accountId,
        ChannelAttachmentReference attachment,
        Stream destination,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .DownloadAttachmentAsync(
                accountId, attachment, destination, cancellationToken);

    internal Task<CloakChannelResolution> ResolveChannelAsync(
        Guid accountId,
        ChannelNativeAddress address,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .ResolveChannelAsync(accountId, address, cancellationToken);

    internal Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        Guid accountId,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .ReadVoiceSessionAsync(accountId, cancellationToken);

    internal Task<ChannelVoiceSession> JoinVoiceAsync(
        Guid accountId,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .JoinVoiceAsync(accountId, target, cancellationToken);

    internal Task<ChannelVoiceSession> LeaveVoiceAsync(
        Guid accountId,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<CloakRuntimeHost>()
            .LeaveVoiceAsync(accountId, cancellationToken);
}

internal static class CloakInboundMapper
{
    internal static ChannelInboundEnvelope Parse(JsonElement value)
    {
        var kind = Required(value, "kind", 50);
        if (kind is not ("message" or "start_fresh" or "cancel" or "status"
                or "model" or "think" or "help"))
            throw new ChannelProtocolException(
                "Cloak bridge returned an unknown event kind.");
        var conversationKind = Required(value, "conversationKind", 20);
        if (conversationKind is not ("direct" or "group"))
            throw new ChannelProtocolException(
                "Cloak bridge returned an unknown conversation kind.");
        var address = ChannelManagementValidation.ValidateNativeAddress(new(
            Optional(value, "scopeId", 500), Required(value, "conversationId", 500),
            Optional(value, "threadId", 500)));
        if (conversationKind == "direct" && address.ScopeId is not null
            || conversationKind == "group" && address.ScopeId is null)
            throw new ChannelProtocolException(
                "Cloak bridge returned inconsistent message topology.");
        var acceptsArgument = kind is "model" or "think";
        var content = Optional(value, "content", kind == "message" ? 20_000 : 500);
        if (kind == "message" && string.IsNullOrWhiteSpace(content)
            || !acceptsArgument && kind != "message" && content is not null
            || acceptsArgument && content is not null
                && (string.IsNullOrWhiteSpace(content) || content != content.Trim()))
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid event content.");
        DateTime? occurredAt = null;
        if (Optional(value, "occurredAt", 100) is { } occurredText)
        {
            if (!DateTime.TryParse(occurredText, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var occurred)
                || occurred.Kind == DateTimeKind.Unspecified)
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid timestamp.");
            occurredAt = occurred.ToUniversalTime();
        }
        return new(
            Required(value, "eventKey", 500), kind, conversationKind, address,
            Required(value, "userId", 500), Optional(value, "userDisplayName", 500),
            Required(value, "messageId", 500), Optional(value, "groupId", 500),
            content, occurredAt, RepliedTo: ReadReply(value),
            Mentions: ReadMentions(value),
            Attachments: ReadAttachments(value, address));
    }

    private static ChannelNativeReply? ReadReply(JsonElement value)
    {
        if (!value.TryGetProperty("repliedTo", out var reply)
            || reply.ValueKind == JsonValueKind.Null) return null;
        if (reply.ValueKind != JsonValueKind.Object)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid reply metadata.");
        DateTime? occurredAt = null;
        if (Optional(reply, "occurredAt", 100) is { } occurredText)
        {
            if (!DateTime.TryParse(occurredText, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                || parsed.Kind == DateTimeKind.Unspecified)
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid reply timestamp.");
            occurredAt = parsed.ToUniversalTime();
        }
        return new(Required(reply, "messageId", 500),
            Required(reply, "userId", 500), occurredAt,
            Optional(reply, "content", 4_000));
    }

    private static IReadOnlyList<ChannelMentionTarget> ReadMentions(JsonElement value)
    {
        if (!value.TryGetProperty("mentions", out var mentions)
            || mentions.ValueKind == JsonValueKind.Null)
            return Array.Empty<ChannelMentionTarget>();
        if (mentions.ValueKind != JsonValueKind.Array || mentions.GetArrayLength() > 100)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid mentions.");
        return mentions.EnumerateArray().Select(mention =>
            new ChannelMentionTarget(Required(mention, "kind", 20),
                Optional(mention, "nativeId", 500))).ToArray();
    }

    private static IReadOnlyList<ChannelAttachmentReference> ReadAttachments(
        JsonElement value,
        ChannelNativeAddress address)
    {
        if (!value.TryGetProperty("attachments", out var attachments)
            || attachments.ValueKind == JsonValueKind.Null)
            return Array.Empty<ChannelAttachmentReference>();
        if (attachments.ValueKind != JsonValueKind.Array
            || attachments.GetArrayLength() > AttachmentLimits.MaxFilesPerTurn)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid attachments.");
        return attachments.EnumerateArray().Select(attachment =>
            new ChannelAttachmentReference(
                Required(attachment, "nativeId", 500),
                Required(attachment, "fileName", 255),
                Required(attachment, "kind", 20),
                Optional(attachment, "mediaType", 200), null, address)).ToArray();
    }

    private static string Required(JsonElement value, string name, int maximum) =>
        Optional(value, name, maximum)
        ?? throw new ChannelProtocolException(
            $"Cloak bridge returned an invalid {name} field.");

    private static string? Optional(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid {name} field.");
        var result = property.GetString();
        if (string.IsNullOrWhiteSpace(result) || result.Length > maximum)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid {name} field.");
        return result;
    }
}

internal static class CloakTopologyMapper
{
    internal static ChannelTopologyEvent Parse(JsonElement value)
    {
        DateTime? occurredAt = null;
        if (Read(value, "occurredAt", 100) is { } occurredText)
        {
            if (!DateTime.TryParse(occurredText, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                || parsed.Kind == DateTimeKind.Unspecified)
                throw new ChannelProtocolException(
                    "Cloak bridge returned an invalid topology timestamp.");
            occurredAt = parsed.ToUniversalTime();
        }
        return ChannelTopologyContract.Validate(new(
            Read(value, "eventKey", 500)
            ?? throw new ChannelProtocolException(
                "Cloak bridge returned no topology event key."),
            Read(value, "kind", 100)
            ?? throw new ChannelProtocolException(
                "Cloak bridge returned no topology event kind."),
            Read(value, "scopeId", 500),
            Read(value, "conversationId", 500),
            Read(value, "subconversationId", 500),
            Read(value, "groupId", 500), occurredAt));
    }

    private static string? Read(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(property.GetString())
            || property.GetString()!.Length > maximum)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid topology {name} field.");
        return property.GetString();
    }
}

internal static class CloakMessageMutationMapper
{
    internal static ChannelMessageMutationEnvelope Parse(JsonElement value)
    {
        var kind = Required(value, "kind", 20);
        if (kind is not ("edit" or "delete"))
            throw new ChannelProtocolException(
                "Cloak bridge returned an unknown message mutation kind.");
        var scopeId = Optional(value, "scopeId", 500);
        var conversationId = Required(value, "conversationId", 500);
        return ChannelMessageMutationContract.Validate(new(
            Required(value, "eventKey", 500),
            kind,
            Required(value, "messageId", 500),
            scopeId,
            conversationId,
            Optional(value, "content", 20_000),
            ReadAttachments(value)));
    }

    private static IReadOnlyList<ChannelMessageMutationAttachment> ReadAttachments(
        JsonElement value)
    {
        if (!value.TryGetProperty("attachments", out var attachments)
            || attachments.ValueKind == JsonValueKind.Null)
            return Array.Empty<ChannelMessageMutationAttachment>();
        if (attachments.ValueKind != JsonValueKind.Array
            || attachments.GetArrayLength() > AttachmentLimits.MaxFilesPerTurn)
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid edited-message attachments.");
        return attachments.EnumerateArray().Select(attachment =>
            new ChannelMessageMutationAttachment(
                Required(attachment, "nativeId", 500),
                Required(attachment, "fileName", 255),
                Required(attachment, "kind", 20),
                Optional(attachment, "mediaType", 200))).ToArray();
    }

    private static string Required(JsonElement value, string name, int maximum) =>
        Optional(value, name, maximum)
        ?? throw new ChannelProtocolException(
            $"Cloak bridge returned an invalid mutation {name} field.");

    private static string? Optional(JsonElement value, string name, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(property.GetString())
            || property.GetString()!.Length > maximum)
            throw new ChannelProtocolException(
                $"Cloak bridge returned an invalid mutation {name} field.");
        return property.GetString();
    }
}

internal sealed class CloakRuntimeHost(
    IConfiguration configuration,
    DatabaseInitializationReadiness readiness,
    CloakCredentialStore credentials,
    ICloakBridgeLauncher bridge,
    ChannelInboxStore inbox,
    ChannelMessageMutationService messageMutations,
    ChannelOutboxStore outbox,
    ChannelTopologyStore topology,
    ChannelVoiceIngressQueue voiceIngress,
    ChannelRuntimeWakeSignal wakeSignal,
    ILogger<CloakRuntimeHost> logger) : BackgroundService, IChannelRuntimeTransport
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, RunningAccount> _running = [];
    private readonly Dictionary<Guid, RetryState> _retries = [];
    private readonly Dictionary<Guid, Dictionary<string, string>> _permissionWarnings = [];
    private readonly Dictionary<Guid, Dictionary<string, string>> _forumWarnings = [];
    private readonly Dictionary<Guid, HashSet<string>> _forumTargetKeys = [];
    private readonly Dictionary<Guid, string> _attachmentWarnings = [];

    public string ChannelType => CloakChannelAdapter.Type;

    internal void Signal() => wakeSignal.Signal();

    internal async Task StopAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        RunningAccount? running = null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_running.Remove(accountId, out var found)) running = found;
            _retries.Remove(accountId);
            _permissionWarnings.Remove(accountId);
            _forumWarnings.Remove(accountId);
            _forumTargetKeys.Remove(accountId);
            _attachmentWarnings.Remove(accountId);
        }
        finally { _gate.Release(); }
        if (running is not null) await running.Process.DisposeAsync();
        await MarkStoppedAsync(accountId, cancellationToken);
        wakeSignal.Signal();
    }

    public async Task<ChannelSendResult> SendAsync(
        Guid accountId,
        ChannelDelivery delivery,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new(ChannelSendOutcome.Retryable, "Cloak account is not connected.")
            : await process.SendAsync(delivery, cancellationToken);
    }

    internal async Task SetTypingAsync(
        Guid accountId,
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is not null)
            await process.SetTypingAsync(indicator, isTyping, cancellationToken);
    }

    internal async Task SetActivityAsync(
        Guid accountId,
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        if (process is null)
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        await process.SetActivityAsync(target, activity, cancellationToken);
    }

    internal async Task DownloadAttachmentAsync(
        Guid accountId,
        ChannelAttachmentReference attachment,
        Stream destination,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAttachmentUnavailableException(
                "The Cloak account is not connected.", retryable: true);
        await process.DownloadAttachmentAsync(attachment, destination, cancellationToken);
    }

    internal async Task<CloakChannelResolution> ResolveChannelAsync(
        Guid accountId,
        ChannelNativeAddress address,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        return await process.ResolveChannelAsync(address, cancellationToken);
    }

    internal async Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new("disconnected")
            : await process.ReadVoiceSessionAsync(cancellationToken);
    }

    internal async Task<ChannelVoiceSession> JoinVoiceAsync(
        Guid accountId,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        return await process.JoinVoiceAsync(target, cancellationToken);
    }

    internal async Task<ChannelVoiceSession> LeaveVoiceAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken);
        return process is null
            ? new("disconnected")
            : await process.LeaveVoiceAsync(cancellationToken);
    }

    internal async Task<ChannelVoiceSession> PlayVoiceAsync(
        Guid accountId,
        string audioPath,
        CancellationToken cancellationToken)
    {
        var process = await ReadReadyProcessAsync(accountId, cancellationToken)
            ?? throw new ChannelAuthenticationUnavailableException(
                "The Cloak account is not connected.");
        return await process.PlayVoiceAsync(audioPath, cancellationToken);
    }

    private async Task<CloakBridgeProcess?> ReadReadyProcessAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _running.TryGetValue(accountId, out var running)
                   && running.Ready && !running.Process.HasExited
                ? running.Process : null;
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await SynchronizeAsync(stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Cloak account synchronization failed");
                }
                await wakeSignal.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            RunningAccount[] processes;
            await _gate.WaitAsync(CancellationToken.None);
            try { processes = _running.Values.ToArray(); _running.Clear(); }
            finally { _gate.Release(); }
            await Task.WhenAll(processes.Select(
                running => running.Process.DisposeAsync().AsTask()));
        }
    }

    private async Task SynchronizeAsync(CancellationToken cancellationToken)
    {
        var desired = await ReadDesiredAsync(cancellationToken);
        var forumTargets = await ReadForumTargetsAsync(cancellationToken);
        var voiceConfigurations = await ReadVoiceConfigurationsAsync(cancellationToken);
        List<(RunningAccount Account, bool Exited)> stopped = [];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var (id, running) in _running.ToArray())
            {
                if (!desired.TryGetValue(id, out var account)
                    || account.Revision != running.Revision
                    || running.Process.HasExited)
                {
                    _running.Remove(id);
                    _forumTargetKeys.Remove(id);
                    var exited = running.Process.HasExited
                                 && desired.TryGetValue(id, out account)
                                 && account.Revision == running.Revision;
                    stopped.Add((running, exited));
                    if (exited) ScheduleRetryLocked(id, running.Revision);
                    else
                    {
                        _retries.Remove(id);
                        _permissionWarnings.Remove(id);
                        _forumWarnings.Remove(id);
                        _attachmentWarnings.Remove(id);
                    }
                }
            }
        }
        finally { _gate.Release(); }
        foreach (var (running, _) in stopped) await running.Process.DisposeAsync();
        foreach (var (running, exited) in stopped)
            if (exited) await MarkExitedAsync(running.AccountId, cancellationToken);
            else await MarkStoppedAsync(running.AccountId, cancellationToken);

        foreach (var account in desired.Values)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_running.ContainsKey(account.Context.Id)) continue;
                if (_retries.TryGetValue(account.Context.Id, out var retry))
                {
                    if (retry.Revision != account.Revision)
                        _retries.Remove(account.Context.Id);
                    else if (retry.NextAttemptAt > DateTime.UtcNow)
                        continue;
                }
            }
            finally { _gate.Release(); }
            await StartAccountAsync(account, cancellationToken);
        }

        RunningAccount[] runningAccounts;
        await _gate.WaitAsync(cancellationToken);
        try { runningAccounts = _running.Values.ToArray(); }
        finally { _gate.Release(); }
        foreach (var running in runningAccounts)
        {
            var targets = forumTargets.GetValueOrDefault(running.AccountId) ?? [];
            var targetKeys = targets.Select(target =>
                    $"{target.ScopeId}\n{target.ConversationId}")
                .ToHashSet(StringComparer.Ordinal);
            (ChannelAccountContext Context, string Status, string? Warning)? update = null;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_running.TryGetValue(running.AccountId, out var current)
                    && ReferenceEquals(current.Process, running.Process))
                {
                    _forumTargetKeys[running.AccountId] = targetKeys;
                    if (PruneForumWarningsLocked(running.AccountId, targetKeys)
                        && desired.TryGetValue(running.AccountId, out var account))
                        update = (account.Context,
                            current.Ready ? "ready" : "starting",
                            RuntimeWarningLocked(running.AccountId));
                }
            }
            finally { _gate.Release(); }
            if (update is { } status)
                await WriteStatusAsync(status.Context, status.Status, null, null,
                    status.Warning, cancellationToken);
            await running.Process.SetForumTargetsAsync(targets, cancellationToken);
            await running.Process.SetVoiceConfigurationAsync(
                voiceConfigurations.GetValueOrDefault(running.AccountId)
                    ?? new(null, []), cancellationToken);
        }
    }

    private async Task StartAccountAsync(
        CloakRuntimeAccount account,
        CancellationToken cancellationToken)
    {
        await WriteStatusAsync(account.Context, "starting", null, null, null,
            cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _permissionWarnings.Remove(account.Context.Id);
            _forumWarnings.Remove(account.Context.Id);
            _forumTargetKeys.Remove(account.Context.Id);
            _attachmentWarnings.Remove(account.Context.Id);
        }
        finally { _gate.Release(); }
        try
        {
            var token = await credentials.ReadTokenAsync(account.Context, cancellationToken)
                        ?? throw new ChannelAuthenticationUnavailableException(
                            "Stored Cloak credentials are unavailable.");
            var readyObserved = 0;
            var process = await bridge.StartAsync(
                account.Context, account.Configuration, token,
                credentials.PrepareKeystorePath(account.Context), verification: false,
                value =>
                {
                    if (value.TryGetProperty("type", out var eventType)
                        && eventType.GetString() == "ready")
                        Interlocked.Exchange(ref readyObserved, 1);
                    return HandleEventAsync(account.Context, account.Revision, value);
                }, cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (!_running.TryAdd(account.Context.Id,
                        new(account.Context.Id, account.Revision, process,
                            Ready: Volatile.Read(ref readyObserved) == 1)))
                    await process.DisposeAsync();
                // Retain any prior failure count until the bridge emits ready.
                // Process creation alone does not prove that login, presence
                // publication, and the rest of startup have succeeded.
            }
            finally { _gate.Release(); }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Cloak account {AccountId} could not start",
                account.Context.Id);
            await WriteStatusAsync(account.Context, "error", null, null,
                SafeError(exception), cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            try { ScheduleRetryLocked(account.Context.Id, account.Revision); }
            finally { _gate.Release(); }
        }
    }

    private async Task HandleEventAsync(
        ChannelAccountContext account,
        long revision,
        JsonElement value)
    {
        if (!value.TryGetProperty("type", out var typeValue)) return;
        switch (typeValue.GetString())
        {
            case "ready":
                {
                    var identity = CloakBridgeLauncher.ReadIdentity(value);
                    string? warning;
                    await _gate.WaitAsync();
                    try
                    {
                        if (_running.TryGetValue(account.Id, out var running))
                            _running[account.Id] = running with { Ready = true };
                        _retries.Remove(account.Id);
                        warning = RuntimeWarningLocked(account.Id);
                    }
                    finally { _gate.Release(); }
                    await WriteStatusAsync(account, "ready", identity.BotId,
                        identity.DisplayName, warning, CancellationToken.None);
                    break;
                }
            case "permissions":
                {
                    if (!TryReadPermissions(value, out var serverId,
                        out var viewText, out var messageSend,
                        out var embedLink,
                        out var uploadFile,
                        out var sendInThread, out var reactionAdd,
                        out var messageReadHistory,
                        out var commands,
                        out var voiceConnect,
                        out var voiceListen,
                        out var voiceSpeak)) break;
                    string? warning;
                    bool ready;
                    await _gate.WaitAsync();
                    try
                    {
                        if (!_permissionWarnings.TryGetValue(account.Id, out var warnings))
                            _permissionWarnings[account.Id] = warnings = [];
                        if (viewText && messageSend && embedLink && uploadFile
                            && sendInThread && reactionAdd
                            && messageReadHistory && commands && voiceConnect && voiceListen && voiceSpeak)
                            warnings.Remove(serverId!);
                        else
                        {
                            var missing = new List<string>(11);
                            if (!viewText) missing.Add("view_text");
                            if (!messageSend) missing.Add("message_send");
                            if (!embedLink) missing.Add("embed_link");
                            if (!uploadFile) missing.Add("upload_file");
                            if (!sendInThread) missing.Add("send_in_thread");
                            if (!reactionAdd) missing.Add("reaction_add");
                            if (!messageReadHistory) missing.Add("message_read_history");
                            if (!commands) missing.Add("commands");
                            if (!voiceConnect) missing.Add("voice_connect");
                            if (!voiceListen) missing.Add("voice_listen");
                            if (!voiceSpeak) missing.Add("voice_speak");
                            warnings[serverId!] =
                                $"Cloak server {serverId} has not granted: {string.Join(", ", missing)}.";
                        }
                        warning = RuntimeWarningLocked(account.Id);
                        ready = _running.TryGetValue(account.Id, out var running)
                                && running.Ready;
                    }
                    finally { _gate.Release(); }
                    await WriteStatusAsync(account, ready ? "ready" : "starting",
                        null, null, warning, CancellationToken.None);
                    break;
                }
            case "inbound":
                await inbox.ReceiveAsync(
                    account, CloakInboundMapper.Parse(value), CancellationToken.None);
                break;
            case "message_mutation":
                await messageMutations.ReceiveAsync(
                    account, CloakMessageMutationMapper.Parse(value),
                    CancellationToken.None);
                break;
            case "topology":
                {
                    var topologyEvent = CloakTopologyMapper.Parse(value);
                    await topology.ReceiveAsync(
                        account, topologyEvent, CancellationToken.None);
                    if (topologyEvent.Kind is not (
                            "scope_unavailable" or "conversation_unavailable"))
                        break;
                    string? warning;
                    bool ready;
                    bool changed;
                    await _gate.WaitAsync();
                    try
                    {
                        changed = false;
                        var prefix = $"{topologyEvent.NativeScopeId}\n";
                        var exact = topologyEvent.NativeConversationId is null
                            ? null
                            : $"{prefix}{topologyEvent.NativeConversationId}";
                        if (topologyEvent.Kind == "scope_unavailable"
                            && _permissionWarnings.TryGetValue(
                                account.Id, out var permissionWarnings))
                        {
                            changed = permissionWarnings.Remove(
                                topologyEvent.NativeScopeId!);
                            if (permissionWarnings.Count == 0)
                                _permissionWarnings.Remove(account.Id);
                        }
                        if (_forumWarnings.TryGetValue(account.Id, out var forumWarnings))
                        {
                            foreach (var key in forumWarnings.Keys.ToArray())
                            {
                                if (exact is null
                                        ? key.StartsWith(prefix, StringComparison.Ordinal)
                                        : key == exact)
                                    changed |= forumWarnings.Remove(key);
                            }
                            if (forumWarnings.Count == 0)
                                _forumWarnings.Remove(account.Id);
                        }
                        if (_forumTargetKeys.TryGetValue(account.Id, out var targetKeys))
                        {
                            foreach (var key in targetKeys.ToArray())
                                if (exact is null
                                        ? key.StartsWith(prefix, StringComparison.Ordinal)
                                        : key == exact)
                                    targetKeys.Remove(key);
                            if (targetKeys.Count == 0)
                                _forumTargetKeys.Remove(account.Id);
                        }
                        warning = RuntimeWarningLocked(account.Id);
                        ready = _running.TryGetValue(account.Id, out var running)
                                && running.Ready;
                    }
                    finally { _gate.Release(); }
                    if (changed)
                        await WriteStatusAsync(account, ready ? "ready" : "starting",
                            null, null, warning, CancellationToken.None);
                    break;
                }
            case "attachment_capability":
                {
                    if (!value.TryGetProperty("available", out var availableValue)
                        || availableValue.ValueKind is not (
                            JsonValueKind.True or JsonValueKind.False)) break;
                    string? warning;
                    bool ready;
                    await _gate.WaitAsync();
                    try
                    {
                        if (availableValue.GetBoolean())
                            _attachmentWarnings.Remove(account.Id);
                        else
                            _attachmentWarnings[account.Id] =
                                "Cloak encrypted attachments are unavailable: " +
                                (ReadOptionalError(value)
                                 ?? "the bot REST lane could not be opened.");
                        warning = RuntimeWarningLocked(account.Id);
                        ready = _running.TryGetValue(account.Id, out var running)
                                && running.Ready;
                    }
                    finally { _gate.Release(); }
                    await WriteStatusAsync(account, ready ? "ready" : "starting",
                        null, null, warning, CancellationToken.None);
                    break;
                }
            case "voice_utterance":
                try
                {
                    if (!voiceIngress.TryEnqueue(account, CloakVoiceUtterance.Parse(value)))
                        logger.LogWarning(
                            "Cloak voice ingress is full; dropped utterance for account {AccountId}",
                            account.Id);
                }
                catch (ChannelProtocolException exception)
                {
                    if (value.TryGetProperty("audioPath", out var audioPath)
                        && audioPath.ValueKind == JsonValueKind.String)
                        voiceIngress.DeleteIfOwned(account.Id, audioPath.GetString()!);
                    logger.LogWarning(exception,
                        "Cloak returned an invalid voice utterance for account {AccountId}",
                        account.Id);
                }
                break;
            case "dropped":
                {
                    var reason = value.TryGetProperty("reason", out var reasonValue)
                                 && reasonValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(reasonValue.GetString()!, 100)
                        : "invalid_inbound";
                    var eventKey = value.TryGetProperty("eventKey", out var keyValue)
                                   && keyValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(keyValue.GetString()!, 500)
                        : "(unknown)";
                    logger.LogWarning(
                        "Cloak dropped inbound event {EventKey} for account {AccountId}: {Reason}",
                        eventKey, account.Id, reason);
                    break;
                }
            case "forum_poll":
                {
                    var scopeId = value.TryGetProperty("scopeId", out var scopeValue)
                                  && scopeValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(scopeValue.GetString()!, 500)
                        : "(unknown)";
                    var conversationId = value.TryGetProperty(
                                             "conversationId", out var conversationValue)
                                         && conversationValue.ValueKind == JsonValueKind.String
                        ? CloakBridgeLauncher.Bound(conversationValue.GetString()!, 500)
                        : "(unknown)";
                    var targetKey = $"{scopeId}\n{conversationId}";
                    var pollError = ReadOptionalError(value);
                    string? warning;
                    bool ready;
                    await _gate.WaitAsync();
                    try
                    {
                        if (!_forumTargetKeys.TryGetValue(account.Id, out var targetKeys)
                            || !targetKeys.Contains(targetKey)) return;
                        if (!_forumWarnings.TryGetValue(account.Id, out var warnings))
                            _forumWarnings[account.Id] = warnings = [];
                        if (pollError is null) warnings.Remove(targetKey);
                        else warnings[targetKey] = $"Cloak forum recovery failed: {pollError}";
                        warning = RuntimeWarningLocked(account.Id);
                        ready = _running.TryGetValue(account.Id, out var running)
                                && running.Ready;
                    }
                    finally { _gate.Release(); }
                    await WriteStatusAsync(account, ready ? "ready" : "error",
                        null, null, warning, CancellationToken.None);
                    if (pollError is not null)
                        logger.LogWarning(
                            "Cloak forum polling failed for {ScopeId}/{ConversationId} " +
                            "on account {AccountId}: {Error}",
                            scopeId, conversationId, account.Id, pollError);
                    else
                    {
                        var postCount = value.TryGetProperty(
                                            "postCount", out var postCountValue)
                                        && postCountValue.TryGetInt32(out var posts)
                            ? posts : 0;
                        var recoveredCount = value.TryGetProperty(
                                                 "recoveredCount", out var recoveredValue)
                                             && recoveredValue.TryGetInt32(out var recovered)
                            ? recovered : 0;
                        logger.LogInformation(
                            "Cloak forum polling inspected {PostCount} posts and " +
                            "recovered {RecoveredCount} messages for " +
                            "{ScopeId}/{ConversationId} on account {AccountId}",
                            postCount, recoveredCount, scopeId, conversationId, account.Id);
                    }
                    break;
                }
            case "send_rejected":
                if (ReadRejection(value) is { } rejection)
                    await outbox.ApplyRejectionAsync(
                        account, rejection.DeliveryId, rejection.Code, rejection.Error,
                        "best_effort", CancellationToken.None);
                break;
            case "lifecycle":
                {
                    var status = value.TryGetProperty("status", out var statusValue)
                        ? statusValue.GetString() : null;
                    if (status is "reconnecting" or "disconnected")
                    {
                        await _gate.WaitAsync();
                        try
                        {
                            if (_running.TryGetValue(account.Id, out var running))
                                _running[account.Id] = running with { Ready = false };
                        }
                        finally { _gate.Release(); }
                        await WriteStatusAsync(account,
                            status == "reconnecting" ? "reconnecting" : "error",
                            null, null,
                            status == "disconnected" ? ReadOptionalError(value) : null,
                            CancellationToken.None);
                    }
                    else if (status == "ready")
                    {
                        string? warning;
                        await _gate.WaitAsync();
                        try
                        {
                            if (_running.TryGetValue(account.Id, out var running))
                                _running[account.Id] = running with { Ready = true };
                            warning = RuntimeWarningLocked(account.Id);
                        }
                        finally { _gate.Release(); }
                        await WriteStatusAsync(account, "ready", null, null, warning,
                            CancellationToken.None);
                    }
                    break;
                }
            case "fatal":
                {
                    await _gate.WaitAsync();
                    try
                    {
                        if (_running.TryGetValue(account.Id, out var running))
                            _running[account.Id] = running with { Ready = false };
                    }
                    finally { _gate.Release(); }
                    var category = CloakBridgeLauncher.ReadFatalCategory(value);
                    await WriteStatusAsync(account, "error", null, null,
                        ReadOptionalError(value) ?? "Cloak adapter failed.",
                        CancellationToken.None);
                    if (category == "credentials_rejected")
                    {
                        if (await MarkAuthenticationInvalidAsync(
                                account, revision, CancellationToken.None))
                        {
                            // The revoked token can never recover, but the identity
                            // and conversation keystore must survive reauthentication.
                            credentials.ClearToken(account);
                        }
                    }
                    break;
                }
            case "error":
                {
                    bool ready;
                    await _gate.WaitAsync();
                    try
                    {
                        ready = _running.TryGetValue(account.Id, out var running)
                                && running.Ready;
                    }
                    finally { _gate.Release(); }
                    await WriteStatusAsync(account, ready ? "ready" : "error", null, null,
                        ReadOptionalError(value) ?? "Cloak adapter reported an error.",
                        CancellationToken.None);
                    break;
                }
        }
    }

    private async Task<Dictionary<Guid, CloakRuntimeAccount>> ReadDesiredAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, type, configuration::text, revision
            FROM channel_accounts
            WHERE type = 'cloak' AND enabled
              AND authentication_state = 'authenticated';
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<Guid, CloakRuntimeAccount>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var context = new ChannelAccountContext(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                ChannelConfiguration.Parse(reader.GetString(3)));
            result.Add(context.Id, new(context, reader.GetInt64(4),
                CloakAccountConfiguration.Parse(context.Configuration)));
        }
        return result;
    }

    private async Task<Dictionary<Guid, IReadOnlyList<CloakForumTarget>>>
        ReadForumTargetsAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT b.account_id, b.native_scope_id, b.native_conversation_id
            FROM channel_accounts a
            INNER JOIN channel_bindings b
              ON b.account_id=a.id AND b.owner_user_id=a.owner_user_id
            WHERE a.type='cloak' AND a.enabled
              AND a.authentication_state='authenticated'
              AND b.enabled AND b.native_available AND b.channel_mode='text'
              AND b.conversation_kind='group'
              AND b.routing_mode='subconversation'
              AND b.native_scope_id IS NOT NULL
              AND b.native_thread_id IS NULL
            ORDER BY b.account_id, b.native_scope_id, b.native_conversation_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var mutable = new Dictionary<Guid, List<CloakForumTarget>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var accountId = reader.GetGuid(0);
            if (!mutable.TryGetValue(accountId, out var targets))
                mutable.Add(accountId, targets = []);
            targets.Add(new(reader.GetString(1), reader.GetString(2)));
        }
        return mutable.ToDictionary(
            item => item.Key,
            item => (IReadOnlyList<CloakForumTarget>)item.Value.AsReadOnly());
    }

    private async Task<Dictionary<Guid, CloakVoiceConfiguration>>
        ReadVoiceConfigurationsAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.id, a.voice_follow_target_user_id,
                   b.native_scope_id, b.native_conversation_id,
                   COALESCE(ARRAY(
                       SELECT u.native_user_id
                       FROM channel_allowed_users u
                       WHERE u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
                         AND u.enabled
                       ORDER BY u.native_user_id
                   ), ARRAY[]::text[])
            FROM channel_accounts a
            LEFT JOIN channel_bindings b
              ON b.account_id=a.id AND b.owner_user_id=a.owner_user_id
             AND b.enabled AND b.native_available AND b.channel_mode='voice'
             AND b.conversation_kind='group' AND b.routing_mode='single'
             AND b.native_scope_id IS NOT NULL AND b.native_thread_id IS NULL
            WHERE a.type='cloak' AND a.enabled
              AND a.authentication_state='authenticated'
            ORDER BY a.id, b.native_scope_id, b.native_conversation_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var mutable = new Dictionary<Guid,
            (string? FollowUserId, List<CloakVoiceTargetConfiguration> Targets)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var accountId = reader.GetGuid(0);
            if (!mutable.TryGetValue(accountId, out var item))
            {
                item = (reader.IsDBNull(1) ? null : reader.GetString(1), []);
                mutable.Add(accountId, item);
            }
            if (!reader.IsDBNull(2) && !reader.IsDBNull(3))
                item.Targets.Add(new(reader.GetString(2), reader.GetString(3),
                    reader.GetFieldValue<string[]>(4)));
        }
        return mutable.ToDictionary(
            item => item.Key,
            item => new CloakVoiceConfiguration(
                item.Value.FollowUserId, item.Value.Targets.AsReadOnly()));
    }

    private async Task WriteStatusAsync(
        ChannelAccountContext account,
        string status,
        string? botId,
        string? displayName,
        string? error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO channel_account_runtime (
                account_id, owner_user_id, status, bot_id, bot_display_name,
                last_error, connected_at)
            VALUES (
                @account_id, @owner_user_id, @status, @bot_id, @display_name,
                @error, CASE WHEN @status = 'ready' THEN clock_timestamp() ELSE NULL END)
            ON CONFLICT (account_id, owner_user_id) DO UPDATE
            SET status = EXCLUDED.status,
                bot_id = COALESCE(EXCLUDED.bot_id, channel_account_runtime.bot_id),
                bot_display_name = COALESCE(
                    EXCLUDED.bot_display_name, channel_account_runtime.bot_display_name),
                last_error = EXCLUDED.last_error,
                connected_at = CASE WHEN EXCLUDED.status = 'ready'
                    THEN COALESCE(channel_account_runtime.connected_at, clock_timestamp())
                    ELSE channel_account_runtime.connected_at END,
                updated_at = clock_timestamp();
            """;
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("account_id", account.Id);
            command.Parameters.AddWithValue("owner_user_id", account.OwnerUserId);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.Add("bot_id", NpgsqlDbType.Text).Value =
                (object?)botId ?? DBNull.Value;
            command.Parameters.Add("display_name", NpgsqlDbType.Text).Value =
                (object?)displayName ?? DBNull.Value;
            command.Parameters.Add("error", NpgsqlDbType.Text).Value =
                (object?)error ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "23503")
        {
            // Account deletion racing a late bridge event is expected.
        }
    }

    private static string SafeError(Exception exception) =>
        CloakBridgeLauncher.Bound(exception.Message, 1_000);

    private static string? ReadOptionalError(JsonElement value) =>
        value.TryGetProperty("error", out var error)
        && error.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(error.GetString()!, 1_000) : null;

    private static CloakRejection? ReadRejection(JsonElement value)
    {
        if (!value.TryGetProperty("deliveryId", out var idValue)
            || idValue.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idValue.GetString(), out var deliveryId)) return null;
        int? code = value.TryGetProperty("code", out var codeValue)
                    && codeValue.TryGetInt32(out var parsed) ? parsed : null;
        var error = ReadOptionalError(value) ?? "Cloak rejected the send.";
        return new(deliveryId, code, error);
    }

    internal static bool TryReadPermissions(
        JsonElement value,
        out string? serverId,
        out bool viewText,
        out bool messageSend,
        out bool embedLink,
        out bool uploadFile,
        out bool sendInThread,
        out bool reactionAdd,
        out bool messageReadHistory,
        out bool commands,
        out bool voiceConnect,
        out bool voiceListen,
        out bool voiceSpeak)
    {
        serverId = null;
        viewText = false;
        messageSend = false;
        embedLink = false;
        uploadFile = false;
        sendInThread = false;
        reactionAdd = false;
        messageReadHistory = false;
        commands = false;
        voiceConnect = false;
        voiceListen = false;
        voiceSpeak = false;
        if (!value.TryGetProperty("serverId", out var server)
            || server.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(server.GetString())
            || server.GetString()!.Length > 500
            || !value.TryGetProperty("viewText", out var view)
            || view.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("messageSend", out var send)
            || send.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("embedLink", out var embed)
            || embed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("uploadFile", out var upload)
            || upload.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("sendInThread", out var threadSend)
            || threadSend.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("reactionAdd", out var react)
            || react.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("messageReadHistory", out var history)
            || history.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("commands", out var commandUse)
            || commandUse.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("voiceConnect", out var voice)
            || voice.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("voiceListen", out var listen)
            || listen.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("voiceSpeak", out var speak)
            || speak.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        serverId = server.GetString();
        viewText = view.GetBoolean();
        messageSend = send.GetBoolean();
        embedLink = embed.GetBoolean();
        uploadFile = upload.GetBoolean();
        sendInThread = threadSend.GetBoolean();
        reactionAdd = react.GetBoolean();
        messageReadHistory = history.GetBoolean();
        commands = commandUse.GetBoolean();
        voiceConnect = voice.GetBoolean();
        voiceListen = listen.GetBoolean();
        voiceSpeak = speak.GetBoolean();
        return true;
    }

    private string? RuntimeWarningLocked(Guid accountId)
    {
        if (_permissionWarnings.TryGetValue(accountId, out var permissionWarnings)
            && permissionWarnings.Count > 0)
            return permissionWarnings.OrderBy(
                item => item.Key, StringComparer.Ordinal).First().Value;
        if (_attachmentWarnings.TryGetValue(accountId, out var attachmentWarning))
            return attachmentWarning;
        return _forumWarnings.TryGetValue(accountId, out var forumWarnings)
               && forumWarnings.Count > 0
            ? forumWarnings.OrderBy(
                item => item.Key, StringComparer.Ordinal).First().Value
            : null;
    }

    private bool PruneForumWarningsLocked(
        Guid accountId,
        IReadOnlySet<string> targetKeys)
    {
        if (!_forumWarnings.TryGetValue(accountId, out var warnings)) return false;
        var changed = false;
        foreach (var key in warnings.Keys.ToArray())
            if (!targetKeys.Contains(key)) changed |= warnings.Remove(key);
        if (warnings.Count == 0) _forumWarnings.Remove(accountId);
        return changed;
    }

    private async Task MarkStoppedAsync(Guid accountId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_account_runtime
            SET status='stopped', last_error=NULL, updated_at=clock_timestamp()
            WHERE account_id=@account_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MarkExitedAsync(Guid accountId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_account_runtime
            SET status='error',
                last_error=CASE
                    WHEN status='error' AND last_error IS NOT NULL THEN last_error
                    ELSE 'Cloak adapter process exited; restart is scheduled.'
                END,
                updated_at=clock_timestamp()
            WHERE account_id=@account_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", accountId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<bool> MarkAuthenticationInvalidAsync(
        ChannelAccountContext account,
        long revision,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_accounts
            SET authentication_state='invalid', enabled=FALSE,
                revision=revision+1, updated_at=clock_timestamp()
            WHERE id=@account_id AND owner_user_id=@owner_user_id
              AND revision=@revision
              AND authentication_state='authenticated';
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", account.Id);
        command.Parameters.AddWithValue("owner_user_id", account.OwnerUserId);
        command.Parameters.AddWithValue("revision", revision);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (changed) wakeSignal.Signal();
        return changed;
    }

    private void ScheduleRetryLocked(Guid accountId, long revision)
    {
        _retries.TryGetValue(accountId, out var current);
        var next = CalculateRetry(
            accountId, revision, current?.Revision, current?.AttemptCount ?? 0);
        _retries[accountId] = new(revision, next.AttemptCount,
            DateTime.UtcNow.Add(next.Delay));
    }

    internal static (int AttemptCount, TimeSpan Delay) CalculateRetry(
        Guid accountId,
        long revision,
        long? currentRevision,
        int currentAttemptCount)
    {
        var count = 1;
        if (currentRevision == revision && currentAttemptCount > 0)
            count = currentAttemptCount >= 8 ? 8 : currentAttemptCount + 1;
        var baselineSeconds = Math.Min(300, 1 << Math.Min(count, 8));
        var jitter = 0.8 + (uint)accountId.GetHashCode() % 401 / 1_000d;
        return (count, TimeSpan.FromSeconds(baselineSeconds * jitter));
    }

    private sealed record RunningAccount(
        Guid AccountId,
        long Revision,
        CloakBridgeProcess Process,
        bool Ready);

    private sealed record RetryState(
        long Revision,
        int AttemptCount,
        DateTime NextAttemptAt);

    private sealed record CloakRejection(Guid DeliveryId, int? Code, string Error);
}
