using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal sealed record CloakAccountConfiguration(
    string? GatewayUrl,
    string? RestUrl,
    string? LivekitUrl,
    bool AllowInsecure)
{
    internal static CloakAccountConfiguration Parse(JsonElement configuration)
    {
        var allowInsecure = configuration.TryGetProperty("allowInsecure", out var insecure)
                            && insecure.GetBoolean();
        var gatewayUrl = ReadEndpoint(configuration, "gatewayUrl", "gateway", "wss", "ws",
            insecureAllowed: _ => allowInsecure);
        var restUrl = ReadEndpoint(configuration, "restUrl", "REST", "https", "http",
            insecureAllowed: uri => uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                                    || uri.Host == "127.0.0.1"
                                    || uri.Host is "::1" or "[::1]",
            rejectQuery: true,
            trimTrailingSlash: true);
        var livekitUrl = ReadEndpoint(configuration, "livekitUrl", "LiveKit", "wss", "ws",
            insecureAllowed: _ => allowInsecure);
        if (gatewayUrl is not null && restUrl is null)
            throw new ChannelProtocolException(
                "A self-hosted Cloak gateway requires its explicit REST URL.");
        return new(gatewayUrl, restUrl, livekitUrl, allowInsecure);
    }

    private static string? ReadEndpoint(
        JsonElement configuration,
        string propertyName,
        string label,
        string secureScheme,
        string insecureScheme,
        Func<Uri, bool> insecureAllowed,
        bool rejectQuery = false,
        bool trimTrailingSlash = false)
    {
        if (!configuration.TryGetProperty(propertyName, out var property)
            || property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(property.GetString(), UriKind.Absolute, out var uri)
            || uri.Scheme != secureScheme
                && (uri.Scheme != insecureScheme || !insecureAllowed(uri))
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || rejectQuery && !string.IsNullOrEmpty(uri.Query)
            || uri.AbsoluteUri.Length > 2_048)
            throw new ChannelProtocolException(
                $"Cloak {label} URL is invalid or insecure.");
        return trimTrailingSlash ? uri.AbsoluteUri.TrimEnd('/') : uri.AbsoluteUri;
    }
}

internal sealed record CloakBridgeIdentity(string BotId, string DisplayName);

internal sealed class CloakAuthenticationRejectedException(string message)
    : Exception(message);

/// <summary>
/// What one Cloak attachment download costs the server's memory. SDK 0.7.1 (vendor code, not patched) reads the whole
/// encrypted body, copies it and decrypts it into a third buffer, so the bridge's peak above idle is at most 32 MiB plus
/// 6.2 times the file (measured at 1, 25, 64, 128 and 256 MiB). A Cloak
/// reference states no size, so any download may be a file at the ceiling: about 1.58 GiB. Core's copy and the spool
/// follow that peak, once the bridge has collected its buffers, and cost less.
/// </summary>
internal static class CloakDownloadMemory
{
    internal const long PeakBytes = 32L * 1024 * 1024 + 31 * AttachmentLimits.MediaCeilingBytes / 5;
    // About 284 MiB: two downloads take turns, as does one beside a view of a file over about 228 MiB.
    internal static readonly long Weight = MediaMemoryGate.WeightOfCost(PeakBytes);
}

/// <summary>
/// The one authority for what a Cloak delivery may carry. Cloak's real per-file and storage
/// limits are the bot owner's subscription tier, which neither SDK 0.7.1 nor any API states in
/// advance (the server reports them only in a 413), so these stay conservative. The bridge
/// receives them at startup and enforces exactly these values at its boundary, and a 413 that a
/// smaller tier returns still degrades to a text-only delivery in the bridge.
/// </summary>
internal static class CloakOutboundAttachmentLimits
{
    internal const int MaxFiles = 8;
    internal const long MaxFileBytes = 10 * 1024 * 1024;
    internal const long MaxTotalBytes = 25 * 1024 * 1024;

    /// <summary>
    /// Keeps, in order, every attachment that still fits; the rest are reported by name with
    /// the limit that excluded them instead of failing the whole delivery.
    /// </summary>
    internal static (IReadOnlyList<ChannelAttachmentUpload> Included, IReadOnlyList<ChannelSkippedAttachment> Skipped)
        Partition(IReadOnlyList<ChannelAttachmentUpload> attachments)
    {
        var included = new List<ChannelAttachmentUpload>();
        var skipped = new List<ChannelSkippedAttachment>();
        long includedBytes = 0;
        foreach (var attachment in attachments)
        {
            var reason = attachment.ByteLength > MaxFileBytes ? ChannelSkippedAttachment.FileSize
                : included.Count >= MaxFiles ? ChannelSkippedAttachment.FileCount
                : includedBytes + attachment.ByteLength > MaxTotalBytes ? ChannelSkippedAttachment.TotalSize
                : null;
            if (reason is null)
            {
                included.Add(attachment);
                includedBytes += attachment.ByteLength;
            }
            else skipped.Add(new(attachment.FileName, attachment.ByteLength, reason));
        }
        return (included, skipped);
    }
}

internal sealed class CloakAdapterSettings
{
    internal string StatePath { get; }
    internal string NodeExecutablePath { get; }
    internal string SupervisorExecutablePath { get; }
    internal string BridgeScriptPath { get; }
    internal string MediaRootPath { get; }
    internal TimeSpan AuthenticationTimeout { get; }
    // How voice decides a speaker has finished; docs/channels.md, "Voice turn detection".
    internal string VoiceTurnDetection { get; }
    // Resolve stable lifetime capability once. No configuration/test override:
    // namespace-init death, not an arbitrary host exit, fences prior owners.
    internal bool ManagedProcessLifetimeSupported { get; } = OperatingSystem.IsLinux() && Environment.ProcessId == 1;

    internal void RequireManagedProcessLifetime()
    {
        if (!ManagedProcessLifetimeSupported)
            throw new ChannelAuthenticationUnavailableException("Managed Cloak requires the Linux server process as PID 1 in its supported container namespace; no account lifecycle mutation or launch was admitted.");
    }

    public CloakAdapterSettings(IConfiguration configuration)
    {
        StatePath = FullPath(configuration["Channels:Cloak:StatePath"]
                             ?? "/var/lib/harness/channels/cloak", "state path");
        NodeExecutablePath = configuration["Channels:Cloak:NodeExecutablePath"] ?? "node";
        SupervisorExecutablePath = FullPath(configuration["Channels:Cloak:SupervisorExecutablePath"]
            ?? "/usr/local/bin/harness-cloak-supervisor", "supervisor executable path");
        BridgeScriptPath = FullPath(configuration["Channels:Cloak:BridgeScriptPath"]
                                    ?? Path.Combine(AppContext.BaseDirectory,
                                        "CloakAdapter", "bridge.mjs"), "bridge script path");
        MediaRootPath = FullPath(configuration["Channels:Cloak:MediaRootPath"]
                                 ?? "/tmp/harness-cloak-voice", "media root path");
        AuthenticationTimeout = TimeSpan.FromSeconds(ReadInt(
            configuration["Channels:Cloak:AuthenticationTimeoutSeconds"], 45, 5, 300));
        VoiceTurnDetection = configuration["Channels:Cloak:VoiceTurnDetection"] ?? "live";
        if (VoiceTurnDetection is not ("live" or "shadow" or "off"))
            throw new InvalidOperationException("Channels:Cloak:VoiceTurnDetection must be live, shadow or off.");
    }

    private static string FullPath(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Cloak {label} is missing.");
        return Path.GetFullPath(value);
    }

    private static int ReadInt(string? value, int fallback, int minimum, int maximum) =>
        value is null ? fallback
        : int.TryParse(value, out var parsed) && parsed >= minimum && parsed <= maximum
            ? parsed
            : throw new InvalidOperationException(
                $"Cloak authentication timeout must be from {minimum} to {maximum} seconds.");
}

internal sealed record CloakStoredIdentity(string BotId, string DisplayName);

internal sealed class CloakCredentialStore(CloakAdapterSettings settings)
{
    private const string TokenFileName = "token";
    private const string IdentityFileName = "identity.json";
    private const string KeystoreFileName = "keys.json";
    private readonly Action<string, bool> _synchronizeDirectory =
        (path, noFollow) => LinuxDirectoryDurability.Synchronize(path, "Cloak account directory", noFollow);
    private readonly Action<string, string> _publishFile =
        (source, target) => File.Move(source, target, overwrite: true);
    private readonly Action<string> _removeFile = File.Delete;

    // The fallible filesystem boundary remains owned by this store. Tests can
    // hold/fail publication or cleanup without replacing account authority.
    internal CloakCredentialStore(CloakAdapterSettings settings, Action<string, bool> synchronizeDirectory,
        Action<string, string> publishFile, Action<string> removeFile) : this(settings)
    {
        _synchronizeDirectory = synchronizeDirectory ?? throw new ArgumentNullException(nameof(synchronizeDirectory));
        _publishFile = publishFile ?? throw new ArgumentNullException(nameof(publishFile));
        _removeFile = removeFile ?? throw new ArgumentNullException(nameof(removeFile));
    }

    internal string KeystorePath(ChannelAccountContext account) =>
        Path.Combine(AccountDirectory(account), KeystoreFileName);

    internal string PrepareKeystorePath(ChannelAccountContext account)
    {
        settings.RequireManagedProcessLifetime();
        try { return Path.Combine(EnsureAccountDirectory(account), KeystoreFileName); }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak account state is unavailable.", exception);
        }
    }

    internal async Task<string?> ReadTokenAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = Path.Combine(AccountDirectory(account), TokenFileName);
            await using var stream = OpenIfPresent(path);
            if (stream is null) return null;
            if (stream.Length is <= 0 or > 8_192)
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak credential has an invalid size.");
            await using var bounded = new BoundedReadStream(stream, 8192,
                () => new ChannelAuthenticationUnavailableException("Stored Cloak credential exceeds its byte limit."), leaveOpen: true);
            using var reader = new StreamReader(bounded, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            var token = await reader.ReadToEndAsync(cancellationToken);
            if (!CloakChannelAdapter.ValidTokenShape(token))
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak credential is corrupt.");
            ConfirmPresentFile(account, stream);
            return token;
        }
        catch (DecoderFallbackException)
        {
            // Decoder diagnostics may include credential bytes. The corruption
            // category is actionable; raw bytes/causes do not cross this boundary.
            throw new ChannelAuthenticationUnavailableException("Stored Cloak credential encoding is corrupt.");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak credential is unavailable.", exception);
        }
    }

    // Absent is "not stored". Opening first and sizing the opened handle leaves no window in
    // which a concurrent ClearToken (runtime credential rejection) turns absence into an error.
    private static FileStream? OpenIfPresent(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4_096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal async Task<CloakStoredIdentity?> ReadIdentityAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(AccountDirectory(account), IdentityFileName);
        try
        {
            await using var stream = OpenIfPresent(path);
            if (stream is null) return null;
            if (stream.Length is <= 0 or > 16_384)
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak identity metadata has an invalid size.");
            await using var bounded = new BoundedReadStream(stream, 16384,
                () => new ChannelAuthenticationUnavailableException("Stored Cloak identity metadata exceeds its byte limit."), leaveOpen: true);
            using var document = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false }, cancellationToken);
            var identity = document.RootElement.Deserialize<CloakStoredIdentity>();
            if (identity is null
                || string.IsNullOrWhiteSpace(identity.BotId)
                || identity.BotId != identity.BotId.Trim()
                || identity.BotId.Length > 500
                || !TextBounds.IsPersistable(identity.BotId)
                || string.IsNullOrWhiteSpace(identity.DisplayName)
                || identity.DisplayName != identity.DisplayName.Trim()
                || identity.DisplayName.Length > 500
                || !TextBounds.IsPersistable(identity.DisplayName))
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak identity metadata is corrupt.");
            ConfirmPresentFile(account, stream);
            return identity;
        }
        catch (JsonException exception)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak identity metadata is corrupt.", exception);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak identity metadata is unavailable.", exception);
        }
    }

    internal async Task WriteAsync(
        ChannelAccountContext account,
        string token,
        CloakBridgeIdentity identity,
        CancellationToken cancellationToken)
    {
        if (!CloakChannelAdapter.ValidTokenShape(token)
            || string.IsNullOrWhiteSpace(identity.BotId) || identity.BotId.Length > 500
            || identity.BotId != identity.BotId.Trim() || !TextBounds.IsPersistable(identity.BotId)
            || string.IsNullOrWhiteSpace(identity.DisplayName) || identity.DisplayName.Length > 500
            || identity.DisplayName != identity.DisplayName.Trim() || !TextBounds.IsPersistable(identity.DisplayName))
            throw new ChannelAuthenticationUnavailableException("Cloak credential/identity metadata is invalid; nothing was stored.");
        try
        {
            var directory = EnsureAccountDirectory(account);
            await AtomicWriteAsync(
                Path.Combine(directory, TokenFileName), token, cancellationToken);
            await AtomicWriteAsync(
                Path.Combine(directory, IdentityFileName),
                JsonSerializer.Serialize(new CloakStoredIdentity(
                    identity.BotId, identity.DisplayName)), cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak account state could not be stored.", exception);
        }
    }

    internal void ClearToken(ChannelAccountContext account)
    {
        settings.RequireManagedProcessLifetime();
        try
        {
            var directory = AccountDirectory(account);
            RequirePrivateDirectory(Path.GetDirectoryName(directory)!);
            RequirePrivateDirectory(directory);
            if (Directory.Exists(directory))
            {
                ConfirmAccountDirectories(account);
                _removeFile(Path.Combine(directory, TokenFileName));
            }
            ConfirmExistingDirectories(account);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak credential could not be cleared.", exception);
        }
    }

    internal void DeleteAccountState(ChannelAccountContext account)
    {
        settings.RequireManagedProcessLifetime();
        try
        {
            var directory = AccountDirectory(account);
            RequirePrivateDirectory(Path.GetDirectoryName(directory)!);
            RequirePrivateDirectory(directory);
            if (Directory.Exists(directory))
            {
                ConfirmAccountDirectories(account);
                Directory.Delete(directory, recursive: true);
            }
            ConfirmExistingDirectories(account);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak account state could not be deleted.", exception);
        }
    }

    private string AccountDirectory(ChannelAccountContext account) =>
        Path.Combine(settings.StatePath, account.StateNamespace.ToString("N"), account.Id.ToString("N"));

    private string EnsureAccountDirectory(ChannelAccountContext account)
    {
        Directory.CreateDirectory(settings.StatePath);
        SetDirectoryMode(settings.StatePath);
        var owner = Path.Combine(settings.StatePath, account.StateNamespace.ToString("N"));
        Directory.CreateDirectory(owner);
        RequirePrivateDirectory(owner);
        SetDirectoryMode(owner);
        var accountDirectory = AccountDirectory(account);
        Directory.CreateDirectory(accountDirectory);
        RequirePrivateDirectory(accountDirectory);
        SetDirectoryMode(accountDirectory);
        ConfirmAccountDirectories(account);
        return accountDirectory;
    }

    private void ConfirmPresentFile(ChannelAccountContext account, FileStream stream)
    {
        if (!OperatingSystem.IsLinux()) return;
        // Inspection may finish a previously visible but unconfirmed rename.
        // It creates no missing state, and readiness follows actual durability.
        RandomAccess.FlushToDisk(stream.SafeFileHandle);
        ConfirmAccountDirectories(account);
    }

    private void ConfirmAccountDirectories(ChannelAccountContext account)
    {
        if (!OperatingSystem.IsLinux()) return;
        SynchronizeDirectory(AccountDirectory(account));
        SynchronizeDirectory(Path.Combine(settings.StatePath, account.StateNamespace.ToString("N")));
        ConfirmConfiguredAncestors();
    }

    private void ConfirmExistingDirectories(ChannelAccountContext account)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = AccountDirectory(account);
        var owner = Path.GetDirectoryName(directory)!;
        if (Directory.Exists(directory)) SynchronizeDirectory(directory);
        if (Directory.Exists(owner)) SynchronizeDirectory(owner);
        if (Directory.Exists(settings.StatePath)) ConfirmConfiguredAncestors();
    }

    private void ConfirmConfiguredAncestors()
    {
        // Stateless confirmation also covers ancestors left visible by an
        // interrupted cold bootstrap. The configured path is trusted; unlike
        // private owner/account entries, its existing symlinks remain supported.
        for (string? directory = Path.TrimEndingDirectorySeparator(settings.StatePath);
             directory is not null; directory = Path.GetDirectoryName(directory))
            SynchronizeDirectory(directory, noFollow: false);
    }

    private static void RequirePrivateDirectory(string path)
    {
        if (OperatingSystem.IsLinux() && new DirectoryInfo(path).LinkTarget is not null)
            throw new IOException("Cloak private account directories must not use symbolic links.");
    }

    private async Task AtomicWriteAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var created = false;
        var published = false;
        Exception? primary = null;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4_096,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            // CreateNew applies this mode atomically at creation (the umask can only remove
            // bits), so no credential byte is ever written to a group- or world-readable file.
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(temporary, options);
            created = true;
            Exception? writeFailure = null;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                await stream.WriteAsync(bytes, cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception exception) { writeFailure = exception; throw; }
            finally
            {
                try { await stream.DisposeAsync(); }
                catch (Exception cleanup) when (writeFailure is not null)
                { throw new AggregateException("Cloak credential write and file close failed.", writeFailure, cleanup); }
            }
            _publishFile(temporary, path);
            published = true;
            SynchronizeDirectory(Path.GetDirectoryName(path)!);
        }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            if (created && !published)
                try
                {
                    _removeFile(temporary);
                    SynchronizeDirectory(Path.GetDirectoryName(path)!);
                }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Cloak credential publication and temporary-file cleanup failed.", primary, cleanup); }
        }
    }

    private void SynchronizeDirectory(string path, bool noFollow = true)
    {
        // Managed mutation already requires Linux PID1. Preserve the existing
        // non-Linux storage-only fixtures and read-only inspection contract.
        if (OperatingSystem.IsLinux()) _synchronizeDirectory(path, noFollow);
    }

    private static void SetDirectoryMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                      UnixFileMode.UserExecute);
    }
}

internal interface IChannelAccountDeletionCapability
{
    Task DeleteAccountStateAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken);
}

internal sealed class CloakChannelAdapter(
    CloakCredentialStore credentials,
    ICloakBridgeLauncher bridge,
    CloakRuntimeControl runtime)
    : IChannelPlugin,
      IChannelInboundTextCapability,
      IChannelOutboundTextCapability,
      IChannelInboundDirectMessagesCapability,
      IChannelOutboundDirectMessagesCapability,
      IChannelInboundGroupMessagesCapability,
      IChannelOutboundGroupMessagesCapability,
      IChannelInboundThreadsCapability,
      IChannelOutboundThreadsCapability,
      IChannelInboundRepliesCapability,
      IChannelOutboundRepliesCapability,
      IChannelInboundMentionsCapability,
      IChannelOutboundMentionsCapability,
      IChannelOutboundRichMessagesCapability,
      IChannelInboundAttachmentsCapability,
      IChannelOutboundAttachmentsCapability,
      IChannelInboundMessageEditsCapability,
      IChannelInboundMessageDeletesCapability,
      IChannelOutboundReactionsCapability,
      IChannelQuestionRetirementCapability,
      IChannelOutageNoticeCapability,
      IChannelOutboundTypingIndicatorsCapability,
      IChannelOutboundPresenceCapability,
      IChannelVoiceControlCapability,
      IChannelHealthCapability,
      IChannelAuthenticationCapability,
      IChannelAuthenticationSuspensionCapability,
      IChannelAccountDeletionCapability,
      IChannelBindingValidationCapability,
      IChannelBindingDiscoveryCapability,
      IChannelDirectoryDiscoveryCapability
{
    internal const string Type = "cloak";
    private const int MaxTokenLength = 8_192;

    public ChannelPluginDescriptor Descriptor { get; } = new(
        Type,
        "Cloak",
        ChannelCapabilities.InboundText |
        ChannelCapabilities.OutboundText |
        ChannelCapabilities.InboundDirectMessages |
        ChannelCapabilities.OutboundDirectMessages |
        ChannelCapabilities.InboundGroupMessages |
        ChannelCapabilities.OutboundGroupMessages |
        ChannelCapabilities.InboundThreads |
        ChannelCapabilities.OutboundThreads |
        ChannelCapabilities.InboundReplies |
        ChannelCapabilities.OutboundReplies |
        ChannelCapabilities.InboundMentions |
        ChannelCapabilities.OutboundMentions |
        ChannelCapabilities.OutboundRichMessages |
        ChannelCapabilities.InboundAttachments |
        ChannelCapabilities.OutboundAttachments |
        ChannelCapabilities.InboundMessageEdits |
        ChannelCapabilities.InboundMessageDeletes |
        ChannelCapabilities.OutboundReactions |
        ChannelCapabilities.OutboundTypingIndicators |
        ChannelCapabilities.OutboundPresence |
        ChannelCapabilities.VoiceControl |
        ChannelCapabilities.Health |
        ChannelCapabilities.Authentication,
        [
            new("gatewayUrl", "Gateway URL", ChannelConfigurationFieldType.String,
                HelpText: "Optional self-hosted Cloak WebSocket URL. Also set its REST URL. Hosted Cloak is used when omitted.",
                MaximumLength: 2_048),
            new("restUrl", "REST URL", ChannelConfigurationFieldType.HttpUrl,
                HelpText: "Required with a self-hosted gateway so attachments and REST credentials stay on that deployment. HTTPS is required except for loopback development.",
                MaximumLength: 2_048),
            new("livekitUrl", "LiveKit URL", ChannelConfigurationFieldType.String,
                HelpText: "Optional LiveKit signaling override. Leave empty for hosted Cloak so each room uses its server-assigned voice region.",
                MaximumLength: 2_048),
            new("allowInsecure", "Allow insecure WebSockets", ChannelConfigurationFieldType.Boolean,
                HelpText: "Local development only. Allows ws:// gateway and LiveKit URLs; bot and media credentials can cross those connections in cleartext."),
            new("token", "Bot token", ChannelConfigurationFieldType.Secret,
                Required: true,
                HelpText: "Shown once by Cloak. Stored write-only in the dedicated channel state volume.",
                MaximumLength: MaxTokenLength)
        ],
        new(
            "A binding connects one Cloak channel or direct message to an agent. Enter the server ID, then choose the channel and the people from Cloak's own lists; Harness detects whether the channel is text, forum or voice. Cloak IDs are lowercase without hyphens: paste them exactly as Cloak shows them.",
            new("Harness display name",
                "Your label for this binding, such as “Team / #support”. It is shown only in Harness and is never sent to Cloak.",
                "Team / #support"),
            new("Allowed Cloak user IDs",
                "The people who can talk to the agent here: one Cloak user ID per line, optionally followed by “ | Name” as your label. Find server members adds them by name. An empty list admits nobody.",
                "cloak-user-id | Alice\nanother-user-id | Bob", Required: false),
            new("Direct message",
                "One 1:1 direct message with the bot. Cloak has no group direct messages.",
                new("Cloak DM ID",
                    "The ID of the direct message conversation (its dmId, which is also the channelId of its messages).",
                    "dmId")),
            new("Server channel",
                "One text, forum or voice channel of a Cloak server. Harness checks the channel and detects its type when you save.",
                new("Cloak channel ID",
                    "Choose the channel under Browse server channels, or paste its ID (not its name). For one thread of a text channel, this is still the text channel.",
                    "channelId"),
                new("Cloak server ID",
                    "The Cloak server's ID, not its name.",
                    "serverId"),
                ThreadId: new("Cloak thread ID",
                    "Only to bind a single thread of a text channel: that thread's ID. Leave empty for a whole text channel, a forum or a voice channel.",
                    "threadId", Required: false),
                Subconversations: new("Forum — one conversation per post",
                    "Every forum post the bot can see gets its own Harness conversation, and the agent answers inside that post.")),
            DiscoverTopology: true));

    public async Task<ChannelBindingTopology> ResolveBindingTopologyAsync(
        ChannelAccountContext account,
        string conversationKind,
        ChannelNativeAddress address,
        CancellationToken cancellationToken)
    {
        if (conversationKind == "direct") return new("single", "text");
        var channel = await runtime.ResolveChannelAsync(account.Id, address, cancellationToken);
        return channel.Topology switch
        {
            "text" => new("single", "text", channel.Name),
            "forum" when address.ThreadId is null => new("subconversation", "text", channel.Name),
            "forum" => throw new ChannelManagementValidationException(
                "A Cloak forum binding uses its parent channel ID and no fixed thread ID."),
            "voice" when address.ThreadId is null => new("single", "voice", channel.Name),
            "voice" => throw new ChannelManagementValidationException(
                "A Cloak voice binding cannot include a thread ID."),
            _ => throw new ChannelManagementValidationException(
                $"Cloak channel type '{channel.TypeName}' is not supported by Harness.")
        };
    }

    public Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken) =>
        runtime.ReadVoiceSessionAsync(account.Id, cancellationToken);

    public Task<ChannelDirectorySnapshot> ReadDirectoryAsync(ChannelAccountContext account, string scopeId, CancellationToken token) =>
        runtime.ReadDirectoryAsync(account.Id, scopeId, token);

    public Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(ChannelAccountContext account, string scopeId,
        string query, string? channelId, CancellationToken token) =>
        runtime.SearchDirectoryUsersAsync(account.Id, scopeId, query, channelId, token);

    public Task<ChannelVoiceSession> JoinVoiceAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken) =>
        runtime.JoinVoiceAsync(account.Id, target, cancellationToken);

    public Task<ChannelVoiceLeave> LeaveVoiceAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget room,
        CancellationToken cancellationToken) =>
        runtime.LeaveVoiceAsync(account.Id, room, cancellationToken);

    public async Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        var token = await credentials.ReadTokenAsync(account, cancellationToken);
        var identity = await credentials.ReadIdentityAsync(account, cancellationToken);
        return token is not null && identity is not null
            ? new(true, identity.DisplayName)
            : new(false);
    }

    public async Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(
        ChannelAccountContext account,
        IReadOnlyDictionary<string, string> supplied,
        CancellationToken cancellationToken)
    {
        runtime.RequireAuthenticationSuspension(account.Id);
        if (!supplied.TryGetValue("token", out var token)
            || !ValidTokenShape(token))
            return new(false);
        var configuration = CloakAccountConfiguration.Parse(account.Configuration);
        var existing = await credentials.ReadIdentityAsync(account, cancellationToken);
        if (existing is not null
            && !string.Equals(NormalizeId(existing.BotId),
                NormalizeId(token.Split('.')[0]), StringComparison.Ordinal))
            throw IdentityMismatch();
        CloakBridgeIdentity identity;
        try
        {
            identity = await bridge.VerifyAsync(
                account, configuration, token, credentials.PrepareKeystorePath(account),
                cancellationToken);
        }
        catch (CloakAuthenticationRejectedException)
        {
            return new(false);
        }
        if (existing is not null
            && !string.Equals(NormalizeId(existing.BotId),
                NormalizeId(identity.BotId), StringComparison.Ordinal))
            throw IdentityMismatch();
        await credentials.WriteAsync(account, token, identity, cancellationToken);
        runtime.Signal();
        return new(true, identity.DisplayName);
    }

    public Task<IAsyncDisposable> BeginAuthenticationSuspensionAsync(ChannelAccountContext account, CancellationToken cancellationToken) =>
        runtime.BeginAuthenticationSuspensionAsync(account.Id, cancellationToken);

    public async Task ClearAuthenticationAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        runtime.RequireAuthenticationSuspension(account.Id);
        // Delete the credential first. Even if runtime bookkeeping is temporarily
        // unavailable, the account fails closed and cannot reconnect.
        credentials.ClearToken(account);
        runtime.Signal();
    }

    public async Task DeleteAccountStateAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        runtime.RequireAuthenticationSuspension(account.Id);
        credentials.DeleteAccountState(account);
        runtime.Signal();
    }

    public ChannelNativeAddress ValidateBindingAddress(
        string conversationKind,
        ChannelNativeAddress address) => ValidateAddress(conversationKind, address);

    public Task SetTypingAsync(
        ChannelAccountContext account,
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken) =>
        runtime.SetTypingAsync(account.Id, indicator, isTyping, cancellationToken);

    public Task SetTurnActivityAsync(
        ChannelAccountContext account,
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (activity.ActiveSubagentCount < 0)
            throw new ChannelProtocolException(
                "Channel activity returned a negative subagent count.");
        return runtime.SetActivityAsync(account.Id, target, activity, cancellationToken);
    }

    public Task RetireQuestionAsync(
        ChannelAccountContext account,
        ChannelQuestionRetirement retirement,
        CancellationToken cancellationToken) =>
        runtime.RetireQuestionAsync(account.Id, retirement, cancellationToken);

    public async Task<ChannelOutageNoticePost> PostOutageNoticeAsync(ChannelAccountContext account, ChannelOutageNoticeTarget target,
        string content, CancellationToken cancellationToken) =>
        (await runtime.OutageNoticeAsync(account.Id, target, content, null, null, cancellationToken))!;

    public Task DeleteOutageNoticeAsync(ChannelAccountContext account, ChannelOutageNoticeTarget target, string nativeMessageId,
        DateTime? sentAt, CancellationToken cancellationToken) =>
        runtime.OutageNoticeAsync(account.Id, target, null, nativeMessageId, sentAt, cancellationToken);

    public Task DownloadAsync(
        ChannelAccountContext account,
        ChannelAttachmentReference attachment,
        Func<long, Stream> openDestination,
        CancellationToken cancellationToken) =>
        runtime.DownloadAttachmentAsync(
            account.Id, attachment, openDestination, cancellationToken);

    public long DownloadMemoryWeight(ChannelAttachmentReference attachment) => CloakDownloadMemory.Weight;

    internal static ChannelNativeAddress ValidateAddress(
        string conversationKind,
        ChannelNativeAddress address)
    {
        address = ChannelManagementValidation.ValidateNativeAddress(address);
        if (conversationKind == "direct"
            && (address.ScopeId is not null || address.ThreadId is not null))
            throw new ChannelManagementValidationException(
                "A Cloak direct-message binding must not include a server or thread ID.");
        if (conversationKind == "group" && address.ScopeId is null)
            throw new ChannelManagementValidationException(
                "A Cloak server-channel binding requires a server ID.");
        return address;
    }

    internal static bool ValidTokenShape(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength || !TextBounds.IsPersistable(token)
            || token != token.Trim() || token.Any(char.IsWhiteSpace)) return false;
        var parts = token.Split('.');
        return parts.Length == 3 && parts.All(part => part.Length is > 0 and <= 4_096);
    }

    private static string NormalizeId(string value) =>
        value.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    private static ChannelAuthenticationUnavailableException IdentityMismatch() => new(
        "This channel account's durable Cloak identity belongs to a different bot. " +
        "Delete the account to intentionally discard its identity and keys.");
}

internal interface ICloakBridgeLauncher
{
    Task CleanupHeldAccountAsync(Guid accountId);
    Task<CloakBridgeIdentity> VerifyAsync(
        ChannelAccountContext account,
        CloakAccountConfiguration configuration,
        string token,
        string keystorePath,
        CancellationToken cancellationToken);

    Task<CloakBridgeProcess> StartAsync(
        ChannelAccountContext account,
        CloakAccountConfiguration configuration,
        string token,
        string keystorePath,
        bool verification,
        Func<JsonElement, Task> onEvent,
        CancellationToken cancellationToken,
        DateTime? nativeObservedAtFloor = null);
}

internal sealed class CloakBridgeLauncher(
    CloakAdapterSettings settings,
    CloakCredentialStore credentials,
    CloakSpoolOwnership spools,
    Lazy<ChannelNativeCommandSet> nativeCommands,
    MediaMemoryGate memory,
    ILogger<CloakBridgeLauncher> logger) : ICloakBridgeLauncher, IAsyncDisposable
{
    private const int MaximumProcesses = 16;

    // The supervisor runs node with the bridge. --expose-gc lets the bridge collect a download's buffers before
    // reporting it, while Core still holds its media lease; the bridge refuses to start without it.
    internal static string[] BridgeArguments(string proofPath, CloakAdapterSettings settings) =>
        [proofPath, settings.NodeExecutablePath, "--expose-gc", settings.BridgeScriptPath];

    private readonly object _ownershipGate = new();
    private readonly Dictionary<Guid, ProcessReservation> _reservations = [];
    private readonly Dictionary<Guid, SemaphoreSlim> _accountStartGates = [];
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _disposeTask;
    private bool _closing;
    internal int ReservationCount { get { lock (_ownershipGate) return _reservations.Count; } }

    private sealed class ProcessReservation(Guid accountId, SemaphoreSlim startGate)
    {
        internal Guid AccountId { get; } = accountId;
        internal SemaphoreSlim StartGate { get; } = startGate;
        internal CloakBridgeProcess? Process { get; set; }
        internal CloakSettlementFile? Proof { get; set; }
        internal bool CleanupHeld { get; set; }
        internal TaskCompletionSource StartupSettled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void ReleaseReservation(Guid id, Guid accountId)
    {
        lock (_ownershipGate)
        {
            _reservations.Remove(id);
            if (!_reservations.Values.Any(value => value.AccountId == accountId)) _accountStartGates.Remove(accountId);
        }
    }

    public async Task CleanupHeldAccountAsync(Guid accountId)
    {
        settings.RequireManagedProcessLifetime();
        CloakBridgeProcess[] held;
        lock (_ownershipGate) held = _reservations.Values.Where(reservation =>
                reservation.AccountId == accountId && reservation.CleanupHeld && reservation.Process is not null)
            .Select(reservation => reservation.Process!).ToArray();
        foreach (var process in held) await process.DisposeAsync();
        ProcessReservation[] artifacts;
        lock (_ownershipGate) artifacts = _reservations.Values.Where(reservation =>
            reservation.AccountId == accountId && reservation.CleanupHeld && reservation.Process is null).ToArray();
        foreach (var artifact in artifacts)
        {
            artifact.Proof?.Dispose();
            Guid[] ids;
            lock (_ownershipGate)
                ids = _reservations.Where(pair => ReferenceEquals(pair.Value, artifact)).Select(pair => pair.Key).ToArray();
            foreach (var id in ids) ReleaseReservation(id, accountId);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_ownershipGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _closing = true;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            _ = DisposeOwnedAsync(completion, _reservations.Values.ToArray());
            return new(_disposeTask);
        }
    }

    private async Task DisposeOwnedAsync(TaskCompletionSource completion, ProcessReservation[] reservations)
    {
        try
        {
            _shutdown.Cancel();
            await Task.WhenAll(reservations.Select(reservation => reservation.StartupSettled.Task));
            await Task.WhenAll(reservations.Where(reservation => reservation.Process is not null)
                .Select(reservation => reservation.Process!.DisposeAsync().AsTask()));
            foreach (var reservation in reservations.Where(reservation => reservation.Process is null)) reservation.Proof?.Dispose();
            _shutdown.Dispose();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            lock (_ownershipGate) _disposeTask = null;
            completion.TrySetException(exception);
        }
    }
    public async Task<CloakBridgeIdentity> VerifyAsync(
        ChannelAccountContext account,
        CloakAccountConfiguration configuration,
        string token,
        string keystorePath,
        CancellationToken cancellationToken)
    {
        settings.RequireManagedProcessLifetime();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.AuthenticationTimeout);
        var ready = new TaskCompletionSource<CloakBridgeIdentity>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = await StartAsync(
            account, configuration, token, keystorePath, verification: true, value =>
            {
                var type = value.TryGetProperty("type", out var typeValue)
                    ? typeValue.GetString() : null;
                if (type == "ready")
                {
                    try { ready.TrySetResult(ReadIdentity(value)); }
                    catch (ChannelProtocolException exception)
                    {
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(
                                "Cloak returned invalid authentication identity for account {AccountId}",
                                account.Id);
                        ready.TrySetException(exception);
                    }
                }
                else if (type == "fatal")
                {
                    var error = ReadError(value);
                    if (ReadFatalCategory(value) == "credentials_rejected")
                    {
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "Cloak rejected authentication for account {AccountId}",
                                account.Id);
                        ready.TrySetException(new CloakAuthenticationRejectedException(error));
                    }
                    else
                    {
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(
                                "Cloak authentication failed for account {AccountId}: {Error}",
                                account.Id, error);
                        ready.TrySetException(new ChannelAuthenticationUnavailableException(error));
                    }
                }
                return Task.CompletedTask;
            }, timeout.Token);
        try
        {
            return await WaitForVerdictAsync(ready.Task, process.OutputEnded, timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak authentication timed out.", exception);
        }
    }

    // A bridge that has stopped reports no verdict later, so its end is an answer too, not a wait for the deadline.
    // Its last line is handled before its output ends, so a verdict it did give is always seen first.
    internal static async Task<CloakBridgeIdentity> WaitForVerdictAsync(Task<CloakBridgeIdentity> verdict, Task outputEnded,
        CancellationToken cancellationToken)
    {
        await Task.WhenAny(verdict, outputEnded).WaitAsync(cancellationToken);
        if (!verdict.IsCompleted)
            throw new ChannelAuthenticationUnavailableException("The Cloak bridge stopped before it could verify the bot token.");
        return await verdict;
    }

    public async Task<CloakBridgeProcess> StartAsync(
        ChannelAccountContext account,
        CloakAccountConfiguration configuration,
        string token,
        string keystorePath,
        bool verification,
        Func<JsonElement, Task> onEvent,
        CancellationToken cancellationToken,
        DateTime? nativeObservedAtFloor = null)
    {
        settings.RequireManagedProcessLifetime();
        CancellationTokenSource startupCancellation;
        lock (_ownershipGate)
        {
            if (_closing) throw new ChannelAuthenticationUnavailableException("Cloak launch admission is closed; no process was spawned.");
            startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        }
        using var startupLifetime = startupCancellation;
        cancellationToken = startupCancellation.Token;
        if (!verification && spools.IsAccountClosed(account.Id))
            throw new ChannelAuthenticationUnavailableException("Cloak server spool cleanup is held; runtime startup is blocked until its consumers and artifacts settle.");
        if (!File.Exists(settings.BridgeScriptPath))
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak adapter bridge is not installed.");
        await CleanupHeldAccountAsync(account.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(keystorePath)!);
        var mediaRoot = Path.Combine(settings.MediaRootPath, account.Id.ToString("N"));
        Directory.CreateDirectory(mediaRoot);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(mediaRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var start = new ProcessStartInfo
        {
            FileName = settings.SupervisorExecutablePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var reservationId = Guid.NewGuid();
        ProcessReservation reservation;
        lock (_ownershipGate)
        {
            if (_closing || _reservations.Count >= MaximumProcesses
                || _reservations.Values.Count(value => value.AccountId == account.Id) >= 2)
                throw new ChannelAuthenticationUnavailableException(
                    "Cloak process admission is closed or exhausted (16 globally, two per account including verification and cleanup-held processes); no process was spawned.");
            if (!_accountStartGates.TryGetValue(account.Id, out var startGate))
                _accountStartGates[account.Id] = startGate = new(1, 1);
            reservation = new(account.Id, startGate);
            _reservations.Add(reservationId, reservation);
        }
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        CloakBridgeProcess? bridgeProcess = null;
        var startupEntered = false;
        try
        {
            await reservation.StartGate.WaitAsync(cancellationToken);
            startupEntered = true;
            await CleanupHeldAccountAsync(account.Id);
            bool anotherOwner;
            lock (_ownershipGate) anotherOwner = _reservations.Any(pair => pair.Key != reservationId
                && pair.Value.AccountId == account.Id && pair.Value.Process is not null);
            // Credential verification is the second legitimate owner. Never
            // mistake the live runtime's staged inputs for orphaned files.
            if (!anotherOwner)
            {
                spools.SweepOrphans(account.Id);
                CloakMediaFiles.SweepOrphans(mediaRoot);
            }
            reservation.Proof = new CloakSettlementFile(mediaRoot);
            reservation.Proof.Initialize();
            foreach (var argument in BridgeArguments(reservation.Proof.Path, settings))
                start.ArgumentList.Add(argument);
            if (!process.Start())
                throw new ChannelAuthenticationUnavailableException(
                    "The Cloak adapter bridge could not be started.");
            bridgeProcess = new(process, mediaRoot, onEvent, logger, reservation.Proof, memory,
                onReleased: () => ReleaseReservation(reservationId, account.Id),
                onCleanupHeld: () => { lock (_ownershipGate) reservation.CleanupHeld = true; });
            lock (_ownershipGate) reservation.Process = bridgeProcess;
            await bridgeProcess.WaitSupervisorReadyAsync(cancellationToken);
            bridgeProcess.StartReading();
            await bridgeProcess.WriteAsync(new
            {
                mode = verification ? "verify" : "runtime",
                nativeObservedAtFloor = nativeObservedAtFloor is null ? (long?)null
                    : new DateTimeOffset(DateTime.SpecifyKind(nativeObservedAtFloor.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                token,
                requireExistingIdentity = await credentials.ReadIdentityAsync(account, cancellationToken) is not null,
                keystorePath,
                mediaRoot,
                // Harness's own per-file limit; Cloak's download path has no tier limit.
                inboundAttachmentMaxBytes = AttachmentLimits.MediaCeilingBytes,
                outboundAttachmentLimits = new
                {
                    maxFiles = CloakOutboundAttachmentLimits.MaxFiles,
                    maxFileBytes = CloakOutboundAttachmentLimits.MaxFileBytes,
                    maxTotalBytes = CloakOutboundAttachmentLimits.MaxTotalBytes
                },
                gatewayUrl = configuration.GatewayUrl,
                restUrl = configuration.RestUrl,
                livekitUrl = configuration.LivekitUrl,
                allowInsecure = configuration.AllowInsecure,
                voiceTurnDetection = settings.VoiceTurnDetection,
                // Native registration is global per bot client, so only registry
                // built-ins are registered; templates arrive as "/name args" text.
                commands = nativeCommands.Value.Commands.Select(command => new
                {
                    name = command.Name,
                    description = command.Description,
                    kind = command.Kind,
                    option = command.OptionName is null ? null : new
                    {
                        name = command.OptionName,
                        description = command.OptionDescription
                    }
                })
            }, cancellationToken);
            return bridgeProcess;
        }
        catch (Exception exception)
        {
            if (bridgeProcess is not null)
            {
                try { await bridgeProcess.DisposeAsync(); }
                catch (Exception cleanup)
                {
                    throw new ChannelAuthenticationUnavailableException(
                        "Cloak startup and cleanup failed; the process remains owned and a replacement is blocked until cleanup succeeds.",
                        new AggregateException(exception, cleanup));
                }
            }
            else
            {
                process.Dispose();
                try { reservation.Proof?.Dispose(); }
                catch (Exception cleanup)
                {
                    lock (_ownershipGate) reservation.CleanupHeld = true;
                    throw new ChannelAuthenticationUnavailableException("Cloak startup artifact cleanup failed; its reservation remains held.", new AggregateException(exception, cleanup));
                }
                ReleaseReservation(reservationId, account.Id);
            }
            if (exception is ChannelAuthenticationUnavailableException) throw;
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak adapter bridge could not be started.", exception);
        }
        finally
        {
            if (startupEntered) reservation.StartGate.Release();
            reservation.StartupSettled.TrySetResult();
        }
    }

    internal static CloakBridgeIdentity ReadIdentity(JsonElement value)
    {
        var botId = value.TryGetProperty("botId", out var botIdValue)
                    && botIdValue.ValueKind == JsonValueKind.String
            ? botIdValue.GetString() : null;
        var displayName = value.TryGetProperty("displayName", out var displayNameValue)
                          && displayNameValue.ValueKind == JsonValueKind.String
            ? displayNameValue.GetString() : null;
        if (string.IsNullOrWhiteSpace(botId) || botId.Length > 500
            || botId != botId.Trim()
            || string.IsNullOrWhiteSpace(displayName) || displayName.Length > 500
            || displayName != displayName.Trim())
            throw new ChannelProtocolException(
                "Cloak bridge returned invalid identity metadata.");
        return new(botId, displayName);
    }

    internal static string ReadError(JsonElement value) =>
        value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            ? Bound(error.GetString()!, 1_000)
            : "The Cloak adapter bridge failed.";

    internal static string? ReadFatalCategory(JsonElement value) =>
        value.TryGetProperty("category", out var category)
        && category.ValueKind == JsonValueKind.String
        && category.GetString() is "credentials_rejected" or "sdk_outdated" or "unavailable" or "keystore_persistence_failed"
            or "media_cleanup_failed"
            ? category.GetString()
            : null;

    internal static string Bound(string value, int maximum) =>
        TextBounds.Truncate(value, maximum);
}

internal sealed partial class CloakBridgeProcess(
    Process process,
    string mediaRoot,
    Func<JsonElement, Task> onEvent,
    ILogger logger,
    CloakSettlementFile settlement,
    MediaMemoryGate memory,
    Action? onReleased = null,
    Action? onCleanupHeld = null) : IAsyncDisposable
{
    // A Harness message may be 1 MiB of UTF-8. System.Text.Json can expand that
    // substantially when escaping, so the local authenticated pipe needs room
    // beyond Cloak's on-wire frame ceiling. The Node bridge splits large text.
    private const int MaxLineCharacters = 8_388_608;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Dictionary<Guid, TaskCompletionSource<ChannelSendResult>> _pending = [];
    // Caller timeouts do not cancel SDK I/O. Keep its input files until the
    // bridge reports completion or exits, bounded by unresolved sends per account.
    private readonly Dictionary<Guid, string[]> _pendingSpools = [];
    private readonly HashSet<string> _cleanupSpools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CloakSpoolOwnership.Lease> _serverSpools = new(StringComparer.Ordinal);
    private const int MaxPendingSends = 16;
    private readonly Dictionary<Guid, TaskCompletionSource<(bool Succeeded, string? Error)>>
        _pendingTyping = [];
    private readonly Dictionary<Guid,
        TaskCompletionSource<(bool Succeeded, bool Retryable, string? Error)>>
        _pendingActivity = [];
    private readonly Dictionary<Guid,
        TaskCompletionSource<(bool Succeeded, bool Retryable, string? Error)>>
        _pendingQuestionRetirements = [];
    private readonly Dictionary<Guid,
        TaskCompletionSource<(bool Succeeded, bool Retryable, string? Error)>>
        _pendingBotState = [];
    private readonly Dictionary<Guid, TaskCompletionSource<VoiceOperationResult>>
        _pendingVoice = [];
    private readonly Dictionary<Guid, TaskCompletionSource<(bool Succeeded, JsonElement Result, string? Error)>>
        _pendingMusic = [];
    private readonly Dictionary<Guid, TaskCompletionSource<CloakChannelResolutionResult>>
        _pendingChannelResolution = [];
    private readonly Dictionary<Guid, TaskCompletionSource<AttachmentOperationResult>>
        _pendingAttachments = [];
    private sealed class DownloadSpool(string path)
    {
        internal string Path { get; } = path;
        internal bool Dispatched;
        internal bool CallerFinished;
        internal bool NativeFinished;
    }
    private readonly Dictionary<Guid, DownloadSpool> _downloadSpools = [];
    private sealed class MediaOperation(string[] paths)
    {
        internal string[] Paths { get; } = paths;
        internal TaskCompletionSource<JsonElement> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Dispatched;
        internal bool CallerFinished;
        internal bool NativeFinished;
    }
    private readonly Dictionary<Guid, MediaOperation> _pendingMedia = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _closing = new();
    private Task? _reader;
    private Task? _stderr;
    private Task? _disposeTask;
    private Task? _settlementTask;
    private int _activeOperations;
    private TaskCompletionSource? _operationsDrained;
    private bool _disposed;
    private bool _resourcesReleased;
    private readonly int _processId = process.Id;

    internal int ProcessId => _processId;
    internal bool HasExited { get { lock (_gate) return _resourcesReleased || process.HasExited; } }
    internal bool IsAcceptingOperations { get { lock (_gate) return !_disposed; } }

    internal Task WaitSupervisorReadyAsync(CancellationToken cancellationToken) => settlement.WaitReadyAsync(process, cancellationToken);
    internal bool ProcessSettlementConfirmed => settlement.SettlementConfirmed;

    /// <summary>Completes when the bridge can report nothing more: its output has ended and every line of it was handled.</summary>
    internal Task OutputEnded => _reader ?? throw new InvalidOperationException("The Cloak bridge's output is not being read yet.");

    internal void StartReading()
    {
        _stderr = DrainErrorAsync(); // Bounded chunks, not unbounded diagnostic lines.
        _reader = ReadOutputAsync();
    }

    private Operation EnterOperation(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_disposed) throw new ChannelAuthenticationUnavailableException("The Cloak bridge is stopping; this operation was not dispatched.");
            if (_activeOperations >= 128)
                throw new ChannelAuthenticationUnavailableException("Cloak local operation admission is exhausted; this operation was not dispatched.");
            _activeOperations++;
            return new(this, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token));
        }
    }

    private sealed class Operation(CloakBridgeProcess owner, CancellationTokenSource cancellation) : IDisposable
    {
        internal CancellationToken Token => cancellation.Token;
        public void Dispose()
        {
            cancellation.Dispose();
            lock (owner._gate)
                if (--owner._activeOperations == 0) owner._operationsDrained?.TrySetResult();
        }
    }

    private void CheckPendingAdmission()
    {
        // Called under _gate. The corresponding Node queues are also bounded;
        // timeout of a caller is not an assertion that SDK work was canceled.
        if (_disposed || process.HasExited || _pending.Count + _pendingVoice.Count
            + _pendingTyping.Count + _pendingActivity.Count + _pendingQuestionRetirements.Count + _pendingNotices.Count + _pendingBotState.Count + _pendingMusic.Count
            + _pendingChannelResolution.Count + _pendingAttachments.Count + _pendingMedia.Count + _pendingDirectory.Count >= 64)
            throw new ChannelAuthenticationUnavailableException("Cloak unresolved-operation admission is closed or exhausted; this operation was not dispatched.");
    }

    internal async Task<ChannelSendResult> SendAsync(
        ChannelDelivery delivery,
        CancellationToken cancellationToken)
    {
        var callerCancellation = cancellationToken;
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        var outboundFiles = new List<string>();
        var completion = new TaskCompletionSource<ChannelSendResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || process.HasExited)
                return new(ChannelSendOutcome.Retryable,
                    "The Cloak bridge stopped before dispatch.");
            if (_pending.Count >= MaxPendingSends || _pending.Count + _pendingVoice.Count
                + _pendingTyping.Count + _pendingActivity.Count + _pendingQuestionRetirements.Count + _pendingNotices.Count + _pendingBotState.Count + _pendingMusic.Count
                + _pendingChannelResolution.Count + _pendingAttachments.Count + _pendingMedia.Count + _pendingDirectory.Count >= 64)
                return new(ChannelSendOutcome.Retryable,
                    "Cloak has too many unresolved sends; this delivery was not dispatched.");
            _pending.Add(delivery.Id, completion);
        }
        var dispatchAttempted = false;
        try
        {
            var attachments = new List<object>();
            var requested = delivery.Attachments ?? Array.Empty<ChannelAttachmentUpload>();
            long aggregateBytes = 0;
            foreach (var attachment in requested)
            {
                // Core's own turn contract; Cloak's narrower limits only partition below.
                aggregateBytes = checked(aggregateBytes + attachment.ByteLength);
                if (attachment.ByteLength is < 0 or > AttachmentLimits.MediaCeilingBytes
                    || aggregateBytes > AttachmentLimits.MaxTurnBytes)
                    throw new ChannelProtocolException(
                        "Cloak outbound attachments exceed the delivery limit.");
            }
            var (included, skipped) = CloakOutboundAttachmentLimits.Partition(requested);
            if (skipped.Count > 0 && logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(
                    "Cloak delivery {DeliveryId} omits {Count} attachment(s) over the Cloak limits ({Reasons}); its text names them",
                    delivery.Id, skipped.Count, string.Join(",", skipped.Select(item => item.Reason).Distinct()));
            // The bridge holds every included file in memory, and encrypts each, until the send completes, beside a
            // download it may be running on its own queue: the server-wide media budget counts both (downloads are
            // counted by ChannelAttachmentIngressService). Waiting stays short of the outbox lease; nothing is sent yet, and
            // Core reads the files only below, under the lease. A busy budget is back-pressure: the outbox defers the
            // delivery without counting an attempt.
            var includedBytes = included.Sum(attachment => attachment.ByteLength);
            using var mediaLease = includedBytes == 0 ? null
                : await memory.AcquireAsync(includedBytes, MediaMemoryGate.ChannelSendWait, cancellationToken);
            if (includedBytes > 0 && mediaLease is null)
                return new(ChannelSendOutcome.Deferred,
                    "The server has too much media in memory to send these attachments now; this delivery was not dispatched.");
            // The bridge may have stopped while this send waited its turn, and its stop settles every send it holds as
            // dispatched. This one was not.
            lock (_gate)
                if (_disposed || process.HasExited)
                    return new(ChannelSendOutcome.Retryable, "The Cloak bridge stopped before dispatch.");
            foreach (var attachment in included)
            {
                var path = Path.Combine(mediaRoot, $"{Guid.NewGuid():N}.outbound");
                outboundFiles.Add(path);
                await using (var destination = new FileStream(
                    path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await using (var source = await attachment.OpenReadAsync(cancellationToken))
                {
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    await CopyExactAsync(
                        source, destination, attachment.ByteLength, cancellationToken);
                    await destination.FlushAsync(cancellationToken);
                    if (destination.Length != attachment.ByteLength)
                        throw new ChannelProtocolException(
                            "Cloak outbound attachment length changed during delivery.");
                }
                attachments.Add(new
                {
                    path,
                    fileName = attachment.FileName,
                    kind = attachment.Kind,
                    mediaType = attachment.MediaType,
                    byteLength = attachment.ByteLength,
                    leading = attachment.Leading
                });
            }
            await WriteAsync(new
            {
                type = "send",
                deliveryId = delivery.Id,
                conversationKind = delivery.ConversationKind,
                scopeId = delivery.Address.ScopeId,
                conversationId = delivery.Address.ConversationId,
                threadId = delivery.Address.ThreadId,
                targetUserId = delivery.TargetUserId,
                groupId = delivery.GroupId,
                content = delivery.Content,
                replyTo = delivery.ReplyTo?.OccurredAt is null ? null : new
                {
                    messageId = delivery.ReplyTo.NativeMessageId,
                    userId = delivery.ReplyTo.NativeUserId,
                    occurredAt = delivery.ReplyTo.OccurredAt
                },
                mentions = (delivery.Mentions ?? Array.Empty<ChannelMentionTarget>())
                    .Select(mention => new
                    {
                        kind = mention.Kind,
                        nativeId = mention.NativeId
                    }),
                attachments,
                skippedAttachments = skipped.Select(item => new
                {
                    fileName = item.FileName,
                    byteLength = item.ByteLength,
                    reason = item.Reason
                }),
                presentation = delivery.Presentation is null ? null : new
                {
                    kind = Wire(delivery.Presentation.Kind),
                    title = delivery.Presentation.Title,
                    summary = delivery.Presentation.Summary,
                    tone = Wire(delivery.Presentation.Tone),
                    footer = delivery.Presentation.Footer,
                    sections = delivery.Presentation.Sections.Select(section => new
                    {
                        kind = Wire(section.Kind),
                        heading = section.Heading,
                        content = section.Content,
                        collapsible = section.Collapsible,
                        initiallyExpanded = section.InitiallyExpanded,
                        truncated = section.Truncated
                    }),
                    metrics = (delivery.Presentation.Metrics
                               ?? Array.Empty<ChannelPresentationMetric>())
                        .Select(metric => new
                        {
                            label = metric.Label,
                            current = metric.Current,
                            maximum = metric.Maximum,
                            unit = metric.Unit
                        }),
                    question = delivery.Presentation.Question is null ? null : new
                    {
                        id = delivery.Presentation.Question.Id,
                        prompt = delivery.Presentation.Question.Prompt,
                        allowMultiple = delivery.Presentation.Question.AllowMultiple,
                        allowCustomResponse =
                            delivery.Presentation.Question.AllowCustomResponse,
                        choices = delivery.Presentation.Question.Choices.Select(choice => new
                        {
                            id = choice.Id,
                            label = choice.Label,
                            description = choice.Description
                        })
                    }
                }
            }, cancellationToken, beforeWrite: () =>
            {
                // WriteAsync holds _gate through the dispatch ownership handoff.
                _pendingSpools.Add(delivery.Id, outboundFiles.ToArray());
                dispatchAttempted = true;
            });
            return await completion.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
        }
        catch (TimeoutException)
        {
            return new(ChannelSendOutcome.Indeterminate,
                "Cloak did not report a local send outcome before the timeout.");
        }
        catch (OperationCanceledException) when (dispatchAttempted && !callerCancellation.IsCancellationRequested && completion.Task.IsCompletedSuccessfully)
        {
            // A local cleanup failure may close the bridge immediately after
            // its native receipt. Preserve that receipt, never replay the send.
            return await completion.Task;
        }
        catch (OperationCanceledException) when (!dispatchAttempted && !callerCancellation.IsCancellationRequested)
        {
            // The bridge closed before this send was dispatched, for example while it waited for the media budget.
            return new(ChannelSendOutcome.Retryable, "The Cloak bridge stopped before dispatch.");
        }
        catch (ChannelAttachmentUnavailableException exception) when (
            exception.Retryable && !dispatchAttempted && !cancellationToken.IsCancellationRequested)
        {
            // Core could not read a file it stores: nothing was sent, and the next claim reads the delivery again.
            return new(ChannelSendOutcome.Retryable, exception.Message);
        }
        catch (Exception exception) when (
            !dispatchAttempted && !cancellationToken.IsCancellationRequested)
        {
            // Attachment materialization is wholly local. A failure before the
            // bridge command cannot be an indeterminate provider delivery.
            return new(ChannelSendOutcome.Failed, exception.Message);
        }
        finally
        {
            if (!dispatchAttempted)
            {
                lock (_gate) _pending.Remove(delivery.Id);
                await DeleteOutboundSpoolsAsync(outboundFiles);
            }
            // Otherwise the bridge reader owns completion and spool cleanup,
            // including after timeout/cancellation of this caller.
        }
    }

    private async Task DeleteOutboundSpoolsAsync(IEnumerable<string> paths, bool notify = true)
    {
        var failures = new List<Exception>();
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            var extension = Path.GetExtension(name);
            var capture = string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.Combine(Path.GetFullPath(mediaRoot), "captures"), StringComparison.Ordinal)
                && extension is ".png" or ".mp4" or ".wav";
            if ((!capture && !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(mediaRoot), StringComparison.Ordinal))
                || (!capture && extension is not (".outbound" or ".audio" or ".attachment"))
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), capture || extension == ".attachment" ? "D" : "N", out _))
                throw new ChannelProtocolException("Cloak spool cleanup rejected a path outside its exact generated account ownership.");
            lock (_gate) _cleanupSpools.Add(path);
            try
            {
                CloakSpoolOwnership.Lease? serverSpool;
                lock (_gate) _serverSpools.TryGetValue(path, out serverSpool);
                if (capture) CloakMediaFiles.DeleteOwned(mediaRoot, path);
                else if (serverSpool is null) File.Delete(path);
                else serverSpool.Finish();
                lock (_gate) { _cleanupSpools.Remove(path); _serverSpools.Remove(path); }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ChannelProtocolException)
            {
                failures.Add(exception);
            }
        }
        if (failures.Count == 0) return;
        lock (_gate) _disposed = true;
        if (notify)
        {
            try
            {
                await onEvent(JsonSerializer.SerializeToElement(new
                {
                    type = "fatal",
                    category = "unavailable",
                    error = "Cloak media artifact cleanup failed; the bridge is closed and cleanup ownership is retained. Accepted native sends will not be replayed."
                }));
            }
            catch (Exception notification) { failures.Add(notification); }
        }
        throw new ChannelAuthenticationUnavailableException("Cloak media artifact cleanup is unconfirmed; owned paths remain retained for cleanup retry.", new AggregateException(failures));
    }

    private static string Wire(ChannelPresentationKind value) => value switch
    {
        ChannelPresentationKind.TurnUpdate => "turn_update",
        ChannelPresentationKind.TurnResult => "turn_result",
        ChannelPresentationKind.CommandResult => "command_result",
        ChannelPresentationKind.Question => "question",
        ChannelPresentationKind.Notice => "notice",
        _ => throw new ChannelProtocolException("Unknown channel presentation kind.")
    };

    private static string Wire(ChannelPresentationTone value) => value switch
    {
        ChannelPresentationTone.Neutral => "neutral",
        ChannelPresentationTone.Informational => "informational",
        ChannelPresentationTone.Success => "success",
        ChannelPresentationTone.Warning => "warning",
        ChannelPresentationTone.Error => "error",
        _ => throw new ChannelProtocolException("Unknown channel presentation tone.")
    };

    private static string Wire(ChannelPresentationSectionKind value) => value switch
    {
        ChannelPresentationSectionKind.Reasoning => "reasoning",
        ChannelPresentationSectionKind.Answer => "answer",
        ChannelPresentationSectionKind.Detail => "detail",
        _ => throw new ChannelProtocolException("Unknown channel presentation section kind.")
    };

    internal static async Task CopyExactAsync(
        Stream source,
        Stream destination,
        long expectedBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        long remaining = expectedBytes;
        while (remaining > 0)
        {
            var read = await source.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                cancellationToken);
            if (read == 0)
                throw new ChannelProtocolException(
                    "Cloak outbound attachment ended before its declared length.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            remaining -= read;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) != 0)
            throw new ChannelProtocolException(
                "Cloak outbound attachment exceeded its declared length.");
    }

    internal Task SetForumTargetsAsync(
        IReadOnlyList<CloakForumTarget> targets,
        CancellationToken cancellationToken) =>
        WriteAsync(CreateForumTargetsCommand(targets), cancellationToken);

    internal static object CreateForumTargetsCommand(
        IReadOnlyList<CloakForumTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count > CloakBridgeConfigurationLimits.MaxTargets)
            throw new ChannelProtocolException(
                "Cloak forum targets exceed the monitoring limit.");
        return new
        {
            type = "forum_targets",
            targets = targets.Select(target => new
            {
                scopeId = target.ScopeId,
                conversationId = target.ConversationId
            })
        };
    }

    internal Task SetVoiceConfigurationAsync(
        CloakVoiceConfiguration configuration,
        CancellationToken cancellationToken) =>
        WriteAsync(CreateVoiceConfigurationCommand(configuration), cancellationToken);

    internal static object CreateVoiceConfigurationCommand(
        CloakVoiceConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.TargetsOverflowed
            || configuration.Targets.Count > CloakBridgeConfigurationLimits.MaxTargets)
            throw new ChannelProtocolException(
                "Cloak voice targets exceed the configuration limit.");
        return new
        {
            type = "voice_configuration",
            collectRoomContext = true,
            followUserId = configuration.FollowUserId,
            targets = configuration.Targets.Select(target => new
            {
                scopeId = target.ScopeId,
                conversationId = target.ConversationId
            })
        };
    }

    internal Task SetBindingTargetsAsync(
        IReadOnlyList<CloakBindingTarget> targets,
        CancellationToken cancellationToken) =>
        WriteAsync(CreateBindingTargetsCommand(targets), cancellationToken);

    internal static object CreateBindingTargetsCommand(
        IReadOnlyList<CloakBindingTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count > CloakBridgeConfigurationLimits.MaxTargets)
            throw new ChannelProtocolException(
                "Cloak binding targets exceed the reconciliation limit.");
        return new
        {
            type = "binding_targets",
            targets = targets.Select(target => new
            {
                scopeId = target.ScopeId,
                conversationId = target.ConversationId,
                threadId = target.ThreadId,
                conversationKind = target.ConversationKind,
                routingMode = target.RoutingMode,
                channelMode = target.ChannelMode
            })
        };
    }

    internal async Task SetTypingAsync(
        ChannelTypingIndicator indicator,
        bool isTyping,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (indicator.ConversationKind is not ("group" or "direct")
            || indicator.ConversationKind == "group" && indicator.Address.ScopeId is null
            || indicator.ConversationKind == "direct" && (indicator.Address.ScopeId is not null
                || indicator.Address.ThreadId is not null || string.IsNullOrWhiteSpace(indicator.TargetUserId)))
            throw new ChannelProtocolException(
                "Cloak typing requires an exact server route or a direct-message route and peer.");
        var completion = new TaskCompletionSource<(bool Succeeded, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) { CheckPendingAdmission(); _pendingTyping.Add(operationId, completion); }
        try
        {
            await WriteAsync(new
            {
                type = "typing",
                indicatorId = operationId,
                stateId = indicator.Id,
                conversationKind = indicator.ConversationKind,
                targetUserId = indicator.TargetUserId,
                scopeId = indicator.Address.ScopeId,
                conversationId = indicator.Address.ConversationId,
                threadId = indicator.Address.ThreadId,
                groupId = indicator.NativeGroupId,
                isTyping
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(
                TimeSpan.FromSeconds(30), cancellationToken);
            if (!result.Succeeded)
                throw new ChannelProtocolException(
                    result.Error ?? "Cloak could not update its typing indicator.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak did not report a typing outcome before the timeout.", exception);
        }
        finally
        {
            lock (_gate) _pendingTyping.Remove(operationId);
        }
    }

    internal async Task SetActivityAsync(
        ChannelActivityTarget target,
        ChannelTurnActivity activity,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (target.ConversationKind is not ("direct" or "group")
            || target.ConversationKind == "group" && target.Address.ScopeId is null
            || target.ConversationKind == "direct"
                && (target.Address.ScopeId is not null || target.Address.ThreadId is not null
                    || target.NativeGroupId is not null))
            throw new ChannelProtocolException("Cloak reaction target is invalid.");
        var completion = new TaskCompletionSource<
            (bool Succeeded, bool Retryable, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) { CheckPendingAdmission(); _pendingActivity.Add(operationId, completion); }
        try
        {
            await WriteAsync(new
            {
                type = "activity",
                activityId = operationId,
                conversationKind = target.ConversationKind,
                scopeId = target.Address.ScopeId,
                conversationId = target.Address.ConversationId,
                threadId = target.Address.ThreadId,
                groupId = target.NativeGroupId,
                messageId = target.NativeMessageId,
                userId = target.NativeUserId,
                occurredAt = target.OccurredAt,
                phase = activity.Phase switch
                {
                    ChannelTurnPhase.Seen => "seen",
                    ChannelTurnPhase.Thinking => "thinking",
                    ChannelTurnPhase.UsingTools => "using_tools",
                    ChannelTurnPhase.Compacting => "compacting",
                    ChannelTurnPhase.Responding => "responding",
                    null => null,
                    _ => throw new ChannelProtocolException(
                        "Channel activity returned an unknown turn phase.")
                },
                isProviderDelayed = activity.IsProviderDelayed,
                activeSubagentCount = activity.ActiveSubagentCount
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(
                TimeSpan.FromMinutes(1), cancellationToken);
            if (!result.Succeeded)
                throw result.Retryable
                    ? new ChannelProtocolException(
                        result.Error ?? "Cloak could not update its activity reactions.")
                    : new ChannelActivityNotRecoverableException(
                        result.Error ?? "Cloak cannot recover this activity target.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak did not report an activity-reaction outcome before the timeout.",
                exception);
        }
        finally
        {
            lock (_gate) _pendingActivity.Remove(operationId);
        }
    }

    // Reuses the bridge's retirement of a used question card (its controls removed in one card
    // edit), with the outcome shown; the bridge finds the card again after a restart.
    internal async Task RetireQuestionAsync(
        ChannelQuestionRetirement retirement,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (retirement.ConversationKind is not ("direct" or "group")
            || retirement.ConversationKind == "group" && (retirement.Address.ScopeId is null || retirement.NativeTargetUserId is not null)
            || retirement.ConversationKind == "direct"
                && (retirement.Address.ScopeId is not null || retirement.Address.ThreadId is not null
                    || retirement.NativeGroupId is not null || retirement.NativeTargetUserId is null))
            throw new ChannelQuestionRetirementNotRecoverableException("Cloak question card target is invalid.");
        var completion = new TaskCompletionSource<
            (bool Succeeded, bool Retryable, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) { CheckPendingAdmission(); _pendingQuestionRetirements.Add(operationId, completion); }
        try
        {
            await WriteAsync(new
            {
                type = "question_retire",
                operationId,
                conversationKind = retirement.ConversationKind,
                scopeId = retirement.Address.ScopeId,
                conversationId = retirement.Address.ConversationId,
                threadId = retirement.Address.ThreadId,
                groupId = retirement.NativeGroupId,
                targetUserId = retirement.NativeTargetUserId,
                messageId = retirement.NativeMessageId,
                sentAt = retirement.SentAt,
                questionId = retirement.QuestionId,
                outcome = retirement.Outcome
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(TimeSpan.FromMinutes(1), cancellationToken);
            if (!result.Succeeded)
                throw result.Retryable
                    ? new ChannelProtocolException(result.Error ?? "Cloak could not retire the question card.")
                    : new ChannelQuestionRetirementNotRecoverableException(result.Error ?? "Cloak cannot retire this question card.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelProtocolException("Cloak did not report a question-card outcome before the timeout.", exception);
        }
        finally
        {
            lock (_gate) _pendingQuestionRetirements.Remove(operationId);
        }
    }

    // Shows ("Thinking…") or clears the bot's activity state in one server for ttl seconds.
    internal async Task SetBotStateAsync(string scopeId, bool thinking, int ttlSeconds,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (string.IsNullOrWhiteSpace(scopeId) || ttlSeconds is < 3 or > 60)
            throw new ChannelProtocolException("Cloak bot state target is invalid.");
        var completion = new TaskCompletionSource<
            (bool Succeeded, bool Retryable, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) { CheckPendingAdmission(); _pendingBotState.Add(operationId, completion); }
        try
        {
            await WriteAsync(new
            {
                type = "bot_state",
                operationId,
                scopeId,
                state = thinking ? "thinking" : "clear",
                ttlSeconds
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            if (!result.Succeeded)
                throw new ChannelProtocolException(result.Error ?? "Cloak could not update the bot's activity state.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelProtocolException("Cloak did not report a bot state outcome before the timeout.", exception);
        }
        finally
        {
            lock (_gate) _pendingBotState.Remove(operationId);
        }
    }

    // One cloak_music action (voice-music.mjs via bridge handleMusicTool). The bridge answers once
    // the action took effect; a search and a playlist read are bounded there (60 s and 2 minutes).
    internal async Task<JsonElement> MusicAsync(string scopeId, IReadOnlyList<string> conversationIds, string requesterTag,
        CloakToolArguments arguments, string? requester, CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (string.IsNullOrWhiteSpace(scopeId) || arguments.MusicAction is null || conversationIds.Count == 0
            || conversationIds.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(requesterTag))
            throw new ChannelProtocolException("Cloak music request is invalid.");
        var completion = new TaskCompletionSource<(bool Succeeded, JsonElement Result, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) { CheckPendingAdmission(); _pendingMusic.Add(operationId, completion); }
        try
        {
            var command = new Dictionary<string, object?>
            {
                ["type"] = "music",
                ["operationId"] = operationId,
                ["scopeId"] = scopeId,
                ["conversationIds"] = conversationIds,
                ["requesterTag"] = requesterTag,
                ["action"] = arguments.MusicAction,
            };
            if (arguments.Query is not null) command["query"] = arguments.Query;
            if (arguments.Url is not null) command["url"] = arguments.Url;
            if (arguments.When is not null) command["when"] = arguments.When;
            if (arguments.Kind is not null) command["kind"] = arguments.Kind;
            if (arguments.Level is not null) command["level"] = arguments.Level;
            if (arguments.Change is not null) command["change"] = arguments.Change;
            if (arguments.Number is not null) command["number"] = arguments.Number;
            if (requester is not null) command["requester"] = requester;
            await WriteAsync(command, cancellationToken);
            var result = await completion.Task.WaitAsync(TimeSpan.FromMinutes(4), cancellationToken);
            return result.Succeeded ? result.Result
                : throw new InvalidOperationException(result.Error ?? "Cloak could not run the music action.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelProtocolException("Cloak did not report a music outcome before the timeout.", exception);
        }
        finally
        {
            lock (_gate) _pendingMusic.Remove(operationId);
        }
    }

    internal async Task<CloakChannelResolution> ResolveChannelAsync(
        ChannelNativeAddress address,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        if (address.ScopeId is null)
            throw new ChannelProtocolException(
                "Cloak channel discovery requires a server and channel ID.");
        var operationId = Guid.NewGuid();
        var completion = new TaskCompletionSource<CloakChannelResolutionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) { CheckPendingAdmission(); _pendingChannelResolution.Add(operationId, completion); }
        try
        {
            await WriteAsync(new
            {
                type = "channel_resolve",
                operationId,
                scopeId = address.ScopeId,
                conversationId = address.ConversationId,
                threadId = address.ThreadId
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(
                TimeSpan.FromSeconds(30), cancellationToken);
            if (result.Channel is not null)
            {
                if (result.Channel.Id != address.ConversationId)
                    throw new ChannelProtocolException(
                        "Cloak returned metadata for a different channel.");
                return result.Channel;
            }
            throw result.Retryable
                ? new ChannelAuthenticationUnavailableException(
                    result.Error ?? "Cloak could not inspect the channel.")
                : new ChannelManagementValidationException(
                    result.Error ?? "Cloak could not inspect the channel.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak did not report channel metadata before the timeout.", exception);
        }
        finally
        {
            lock (_gate) _pendingChannelResolution.Remove(operationId);
        }
    }

    internal async Task DownloadAttachmentAsync(
        ChannelAttachmentReference attachment,
        Func<long, Stream> openDestination,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        ArgumentNullException.ThrowIfNull(openDestination);
        var operationId = Guid.NewGuid();
        var completion = new TaskCompletionSource<AttachmentOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var path = Path.Combine(mediaRoot, $"{operationId:D}.attachment");
        var spool = new DownloadSpool(path);
        lock (_gate)
        {
            CheckPendingAdmission();
            _pendingAttachments.Add(operationId, completion);
            _downloadSpools.Add(operationId, spool);
        }
        Exception? primary = null;
        try
        {
            await WriteAsync(new
            {
                type = "attachment_download",
                operationId,
                nativeId = attachment.NativeId,
                scopeId = attachment.Address.ScopeId
            }, cancellationToken, beforeWrite: () => spool.Dispatched = true);
            var result = await completion.Task.WaitAsync(
                TimeSpan.FromMinutes(2), cancellationToken);
            if (result.TooLarge)
                throw new ChannelAttachmentTooLargeException(
                    "The Cloak attachment exceeds the per-file size limit.", result.ByteLength);
            if (!result.Succeeded)
                throw new ChannelAttachmentUnavailableException(
                    result.Error ?? "Cloak could not download the attachment.",
                    result.Retryable);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != result.ByteLength
                || info.Length > AttachmentLimits.MediaCeilingBytes)
                throw new ChannelAttachmentUnavailableException(
                    "Cloak returned an invalid attachment spool.", retryable: false);
            await using var source = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await source.CopyToAsync(openDestination(source.Length), cancellationToken);
        }
        catch (TimeoutException exception)
        {
            primary = new ChannelAttachmentUnavailableException(
                "Cloak did not report an attachment outcome before the timeout.",
                retryable: true, exception);
            throw primary;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            primary = new ChannelAttachmentUnavailableException(
                "The Cloak attachment spool is unavailable.", retryable: true,
                exception);
            throw primary;
        }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            bool cleanup;
            lock (_gate)
            {
                spool.CallerFinished = true;
                cleanup = !spool.Dispatched || spool.NativeFinished;
                if (cleanup)
                {
                    _pendingAttachments.Remove(operationId);
                    _downloadSpools.Remove(operationId);
                }
            }
            // A canceled caller cannot erase ownership of a late SDK write.
            // The matching receipt or actual native settlement owns that cleanup.
            try { if (cleanup) await DeleteOutboundSpoolsAsync([path]); }
            catch (Exception failure) when (primary is not null)
            { throw new AggregateException("Cloak attachment download and owned spool cleanup failed.", primary, failure); }
        }
    }

    internal async Task<CloakMediaUserResult> LookupMediaUserAsync(ChannelVoiceTarget target, string query, CancellationToken cancellationToken)
    {
        var result = await MediaOperationAsync(target, null, cancellationToken, query: query);
        return CloakMediaFiles.ParseUsers(result);
    }

    internal async Task<IReadOnlyList<CloakMediaStream>> ReadMediaStreamsAsync(
        ChannelVoiceTarget target, CancellationToken cancellationToken)
    {
        var result = await MediaOperationAsync(target, null, cancellationToken);
        return CloakMediaFiles.ParseStreams(result);
    }

    internal async Task<CloakCaptureResult> CaptureMediaAsync(
        ChannelVoiceTarget target, CloakToolArguments arguments, CancellationToken cancellationToken)
    {
        var operationId = Guid.NewGuid();
        CloakCaptureResult? captured = null;
        await MediaOperationAsync(target, arguments, cancellationToken, operationId,
            async (result, token) =>
            {
                var metadata = CloakMediaFiles.ParseCaptureMetadata(result, arguments);
                captured = new(await CloakMediaFiles.ReadAsync(mediaRoot, operationId, arguments, result, token), metadata);
            });
        return captured ?? throw new ChannelProtocolException("Cloak returned no capture files.");
    }

    private async Task<JsonElement> MediaOperationAsync(ChannelVoiceTarget target, CloakToolArguments? arguments,
        CancellationToken cancellationToken, Guid? requestedOperationId = null, Func<JsonElement, CancellationToken, Task>? consume = null,
        string? query = null)
    {
        using var operation = EnterOperation(cancellationToken);
        cancellationToken = operation.Token;
        var operationId = requestedOperationId ?? Guid.NewGuid();
        var state = new MediaOperation(arguments is null ? [] : CloakMediaFiles.ExpectedPaths(mediaRoot, operationId, arguments));
        lock (_gate)
        {
            CheckPendingAdmission();
            if (_pendingMedia.Count >= 4)
                throw new ChannelAuthenticationUnavailableException("Cloak already has four unresolved media operations; no capture was started.");
            _pendingMedia.Add(operationId, state);
        }
        Exception? primary = null;
        try
        {
            var command = new Dictionary<string, object?>
            {
                ["type"] = query is not null ? "media_user" : arguments is null ? "media_streams" : "media_capture",
                ["operationId"] = operationId,
                ["scopeId"] = target.ScopeId,
                ["conversationId"] = target.ConversationId
            };
            if (query is not null) command["query"] = query;
            if (arguments is not null)
            {
                command["userId"] = arguments.UserId;
                command["publicationId"] = arguments.PublicationId;
                command["mode"] = arguments.Mode;
                if (arguments.Mode != "image") command["durationSeconds"] = arguments.DurationSeconds ?? 5;
                if (arguments.AudioPublicationId is not null) command["audioPublicationId"] = arguments.AudioPublicationId;
            }
            await WriteAsync(command, cancellationToken, beforeWrite: () => state.Dispatched = true);
            var result = await state.Completion.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            if (consume is not null) await consume(result, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception exception)
        {
            primary = exception;
            // Abort is a request only. Matching completion or physical process
            // settlement still owns every possible native output path.
            if (state.Dispatched && !state.Completion.Task.IsCompleted)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await WriteAsync(new { type = "media_cancel", operationId }, deadline.Token); }
                catch (Exception cancel) when (cancel is OperationCanceledException or IOException or ChannelAuthenticationUnavailableException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Cloak media cancellation was not acknowledged for operation {OperationId}; file ownership remains held.", operationId);
                }
            }
            throw;
        }
        finally
        {
            bool cleanup;
            lock (_gate)
            {
                state.CallerFinished = true;
                cleanup = !state.Dispatched || state.NativeFinished;
                if (cleanup) _pendingMedia.Remove(operationId);
            }
            try { if (cleanup) await DeleteOutboundSpoolsAsync(state.Paths); }
            catch (Exception failure) when (primary is not null)
            { throw new AggregateException("Cloak media operation and owned capture cleanup failed.", primary, failure); }
        }
    }

    internal Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_status", null, cancellationToken);

    internal Task<ChannelVoiceSession> ReadPlaybackSessionAsync(
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_status", null, cancellationToken, refreshRoster: false);

    internal Task<ChannelVoiceSession> JoinVoiceAsync(
        ChannelVoiceTarget target,
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_join", target, cancellationToken);

    internal async Task<ChannelVoiceLeave> LeaveVoiceAsync(
        ChannelVoiceTarget room,
        CancellationToken cancellationToken)
    {
        var result = await VoiceOperationResultAsync("voice_leave", room, cancellationToken);
        return new(result.Left ?? throw new ChannelProtocolException("Cloak returned no voice-leave outcome."), result.Session!);
    }

    // Handled by the bridge ahead of its serialized voice queue, so it reaches audio that is playing now.
    internal Task StopVoicePlaybackAsync(CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_stop", null, cancellationToken);

    // Consumes this generated audio file, including failure before dispatch.
    internal async Task<ChannelVoicePlayback> PlayOwnedAudioAsync(
        ChannelVoiceTarget target,
        CloakSpoolOwnership.Lease spool,
        CancellationToken cancellationToken,
        bool awaitQuiet = false,
        bool continues = false,
        Guid? firstDeliveryId = null)
    {
        var result = await VoiceOperationResultAsync("voice_play", target, cancellationToken, spool, awaitQuiet: awaitQuiet,
            continues: continues, firstDeliveryId: firstDeliveryId);
        return new(result.Session!, result.Playback);
    }

    private async Task<ChannelVoiceSession> VoiceOperationAsync(
        string type,
        ChannelVoiceTarget? target,
        CancellationToken cancellationToken,
        CloakSpoolOwnership.Lease? spool = null,
        bool refreshRoster = true) =>
        (await VoiceOperationResultAsync(type, target, cancellationToken, spool, refreshRoster)).Session!;

    private async Task<VoiceOperationResult> VoiceOperationResultAsync(
        string type,
        ChannelVoiceTarget? target,
        CancellationToken cancellationToken,
        CloakSpoolOwnership.Lease? spool = null,
        bool refreshRoster = true,
        bool awaitQuiet = false,
        bool continues = false,
        Guid? firstDeliveryId = null)
    {
        var audioPath = spool?.Path;
        var callerCancellation = cancellationToken;
        Operation? operation = null;
        Exception? primary = null;
        var operationId = Guid.NewGuid();
        var completion = new TaskCompletionSource<VoiceOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = false;
        try
        {
            if (spool is not null)
                lock (_gate) _serverSpools.Add(spool.Path, spool);
            operation = EnterOperation(cancellationToken);
            cancellationToken = operation.Token;
            lock (_gate)
            {
                CheckPendingAdmission();
                if (_disposed || process.HasExited || _pendingVoice.Count >= MaxPendingSends)
                    throw new ChannelAuthenticationUnavailableException("The Cloak voice bridge is stopped or has too many unresolved operations.");
                _pendingVoice.Add(operationId, completion);
            }
            var command = new Dictionary<string, object?>
            {
                ["type"] = type,
                ["operationId"] = operationId,
                ["scopeId"] = target?.ScopeId,
                ["conversationId"] = target?.ConversationId,
                ["audioPath"] = audioPath
            };
            if (type == "voice_status") command["refreshRoster"] = refreshRoster;
            if (type == "voice_play" && awaitQuiet) command["awaitQuiet"] = true;
            if (firstDeliveryId is { } first) command["firstDeliveryId"] = first;
            // More of the same reply may follow: the bridge keeps music ducked and waiting meanwhile.
            if (type == "voice_play" && continues) command["continues"] = true;
            await WriteAsync(command, cancellationToken, beforeWrite: () =>
            {
                if (audioPath is not null) _pendingSpools.Add(operationId, [audioPath]);
                dispatched = true;
            });
            var result = await completion.Task.WaitAsync(
                type == "voice_play" ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(30),
                cancellationToken);
            if (!result.Succeeded)
                throw new ChannelProtocolException(
                    result.Error ?? "Cloak could not update its voice session.");
            return result.Session is not null ? result
                : throw new ChannelProtocolException(
                    "Cloak returned no voice-session state.");
        }
        catch (TimeoutException exception)
        {
            var failure = new ChannelAuthenticationUnavailableException(
                "Cloak did not report a voice-session outcome before the timeout.",
                exception);
            primary = failure;
            throw failure;
        }
        catch (OperationCanceledException) when (!callerCancellation.IsCancellationRequested
            && completion.Task.IsCompletedSuccessfully && completion.Task.Result.Succeeded
            && completion.Task.Result.Session is not null)
        {
            return completion.Task.Result;
        }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            try
            {
                if (!dispatched)
                {
                    lock (_gate) _pendingVoice.Remove(operationId);
                    if (audioPath is not null) await DeleteOutboundSpoolsAsync([audioPath]);
                }
            }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Cloak voice operation and owned audio cleanup failed.", primary, cleanup); }
            finally { operation?.Dispose(); }
        }
    }

    internal async Task WriteAsync(object value, CancellationToken cancellationToken, Action? beforeWrite = null)
    {
        var operation = EnterOperation(cancellationToken);
        Task? line = null;
        try
        {
            var json = JsonSerializer.Serialize(value);
            if (Encoding.UTF8.GetByteCount(json) > MaxLineCharacters)
                throw new ChannelProtocolException("Cloak bridge command exceeded its size limit.");
            await _writeLock.WaitAsync(operation.Token);
            try
            {
                lock (_gate)
                {
                    if (_disposed || process.HasExited)
                        throw new ChannelAuthenticationUnavailableException(
                            "The Cloak adapter bridge is not running.");
                    operation.Token.ThrowIfCancellationRequested();
                    beforeWrite?.Invoke();
                }
                line = FinishLineAsync(json, operation);
            }
            finally { if (line is null) _writeLock.Release(); }
        }
        finally { if (line is null) operation.Dispose(); }
        await line.WaitAsync(cancellationToken);
    }

    // Owns the write lock and the operation until the line is out or the process has ended. A caller that is cancelled
    // stops waiting, never the line: half a line would run into the next command, and the bridge ends on malformed JSON.
    private async Task FinishLineAsync(string json, Operation operation)
    {
        try
        {
            await process.StandardInput.WriteLineAsync(json.AsMemory(), CancellationToken.None);
            await process.StandardInput.FlushAsync(CancellationToken.None);
        }
        finally
        {
            _writeLock.Release();
            operation.Dispose();
        }
    }

    private async Task ReadOutputAsync()
    {
        try
        {
            await foreach (var line in ReadBoundedLinesAsync(process.StandardOutput.BaseStream))
            {
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions
                {
                    MaxDepth = 16,
                    AllowDuplicateProperties = false,
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow
                });
                var value = document.RootElement.Clone();
                var type = value.TryGetProperty("type", out var typeValue)
                           && typeValue.ValueKind == JsonValueKind.String
                    ? typeValue.GetString() : null;
                if (type == "fatal" && CloakBridgeLauncher.ReadFatalCategory(value) == "keystore_persistence_failed")
                {
                    lock (_gate) _disposed = true;
                    _closing.Cancel();
                    await onEvent(value);
                    // Existing reader ownership drives forced settlement in its
                    // finally; no callback awaits Dispose or its own reader.
                    break;
                }
                if (type == "send_result"
                    && TryReadSendResult(value, out var deliveryId, out var result, out var skippedAttachments))
                {
                    if (skippedAttachments > 0 && logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(
                            "Cloak delivery {DeliveryId} was sent without {Count} attachment(s); its text names them",
                            deliveryId, skippedAttachments);
                    TaskCompletionSource<ChannelSendResult>? completion;
                    string[]? spools;
                    lock (_gate)
                    {
                        _pending.Remove(deliveryId, out completion);
                        _pendingSpools.Remove(deliveryId, out spools);
                    }
                    completion?.TrySetResult(result!);
                    if (spools is not null) await DeleteOutboundSpoolsAsync(spools);
                }
                else if (type == "typing_result"
                         && TryReadTypingResult(value, out var indicatorId,
                             out var typingResult))
                {
                    TaskCompletionSource<(bool Succeeded, string? Error)>? completion;
                    lock (_gate) _pendingTyping.TryGetValue(indicatorId, out completion);
                    completion?.TrySetResult(typingResult);
                }
                else if (type == "activity_result"
                         && TryReadActivityResult(value, out var activityId,
                             out var activityResult))
                {
                    TaskCompletionSource<
                        (bool Succeeded, bool Retryable, string? Error)>? completion;
                    lock (_gate) _pendingActivity.TryGetValue(activityId, out completion);
                    completion?.TrySetResult(activityResult);
                }
                else if (type == "music_result" && TryReadMusicResult(value, out var musicId, out var musicResult))
                {
                    TaskCompletionSource<(bool Succeeded, JsonElement Result, string? Error)>? completion;
                    lock (_gate) _pendingMusic.TryGetValue(musicId, out completion);
                    completion?.TrySetResult(musicResult);
                }
                else if (type == "bot_state_result"
                         && TryReadActivityResult(value, out var botStateId,
                             out var botStateResult, "operationId"))
                {
                    TaskCompletionSource<
                        (bool Succeeded, bool Retryable, string? Error)>? completion;
                    lock (_gate) _pendingBotState.TryGetValue(botStateId, out completion);
                    completion?.TrySetResult(botStateResult);
                }
                else if (type == "question_retire_result"
                         && TryReadActivityResult(value, out var retirementId,
                             out var retirementResult, "operationId"))
                {
                    TaskCompletionSource<
                        (bool Succeeded, bool Retryable, string? Error)>? completion;
                    lock (_gate) _pendingQuestionRetirements.TryGetValue(retirementId, out completion);
                    completion?.TrySetResult(retirementResult);
                }
                else if (type == "notice_result") CompleteNotice(value);
                else if (type == "voice_result"
                         && TryReadVoiceResult(value, out var voiceOperationId,
                             out var voiceResult))
                {
                    TaskCompletionSource<VoiceOperationResult>? completion;
                    string[]? spools;
                    lock (_gate)
                    {
                        _pendingVoice.Remove(voiceOperationId, out completion);
                        _pendingSpools.Remove(voiceOperationId, out spools);
                    }
                    completion?.TrySetResult(voiceResult!);
                    if (spools is not null) await DeleteOutboundSpoolsAsync(spools);
                }
                else if (type == "directory_result" && TryReadDirectoryResult(value, out var directoryId, out var directoryResult))
                {
                    TaskCompletionSource<CloakDirectoryResult>? completion;
                    lock (_gate) _pendingDirectory.Remove(directoryId, out completion);
                    completion?.TrySetResult(directoryResult!);
                }
                else if (type == "channel_result"
                         && TryReadChannelResolutionResult(value,
                             out var channelOperationId, out var channelResult))
                {
                    TaskCompletionSource<CloakChannelResolutionResult>? completion;
                    lock (_gate) _pendingChannelResolution.TryGetValue(
                        channelOperationId, out completion);
                    completion?.TrySetResult(channelResult!);
                }
                else if (type == "attachment_result"
                         && TryReadAttachmentResult(value,
                             out var attachmentOperationId, out var attachmentResult))
                {
                    TaskCompletionSource<AttachmentOperationResult>? completion;
                    string? cleanup = null;
                    lock (_gate)
                    {
                        _pendingAttachments.TryGetValue(attachmentOperationId, out completion);
                        if (_downloadSpools.TryGetValue(attachmentOperationId, out var spool))
                        {
                            spool.NativeFinished = true;
                            if (spool.CallerFinished)
                            {
                                cleanup = spool.Path;
                                _downloadSpools.Remove(attachmentOperationId);
                                _pendingAttachments.Remove(attachmentOperationId);
                            }
                        }
                    }
                    // Unknown/replayed IDs confer no authority to unlink a file.
                    completion?.TrySetResult(attachmentResult!);
                    if (cleanup is not null) await DeleteOutboundSpoolsAsync([cleanup]);
                }
                else if (type == "media_result")
                {
                    if (!value.TryGetProperty("operationId", out var mediaId) || mediaId.ValueKind != JsonValueKind.String
                        || !Guid.TryParseExact(mediaId.GetString(), "D", out var operationId))
                        throw new ChannelProtocolException("Cloak returned a malformed media operation identity.");
                    MediaOperation? state;
                    string[] cleanup = [];
                    lock (_gate) _pendingMedia.TryGetValue(operationId, out state);
                    if (state is not null)
                    {
                        // Only an admitted exact operation authenticates a native
                        // completion. Unknown IDs cannot authorize unlink.
                        if (!value.TryGetProperty("nativeSettled", out var nativeSettled) || nativeSettled.ValueKind != JsonValueKind.True)
                            throw new ChannelAuthenticationUnavailableException("Cloak reported unconfirmed native media cleanup; the owned process must physically settle before capture files can retire.");
                        if (!value.TryGetProperty("succeeded", out var succeeded)
                            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ChannelProtocolException("Cloak returned a malformed media completion.");
                        JsonElement mediaResult = default;
                        if (succeeded.GetBoolean() && (!value.TryGetProperty("result", out mediaResult)
                            || mediaResult.ValueKind != JsonValueKind.Object))
                            throw new ChannelProtocolException("Cloak returned no media result.");
                        lock (_gate)
                        {
                            state.NativeFinished = true;
                            if (state.CallerFinished) { cleanup = state.Paths; _pendingMedia.Remove(operationId); }
                        }
                        if (succeeded.GetBoolean()) state.Completion.TrySetResult(mediaResult.Clone());
                        else state.Completion.TrySetException(new ChannelProtocolException(
                            value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                                ? CloakBridgeLauncher.Bound(error.GetString()!, 1000) : "Cloak media capture failed."));
                        await DeleteOutboundSpoolsAsync(cleanup);
                    }
                }
                await onEvent(value);
            }
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Cloak bridge process {ProcessId} output loop failed", process.Id);
            // A stopped reader cannot supervise sends or inbound events. Terminate
            // the child so the runtime observes an exit and performs one clean
            // backoff/restart instead of retaining a falsely-ready zombie.
            // Settlement is owned/coalesced below, not inferred from Kill or EOF.
        }
        finally
        {
            // EOF alone is not proof the child stopped using staged files.
            Exception? cleanupFailure = null;
            try { await SettleProcessAsync(); }
            catch (Exception exception) { cleanupFailure = exception; }
            string[][] spools;
            string[] downloads;
            string[] media;
            lock (_gate)
            {
                spools = cleanupFailure is null ? _pendingSpools.Values.ToArray() : [];
                if (cleanupFailure is null) _pendingSpools.Clear();
                foreach (var completion in _pending.Values)
                    completion.TrySetResult(new(ChannelSendOutcome.Indeterminate,
                        "The Cloak bridge stopped after delivery dispatch."));
                foreach (var completion in _pendingTyping.Values)
                    completion.TrySetResult((false,
                        "The Cloak bridge stopped before updating its typing indicator."));
                foreach (var completion in _pendingActivity.Values)
                    completion.TrySetResult((false, true,
                        "The Cloak bridge stopped before updating its activity reactions."));
                foreach (var completion in _pendingQuestionRetirements.Values)
                    completion.TrySetResult((false, true,
                        "The Cloak bridge stopped before retiring the question card."));
                FailPendingNotices();
                foreach (var completion in _pendingBotState.Values)
                    completion.TrySetResult((false, true,
                        "The Cloak bridge stopped before updating the bot's activity state."));
                foreach (var completion in _pendingMusic.Values)
                    completion.TrySetResult((false, default,
                        "The Cloak bridge stopped before the music action reported its outcome; it may or may not have taken effect."));
                foreach (var completion in _pendingVoice.Values)
                    completion.TrySetResult(new(false, null,
                        "The Cloak bridge stopped before updating its voice session."));
                foreach (var completion in _pendingChannelResolution.Values)
                    completion.TrySetResult(new(null, true,
                        "The Cloak bridge stopped before inspecting the channel."));
                foreach (var completion in _pendingDirectory.Values)
                    completion.TrySetException(new ChannelAuthenticationUnavailableException("The Cloak bridge stopped before directory discovery completed."));
                _pendingDirectory.Clear();
                foreach (var completion in _pendingAttachments.Values)
                    completion.TrySetResult(new(false, true, null,
                        "The Cloak bridge stopped before downloading the attachment."));
                media = cleanupFailure is null ? _pendingMedia.Values.Where(item => item.CallerFinished).SelectMany(item => item.Paths).ToArray() : [];
                foreach (var pair in _pendingMedia.ToArray())
                {
                    if (cleanupFailure is null) pair.Value.NativeFinished = true;
                    pair.Value.Completion.TrySetException(new ChannelAuthenticationUnavailableException("The Cloak bridge stopped before completing media capture."));
                    if (cleanupFailure is null && pair.Value.CallerFinished) _pendingMedia.Remove(pair.Key);
                }
                downloads = cleanupFailure is null
                    ? _downloadSpools.Values.Where(spool => spool.CallerFinished).Select(spool => spool.Path).ToArray() : [];
                if (cleanupFailure is null)
                    foreach (var pair in _downloadSpools.ToArray())
                    {
                        pair.Value.NativeFinished = true;
                        if (!pair.Value.CallerFinished) continue;
                        _downloadSpools.Remove(pair.Key);
                        _pendingAttachments.Remove(pair.Key);
                    }
                _pending.Clear();
                _pendingVoice.Clear();
            }
            foreach (var paths in spools) await DeleteOutboundSpoolsAsync(paths);
            await DeleteOutboundSpoolsAsync(downloads);
            await DeleteOutboundSpoolsAsync(media);
            if (cleanupFailure is not null)
                throw new ChannelAuthenticationUnavailableException(
                    "Cloak output supervision ended with unconfirmed process settlement; owned spools are retained.", cleanupFailure);
        }
    }

    internal static async IAsyncEnumerable<string> ReadBoundedLinesAsync(Stream stream)
    {
        var bytes = new byte[16 * 1024];
        using var line = new MemoryStream();
        var utf8 = new UTF8Encoding(false, true);
        int read;
        while ((read = await stream.ReadAsync(bytes)) != 0)
        {
            var offset = 0;
            for (var index = 0; index < read; index++)
            {
                if (bytes[index] != (byte)'\n') continue;
                Append(index - offset);
                var length = (int)line.Length;
                if (length > 0 && line.GetBuffer()[length - 1] == (byte)'\r') length--;
                yield return utf8.GetString(line.GetBuffer(), 0, length);
                line.SetLength(0);
                offset = index + 1;
            }
            Append(read - offset);

            void Append(int length)
            {
                if (line.Length + length > MaxLineCharacters)
                    throw new ChannelProtocolException("Cloak bridge response exceeded its byte limit.");
                line.Write(bytes, offset, length);
            }
        }
        if (line.Length != 0)
            throw new ChannelProtocolException("Cloak bridge output ended with an incomplete line.");
    }

    private async Task DrainErrorAsync()
    {
        var bytes = new byte[16 * 1024];
        while (await process.StandardError.BaseStream.ReadAsync(bytes) != 0) { }
    }

    private Task SettleProcessAsync()
    {
        lock (_gate)
        {
            if (_settlementTask is { IsCompletedSuccessfully: false, IsCompleted: false }) return _settlementTask;
            if (_settlementTask is { IsCompletedSuccessfully: true }) return _settlementTask;
            return _settlementTask = settlement.ConfirmSettlementAsync(process);
        }
    }

    internal static bool TryReadAttachmentResult(
        JsonElement value,
        out Guid operationId,
        out AttachmentOperationResult? result)
    {
        operationId = Guid.Empty;
        result = null;
        if (!value.TryGetProperty("operationId", out var id)
            || id.ValueKind != JsonValueKind.String
            || !Guid.TryParse(id.GetString(), out operationId)
            || !value.TryGetProperty("succeeded", out var succeeded)
            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("retryable", out var retryable)
            || retryable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        long? byteLength = null;
        if (value.TryGetProperty("byteLength", out var length)
            && length.ValueKind != JsonValueKind.Null)
        {
            if (length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out var parsed) || parsed < 0
                || parsed > AttachmentLimits.MediaCeilingBytes) return false;
            byteLength = parsed;
        }
        var didSucceed = succeeded.GetBoolean();
        // A download over the per-file limit is a permanent failure that names its observed size.
        var tooLarge = false;
        if (value.TryGetProperty("tooLarge", out var tooLargeValue))
        {
            if (tooLargeValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            tooLarge = tooLargeValue.GetBoolean();
        }
        long? observed = null;
        if (tooLarge)
        {
            if (didSucceed || retryable.GetBoolean() || byteLength.HasValue
                || !value.TryGetProperty("observedByteLength", out var observedValue)
                || observedValue.ValueKind != JsonValueKind.Number
                || !observedValue.TryGetInt64(out var observedLength)
                || observedLength <= AttachmentLimits.MediaCeilingBytes) return false;
            observed = observedLength;
        }
        else if (didSucceed != byteLength.HasValue) return false;
        result = new(didSucceed, retryable.GetBoolean(), byteLength ?? observed,
            value.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String
                ? CloakBridgeLauncher.Bound(error.GetString()!, 1_000) : null, tooLarge);
        return true;
    }

    internal static bool TryReadChannelResolutionResult(
        JsonElement value,
        out Guid operationId,
        out CloakChannelResolutionResult? result)
    {
        operationId = Guid.Empty;
        result = null;
        if (!value.TryGetProperty("operationId", out var id)
            || !Guid.TryParse(id.GetString(), out operationId)
            || !value.TryGetProperty("succeeded", out var succeeded)
            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("retryable", out var retryable)
            || retryable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        var error = value.TryGetProperty("error", out var errorValue)
                    && errorValue.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(errorValue.GetString()!, 1_000) : null;
        if (!succeeded.GetBoolean())
        {
            result = new(null, retryable.GetBoolean(), error);
            return true;
        }
        if (!value.TryGetProperty("channel", out var channel)
            || channel.ValueKind != JsonValueKind.Object
            || !channel.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.Number
            || !type.TryGetInt32(out var typeCode))
            return false;
        var channelId = TryReadRequiredChannelString(channel, "id");
        var name = TryReadRequiredChannelString(channel, "name");
        var typeName = TryReadRequiredChannelString(channel, "typeName");
        var topology = TryReadRequiredChannelString(channel, "topology");
        if (channelId is null || name is null || typeName is null || topology is null)
            return false;
        if (topology is not ("text" or "forum" or "voice" or "unsupported"))
            return false;
        result = new(new(channelId, name, typeCode, typeName, topology), false, null);
        return true;
    }

    private static string? TryReadRequiredChannelString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(property.GetString())
            || property.GetString()!.Length > 500)
            return null;
        return property.GetString()!;
    }

    internal static bool TryReadTypingResult(
        JsonElement value,
        out Guid indicatorId,
        out (bool Succeeded, string? Error) result)
    {
        indicatorId = Guid.Empty;
        result = default;
        if (!value.TryGetProperty("indicatorId", out var id)
            || !Guid.TryParse(id.GetString(), out indicatorId)
            || !value.TryGetProperty("succeeded", out var succeeded)
            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        var error = value.TryGetProperty("error", out var errorValue)
                    && errorValue.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(errorValue.GetString()!, 1_000) : null;
        result = (succeeded.GetBoolean(), error);
        return true;
    }

    // An activity_result (activityId), or a question_retire_result of the same shape (operationId).
    internal static bool TryReadActivityResult(
        JsonElement value,
        out Guid activityId,
        out (bool Succeeded, bool Retryable, string? Error) result,
        string idProperty = "activityId")
    {
        activityId = Guid.Empty;
        result = default;
        if (!value.TryGetProperty(idProperty, out var id)
            || !Guid.TryParse(id.GetString(), out activityId)
            || !value.TryGetProperty("succeeded", out var succeeded)
            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("retryable", out var retryable)
            || retryable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        var error = value.TryGetProperty("error", out var errorValue)
                    && errorValue.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(errorValue.GetString()!, 1_000) : null;
        result = (succeeded.GetBoolean(), retryable.GetBoolean(), error);
        return true;
    }

    // A music_result: the bridge's result object (cloned; it becomes the agent's tool result, so
    // bounded to 16 KiB) or its error.
    internal static bool TryReadMusicResult(JsonElement value, out Guid operationId,
        out (bool Succeeded, JsonElement Result, string? Error) result)
    {
        operationId = Guid.Empty;
        result = default;
        if (!value.TryGetProperty("operationId", out var id) || id.ValueKind != JsonValueKind.String
            || !Guid.TryParse(id.GetString(), out operationId)
            || !value.TryGetProperty("succeeded", out var succeeded)
            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        if (succeeded.GetBoolean())
        {
            if (!value.TryGetProperty("result", out var body) || body.ValueKind != JsonValueKind.Object
                || body.GetRawText().Length > 16 * 1024)
            {
                result = (false, default, "Cloak returned an invalid music result.");
                return true;
            }
            result = (true, body.Clone(), null);
            return true;
        }
        var error = value.TryGetProperty("error", out var errorValue) && errorValue.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(errorValue.GetString()!, 1_000) : null;
        result = (false, default, error);
        return true;
    }

    // A malformed or absent timing is dropped, never a failed playback: the reply's heard end (Sidechat) then falls back to
    // its completion.
    internal static VoicePlaybackTiming? ReadPlaybackTiming(JsonElement value)
    {
        if (!value.TryGetProperty("playback", out var playback) || playback.ValueKind != JsonValueKind.Object
            || !playback.TryGetProperty("startedAt", out var started) || started.ValueKind != JsonValueKind.String
            || !DateTime.TryParse(started.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var startedAt))
            return null;
        DateTime? endedAt = playback.TryGetProperty("endedAt", out var ended) && ended.ValueKind == JsonValueKind.String
            && DateTime.TryParse(ended.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsedEnd)
            ? parsedEnd : null;
        var waited = playback.TryGetProperty("waitedMs", out var waitedValue) && waitedValue.ValueKind == JsonValueKind.Number
            && waitedValue.TryGetInt32(out var milliseconds) && milliseconds >= 0 ? milliseconds : 0;
        var outcome = playback.TryGetProperty("waitOutcome", out var outcomeValue) && outcomeValue.ValueKind == JsonValueKind.String
            && outcomeValue.GetString() is "none" or "quiet" or "waited" or "timeout" or "interrupted"
            ? outcomeValue.GetString()! : "none";
        return new(startedAt, endedAt, waited, outcome);
    }

    internal static bool TryReadVoiceResult(
        JsonElement value,
        out Guid operationId,
        out VoiceOperationResult? result)
    {
        operationId = Guid.Empty;
        result = null;
        if (!value.TryGetProperty("operationId", out var id)
            || !Guid.TryParse(id.GetString(), out operationId)
            || !value.TryGetProperty("succeeded", out var succeeded)
            || succeeded.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        var error = value.TryGetProperty("error", out var errorValue)
                    && errorValue.ValueKind == JsonValueKind.String
            ? CloakBridgeLauncher.Bound(errorValue.GetString()!, 1_000) : null;
        if (!succeeded.GetBoolean())
        {
            result = new(false, null, error);
            return true;
        }
        if (!value.TryGetProperty("session", out var session)
            || !TryReadVoiceSession(session, out var parsedSession)) return false;
        // A room-guarded leave's outcome; absent on every other operation.
        bool? left = null;
        if (value.TryGetProperty("leave", out var leave))
        {
            if (leave.ValueKind != JsonValueKind.String || leave.GetString() is not ("left" or "not_in_room")) return false;
            left = leave.GetString() == "left";
        }
        result = new(true, parsedSession, null, ReadPlaybackTiming(value), left);
        return true;
    }

    internal static bool TryReadVoiceSession(JsonElement session, out ChannelVoiceSession? result)
    {
        result = null;
        if (session.ValueKind != JsonValueKind.Object
            || !session.TryGetProperty("status", out var statusValue)
            || statusValue.GetString() is not ("connected" or "disconnected"))
            return false;
        var status = statusValue.GetString()!;
        string? scopeId = null;
        string? conversationId = null;
        DateTime? joinedAt = null;
        var participants = new List<ChannelVoiceParticipant>();
        var mediaReady = false;
        var mediaState = "disconnected";
        var canListen = false;
        var canSpeak = false;
        if (status == "connected")
        {
            if (!TryReadBoundString(session, "scopeId", out scopeId)
                || !TryReadBoundString(session, "conversationId", out conversationId)
                || !session.TryGetProperty("joinedAt", out var joinedValue)
                || joinedValue.ValueKind != JsonValueKind.String
                || !ChannelTimestamps.TryParseUtc(joinedValue.GetString(), out var parsed)
                || !session.TryGetProperty("participants", out var participantValues)
                || participantValues.ValueKind != JsonValueKind.Array
                || participantValues.GetArrayLength() > ChannelVoiceContract.MaxParticipants
                || !TryReadBoolean(session, "mediaReady", out mediaReady)
                || !TryReadBoundString(session, "mediaState", out mediaState)
                || !TryReadBoolean(session, "canListen", out canListen)
                || !TryReadBoolean(session, "canSpeak", out canSpeak))
                return false;
            joinedAt = parsed;
            foreach (var participant in participantValues.EnumerateArray())
            {
                if (!TryReadVoiceParticipant(participant, out var parsedParticipant))
                    return false;
                participants.Add(parsedParticipant!);
            }
        }
        result = new(status, scopeId, conversationId, joinedAt,
            participants.AsReadOnly(), mediaReady, mediaState!, canListen, canSpeak);
        return true;
    }

    private static bool TryReadVoiceParticipant(
        JsonElement value,
        out ChannelVoiceParticipant? participant)
    {
        participant = null;
        if (value.ValueKind != JsonValueKind.Object
            || !TryReadBoundString(value, "nativeUserId", out var userId)
            || !TryReadBoolean(value, "muted", out var muted)
            || !TryReadBoolean(value, "deafened", out var deafened)
            || !TryReadBoolean(value, "serverMuted", out var serverMuted)
            || !TryReadBoolean(value, "serverDeafened", out var serverDeafened)
            || !TryReadBoolean(value, "reconnecting", out var reconnecting))
            return false;
        participant = new(userId!, muted, deafened, serverMuted, serverDeafened,
            reconnecting);
        return true;
    }

    private static bool TryReadBoundString(
        JsonElement value,
        string name,
        out string? result)
    {
        result = null;
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String) return false;
        result = property.GetString();
        return !string.IsNullOrWhiteSpace(result) && result.Length <= 500;
    }

    private static bool TryReadBoolean(
        JsonElement value,
        string name,
        out bool result)
    {
        result = false;
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        result = property.GetBoolean();
        return true;
    }

    internal static bool TryReadSendResult(
        JsonElement value,
        out Guid deliveryId,
        out ChannelSendResult? result)
        => TryReadSendResult(value, out deliveryId, out result, out _);

    internal static bool TryReadSendResult(
        JsonElement value,
        out Guid deliveryId,
        out ChannelSendResult? result,
        out int skippedAttachments)
    {
        deliveryId = Guid.Empty;
        result = null;
        skippedAttachments = 0;
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("deliveryId", out var id) || id.ValueKind != JsonValueKind.String
            || !Guid.TryParse(id.GetString(), out deliveryId) || deliveryId == Guid.Empty
            || !value.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String) return false;
        var parsed = outcome.GetString() switch
        {
            "sent" => ChannelSendOutcome.Sent,
            "retryable" => ChannelSendOutcome.Retryable,
            "indeterminate" => ChannelSendOutcome.Indeterminate,
            "rejected" => ChannelSendOutcome.Rejected,
            "failed" => ChannelSendOutcome.Failed,
            _ => (ChannelSendOutcome?)null
        };
        if (parsed is null) return false;
        string? externalMessageId = null;
        if (value.TryGetProperty("externalMessageId", out var receipt) && receipt.ValueKind != JsonValueKind.Null)
        {
            if (receipt.ValueKind != JsonValueKind.String) return false;
            externalMessageId = receipt.GetString();
            if (string.IsNullOrWhiteSpace(externalMessageId) || externalMessageId.Length > 500
                || externalMessageId != externalMessageId.Trim() || externalMessageId.Any(char.IsControl)) return false;
        }
        if ((parsed == ChannelSendOutcome.Sent) != (externalMessageId is not null)) return false;
        string? error = null;
        if (value.TryGetProperty("error", out var errorValue) && errorValue.ValueKind != JsonValueKind.Null)
        {
            if (errorValue.ValueKind != JsonValueKind.String) return false;
            error = CloakBridgeLauncher.Bound(errorValue.GetString()!, 1_000);
        }
        int? code = null;
        if (value.TryGetProperty("rejectionCode", out var codeValue) && codeValue.ValueKind != JsonValueKind.Null)
        {
            if (codeValue.ValueKind != JsonValueKind.Number || !codeValue.TryGetInt32(out var codeResult)) return false;
            code = codeResult;
        }
        if (parsed == ChannelSendOutcome.Sent && (error is not null || code is not null)) return false;
        var skipped = 0;
        // Only a sent delivery can have left files out; the count is diagnostic (its text names them).
        if (value.TryGetProperty("skippedAttachments", out var skippedValue)
            && (parsed != ChannelSendOutcome.Sent || skippedValue.ValueKind != JsonValueKind.Number
                || !skippedValue.TryGetInt32(out skipped) || skipped is < 1 or > 64)) return false;
        skippedAttachments = skipped;
        result = new(parsed.Value, error, code, externalMessageId);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_resourcesReleased) return ValueTask.CompletedTask;
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            _ = DisposeOwnedAsync(completion);
            return new(_disposeTask);
        }
    }

    private async Task DisposeOwnedAsync(TaskCompletionSource completion)
    {
        try
        {
            _closing.Cancel();
            if (!process.HasExited)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await _writeLock.WaitAsync(timeout.Token);
                    try
                    {
                        await process.StandardInput.WriteLineAsync("{\"type\":\"stop\"}".AsMemory(), timeout.Token);
                        await process.StandardInput.FlushAsync(timeout.Token);
                    }
                    finally { _writeLock.Release(); }
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or IOException or InvalidOperationException)
                {
                    // The graceful protocol did not settle; the independently
                    // owned exact group below remains the cleanup authority.
                }
            }
            await SettleProcessAsync();
            using var joinTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (_reader is not null)
            {
                try { await _reader.WaitAsync(joinTimeout.Token); }
                catch (ChannelAuthenticationUnavailableException) when (_reader.IsFaulted)
                {
                    // A previously unconfirmed reader can be recovered only
                    // after the explicit group settlement above really succeeds.
                }
            }
            if (_stderr is not null) await _stderr.WaitAsync(joinTimeout.Token);
            Task operations;
            lock (_gate)
            {
                _operationsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_activeOperations == 0) _operationsDrained.TrySetResult();
                operations = _operationsDrained.Task;
            }
            await operations.WaitAsync(joinTimeout.Token);
            string[][] spools;
            lock (_gate) { spools = _pendingSpools.Values.ToArray(); _pendingSpools.Clear(); }
            foreach (var paths in spools) await DeleteOutboundSpoolsAsync(paths, notify: false);
            string[] cleanup;
            lock (_gate) cleanup = _cleanupSpools.Concat(_downloadSpools.Values.Select(spool => spool.Path))
                .Concat(_pendingMedia.Values.SelectMany(item => item.Paths)).ToArray();
            await DeleteOutboundSpoolsAsync(cleanup, notify: false);
            lock (_gate) { _downloadSpools.Clear(); _pendingAttachments.Clear(); _pendingMedia.Clear(); }
            settlement.Dispose();
            lock (_gate)
            {
                process.Dispose();
                _closing.Dispose();
                _resourcesReleased = true;
            }
            onReleased?.Invoke();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            lock (_gate) _disposeTask = null;
            onCleanupHeld?.Invoke();
            completion.TrySetException(new ChannelAuthenticationUnavailableException(
                "Cloak cleanup is unconfirmed; resources remain owned and restart is blocked until an explicit cleanup retry succeeds.", exception));
        }
    }
}

internal sealed record VoiceOperationResult(
    bool Succeeded,
    ChannelVoiceSession? Session,
    string? Error,
    VoicePlaybackTiming? Playback = null,
    bool? Left = null);

/// <summary>When a played chunk really started and ended in the room, and how long it first waited for
/// dead air (WaitOutcome: none, quiet, waited, timeout or interrupted).</summary>
internal sealed record VoicePlaybackTiming(DateTime StartedAt, DateTime? EndedAt, int WaitedMs, string WaitOutcome);

internal sealed record ChannelVoicePlayback(ChannelVoiceSession Session, VoicePlaybackTiming? Timing);

internal sealed record AttachmentOperationResult(
    bool Succeeded,
    bool Retryable,
    long? ByteLength,
    string? Error,
    bool TooLarge = false);

internal sealed record CloakChannelResolution(
    string Id,
    string Name,
    int Type,
    string TypeName,
    string Topology);

internal sealed record CloakChannelResolutionResult(
    CloakChannelResolution? Channel,
    bool Retryable,
    string? Error);
