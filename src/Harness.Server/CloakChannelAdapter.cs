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

internal sealed class CloakAdapterSettings
{
    internal string StatePath { get; }
    internal string NodeExecutablePath { get; }
    internal string BridgeScriptPath { get; }
    internal string MediaRootPath { get; }
    internal TimeSpan AuthenticationTimeout { get; }

    public CloakAdapterSettings(IConfiguration configuration)
    {
        StatePath = FullPath(configuration["Channels:Cloak:StatePath"]
                             ?? "/var/lib/harness/channels/cloak", "state path");
        NodeExecutablePath = configuration["Channels:Cloak:NodeExecutablePath"] ?? "node";
        BridgeScriptPath = FullPath(configuration["Channels:Cloak:BridgeScriptPath"]
                                    ?? Path.Combine(AppContext.BaseDirectory,
                                        "CloakAdapter", "bridge.mjs"), "bridge script path");
        MediaRootPath = FullPath(configuration["Channels:Cloak:MediaRootPath"]
                                 ?? "/tmp/harness-cloak-voice", "media root path");
        AuthenticationTimeout = TimeSpan.FromSeconds(ReadInt(
            configuration["Channels:Cloak:AuthenticationTimeoutSeconds"], 45, 5, 300));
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

    internal string KeystorePath(ChannelAccountContext account) =>
        Path.Combine(AccountDirectory(account), KeystoreFileName);

    internal string PrepareKeystorePath(ChannelAccountContext account)
    {
        try { return Path.Combine(EnsureAccountDirectory(account), KeystoreFileName); }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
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
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length is <= 0 or > 8_192)
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak credential has an invalid size.");
            var token = await File.ReadAllTextAsync(path, cancellationToken);
            if (!CloakChannelAdapter.ValidTokenShape(token))
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak credential is corrupt.");
            return token;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak credential is unavailable.", exception);
        }
    }

    internal async Task<CloakStoredIdentity?> ReadIdentityAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(AccountDirectory(account), IdentityFileName);
        if (!File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length is <= 0 or > 16_384)
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak identity metadata has an invalid size.");
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 4_096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var identity = await JsonSerializer.DeserializeAsync<CloakStoredIdentity>(
                stream, cancellationToken: cancellationToken);
            if (identity is null
                || string.IsNullOrWhiteSpace(identity.BotId)
                || identity.BotId != identity.BotId.Trim()
                || identity.BotId.Length > 500
                || string.IsNullOrWhiteSpace(identity.DisplayName)
                || identity.DisplayName != identity.DisplayName.Trim()
                || identity.DisplayName.Length > 500)
                throw new ChannelAuthenticationUnavailableException(
                    "Stored Cloak identity metadata is corrupt.");
            return identity;
        }
        catch (JsonException exception)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak identity metadata is corrupt.", exception);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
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
            exception is IOException or UnauthorizedAccessException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak account state could not be stored.", exception);
        }
    }

    internal void ClearToken(ChannelAccountContext account)
    {
        try
        {
            var path = Path.Combine(AccountDirectory(account), TokenFileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Stored Cloak credential could not be cleared.", exception);
        }
    }

    internal void DeleteAccountState(ChannelAccountContext account)
    {
        try
        {
            var directory = AccountDirectory(account);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak account state could not be deleted.", exception);
        }
    }

    private string AccountDirectory(ChannelAccountContext account) =>
        Path.Combine(settings.StatePath, account.OwnerUserId.ToString("N"), account.Id.ToString("N"));

    private string EnsureAccountDirectory(ChannelAccountContext account)
    {
        Directory.CreateDirectory(settings.StatePath);
        SetDirectoryMode(settings.StatePath);
        var owner = Path.Combine(settings.StatePath, account.OwnerUserId.ToString("N"));
        Directory.CreateDirectory(owner);
        SetDirectoryMode(owner);
        var accountDirectory = AccountDirectory(account);
        Directory.CreateDirectory(accountDirectory);
        SetDirectoryMode(accountDirectory);
        return accountDirectory;
    }

    private static async Task AtomicWriteAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4_096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                // Set the restrictive mode before any credential bytes are written.
                SetFileMode(temporary);
                var bytes = Encoding.UTF8.GetBytes(content);
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            SetFileMode(temporary);
            File.Move(temporary, path, overwrite: true);
            SetFileMode(path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void SetDirectoryMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                      UnixFileMode.UserExecute);
    }

    private static void SetFileMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
      IChannelOutboundTypingIndicatorsCapability,
      IChannelOutboundPresenceCapability,
      IChannelVoiceControlCapability,
      IChannelHealthCapability,
      IChannelAuthenticationCapability,
      IChannelAccountDeletionCapability,
      IChannelBindingValidationCapability,
      IChannelBindingDiscoveryCapability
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
                HelpText: "Optional LiveKit signaling override. By default Cloak derives the gateway host on port 7880.",
                MaximumLength: 2_048),
            new("allowInsecure", "Allow insecure WebSockets", ChannelConfigurationFieldType.Boolean,
                HelpText: "Local development only. Allows ws:// gateway and LiveKit URLs; bot and media credentials can cross those connections in cleartext."),
            new("token", "Bot token", ChannelConfigurationFieldType.Secret,
                Required: true,
                HelpText: "Shown once by Cloak. Stored write-only in the dedicated channel state volume.",
                MaximumLength: MaxTokenLength)
        ],
        new(
            "Cloak routes by exact SDK-discovered IDs, not names. Copy channel/user IDs in the SDK's lowercase, unhyphenated form; do not reformat them as dashed UUIDs. For a server channel, use serverId and channelId; Harness discovers text, forum, or voice. Forum posts become child conversations automatically. For a direct message, use dmId (also channelId). Authorize senders with authorId values.",
            new("Harness display name",
                "A Harness-only label for this route, such as “Team / #support”. It appears in Channels and Web Chat, is never sent to Cloak, and does not affect matching.",
                "Team / #support"),
            new("Allowed Cloak user IDs",
                "Enter one exact Cloak message authorId per line. You may append “ | Display label” for a Harness-only label. Names alone do not authorize a user; an empty list admits nobody.",
                "cloak-user-id | Alice\nanother-user-id | Bob", Required: false),
            new("Direct message",
                "Routes one 1:1 Cloak direct message. A DM has no server ID, and Cloak does not support group DMs.",
                new("Cloak DM ID",
                    "Enter the dmId carried by a message in this 1:1 DM. Cloak exposes the same value as that message's channelId.",
                    "dmId")),
            new("Server channel",
                "Routes one text, forum, or voice channel in a Cloak server. Harness verifies the channel and detects its format when the binding is saved.",
                new("Cloak channel ID",
                    "Enter the parent channelId, not a channel name or groupId. For a fixed text thread, this is still the parent text channel.",
                    "channelId"),
                new("Cloak server ID",
                    "Enter the non-null serverId carried by a message in this channel. Do not enter the server name.",
                    "serverId"),
                ThreadId: new("Cloak thread ID",
                    "Optional. Enter one exact threadId to bind that text thread only. Leave this empty for a top-level text channel, forum parent, or voice channel.",
                    "threadId", Required: false),
                Subconversations: new("Forum — one conversation per post",
                    "Every visible Cloak forum post is routed to its own Harness conversation; replies, cards, attachments, and activity stay inside that post.")),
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
            "text" => new("single", "text"),
            "forum" when address.ThreadId is null => new("subconversation", "text"),
            "forum" => throw new ChannelManagementValidationException(
                "A Cloak forum binding uses its parent channel ID and no fixed thread ID."),
            "voice" when address.ThreadId is null => new("single", "voice"),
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

    public Task<ChannelVoiceSession> JoinVoiceAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget target,
        CancellationToken cancellationToken) =>
        runtime.JoinVoiceAsync(account.Id, target, cancellationToken);

    public Task<ChannelVoiceSession> LeaveVoiceAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken) =>
        runtime.LeaveVoiceAsync(account.Id, cancellationToken);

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
        if (!supplied.TryGetValue("token", out var token)
            || !ValidTokenShape(token))
            return new(false);
        var configuration = CloakAccountConfiguration.Parse(account.Configuration);
        var existing = await credentials.ReadIdentityAsync(account, cancellationToken);
        if (existing is not null
            && !string.Equals(NormalizeId(existing.BotId),
                NormalizeId(token.Split('.')[0]), StringComparison.Ordinal))
            throw IdentityMismatch();
        await runtime.StopAccountAsync(account.Id, cancellationToken);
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

    public async Task ClearAuthenticationAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        // Delete the credential first. Even if runtime bookkeeping is temporarily
        // unavailable, the account fails closed and cannot reconnect.
        credentials.ClearToken(account);
        await runtime.StopAccountAsync(account.Id, cancellationToken);
        runtime.Signal();
    }

    public async Task DeleteAccountStateAsync(
        ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        await runtime.StopAccountAsync(account.Id, cancellationToken);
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

    public Task DownloadAsync(
        ChannelAccountContext account,
        ChannelAttachmentReference attachment,
        Stream destination,
        CancellationToken cancellationToken) =>
        runtime.DownloadAttachmentAsync(
            account.Id, attachment, destination, cancellationToken);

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
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength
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
        CancellationToken cancellationToken);
}

internal sealed class CloakBridgeLauncher(
    CloakAdapterSettings settings,
    ILogger<CloakBridgeLauncher> logger) : ICloakBridgeLauncher
{
    public async Task<CloakBridgeIdentity> VerifyAsync(
        ChannelAccountContext account,
        CloakAccountConfiguration configuration,
        string token,
        string keystorePath,
        CancellationToken cancellationToken)
    {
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
                        logger.LogInformation(
                            "Cloak rejected authentication for account {AccountId}",
                            account.Id);
                        ready.TrySetException(new CloakAuthenticationRejectedException(error));
                    }
                    else
                    {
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
            return await ready.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak authentication timed out.", exception);
        }
    }

    public async Task<CloakBridgeProcess> StartAsync(
        ChannelAccountContext account,
        CloakAccountConfiguration configuration,
        string token,
        string keystorePath,
        bool verification,
        Func<JsonElement, Task> onEvent,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(settings.BridgeScriptPath))
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak adapter bridge is not installed.");
        Directory.CreateDirectory(Path.GetDirectoryName(keystorePath)!);
        var mediaRoot = Path.Combine(settings.MediaRootPath, account.Id.ToString("N"));
        Directory.CreateDirectory(mediaRoot);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(mediaRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var orphan in Directory.EnumerateFiles(mediaRoot, "*.audio")
                     .Concat(Directory.EnumerateFiles(mediaRoot, "*.wav")))
        {
            try { File.Delete(orphan); }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception,
                    "Could not remove orphaned Cloak voice audio {AudioPath}", orphan);
            }
        }
        foreach (var orphan in Directory.EnumerateFiles(mediaRoot, "*.attachment"))
        {
            try { File.Delete(orphan); }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception,
                    "Could not remove orphaned Cloak attachment {AttachmentPath}", orphan);
            }
        }
        foreach (var orphan in Directory.EnumerateFiles(mediaRoot, "*.outbound"))
        {
            try { File.Delete(orphan); }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception,
                    "Could not remove orphaned Cloak outbound attachment {AttachmentPath}",
                    orphan);
            }
        }
        var start = new ProcessStartInfo
        {
            FileName = settings.NodeExecutablePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(settings.BridgeScriptPath);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new ChannelAuthenticationUnavailableException(
                    "The Cloak adapter bridge could not be started.");
        }
        catch (Exception exception)
        {
            process.Dispose();
            if (exception is ChannelAuthenticationUnavailableException) throw;
            throw new ChannelAuthenticationUnavailableException(
                "The Cloak adapter bridge could not be started.", exception);
        }
        var bridgeProcess = new CloakBridgeProcess(process, mediaRoot, onEvent, logger);
        bridgeProcess.StartReading();
        try
        {
            await bridgeProcess.WriteAsync(new
            {
                mode = verification ? "verify" : "runtime",
                token,
                keystorePath,
                mediaRoot,
                gatewayUrl = configuration.GatewayUrl,
                restUrl = configuration.RestUrl,
                livekitUrl = configuration.LivekitUrl,
                allowInsecure = configuration.AllowInsecure
            }, cancellationToken);
            return bridgeProcess;
        }
        catch
        {
            await bridgeProcess.DisposeAsync();
            throw;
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
        && category.GetString() is "credentials_rejected" or "sdk_outdated" or "unavailable"
            ? category.GetString()
            : null;

    internal static string Bound(string value, int maximum) =>
        TextBounds.Truncate(value, maximum);
}

internal sealed class CloakBridgeProcess(
    Process process,
    string mediaRoot,
    Func<JsonElement, Task> onEvent,
    ILogger logger) : IAsyncDisposable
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
    private const int MaxPendingSends = 16;
    private readonly Dictionary<Guid, TaskCompletionSource<(bool Succeeded, string? Error)>>
        _pendingTyping = [];
    private readonly Dictionary<Guid,
        TaskCompletionSource<(bool Succeeded, bool Retryable, string? Error)>>
        _pendingActivity = [];
    private readonly Dictionary<Guid, TaskCompletionSource<VoiceOperationResult>>
        _pendingVoice = [];
    private readonly Dictionary<Guid, TaskCompletionSource<CloakChannelResolutionResult>>
        _pendingChannelResolution = [];
    private readonly Dictionary<Guid, TaskCompletionSource<AttachmentOperationResult>>
        _pendingAttachments = [];
    private readonly object _gate = new();
    private Task? _reader;
    private bool _disposed;

    internal int ProcessId => process.Id;
    internal bool HasExited => process.HasExited;

    internal void StartReading()
    {
        process.BeginErrorReadLine(); // Drain stderr; it may contain SDK diagnostics.
        _reader = ReadOutputAsync();
    }

    internal async Task<ChannelSendResult> SendAsync(
        ChannelDelivery delivery,
        CancellationToken cancellationToken)
    {
        var outboundFiles = new List<string>();
        var completion = new TaskCompletionSource<ChannelSendResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || process.HasExited)
                return new(ChannelSendOutcome.Retryable,
                    "The Cloak bridge stopped before dispatch.");
            if (_pending.Count >= MaxPendingSends)
                return new(ChannelSendOutcome.Retryable,
                    "Cloak has too many unresolved sends; this delivery was not dispatched.");
            _pending.Add(delivery.Id, completion);
        }
        var dispatchAttempted = false;
        try
        {
            var attachments = new List<object>();
            long aggregateBytes = 0;
            foreach (var attachment in delivery.Attachments
                         ?? Array.Empty<ChannelAttachmentUpload>())
            {
                aggregateBytes = checked(aggregateBytes + attachment.ByteLength);
                if (attachments.Count >= AttachmentLimits.MaxFilesPerTurn
                    || attachment.ByteLength is < 0 or > AttachmentLimits.MaxFileBytes
                    || aggregateBytes > AttachmentLimits.MaxTurnBytes)
                    throw new ChannelProtocolException(
                        "Cloak outbound attachments exceed the delivery limit.");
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
                    byteLength = attachment.ByteLength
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
                DeleteOutboundSpools(outboundFiles);
            }
            // Otherwise the bridge reader owns completion and spool cleanup,
            // including after timeout/cancellation of this caller.
        }
    }

    private void DeleteOutboundSpools(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not remove Cloak media spool {Path}", path);
            }
        }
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
        if (configuration.SpeakersOverflowed)
            throw new ChannelProtocolException(
                "Cloak allowed voice speakers exceed the configuration limit.");
        long speakerCount = 0;
        foreach (var target in configuration.Targets)
        {
            speakerCount += target.AllowedSpeakerIds.Count;
            if (speakerCount > CloakBridgeConfigurationLimits.MaxVoiceSpeakerIds)
                throw new ChannelProtocolException(
                    "Cloak allowed voice speakers exceed the configuration limit.");
        }
        return new
        {
            type = "voice_configuration",
            followUserId = configuration.FollowUserId,
            targets = configuration.Targets.Select(target => new
            {
                scopeId = target.ScopeId,
                conversationId = target.ConversationId,
                allowedSpeakerIds = target.AllowedSpeakerIds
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
        if (indicator.ConversationKind is not ("group" or "direct")
            || indicator.ConversationKind == "group" && indicator.Address.ScopeId is null
            || indicator.ConversationKind == "direct" && (indicator.Address.ScopeId is not null
                || indicator.Address.ThreadId is not null || string.IsNullOrWhiteSpace(indicator.TargetUserId)))
            throw new ChannelProtocolException(
                "Cloak typing requires an exact server route or a direct-message route and peer.");
        var completion = new TaskCompletionSource<(bool Succeeded, string? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var operationId = Guid.NewGuid();
        lock (_gate) _pendingTyping.Add(operationId, completion);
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
        lock (_gate) _pendingActivity.Add(operationId, completion);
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

    internal async Task<CloakChannelResolution> ResolveChannelAsync(
        ChannelNativeAddress address,
        CancellationToken cancellationToken)
    {
        if (address.ScopeId is null)
            throw new ChannelProtocolException(
                "Cloak channel discovery requires a server and channel ID.");
        var operationId = Guid.NewGuid();
        var completion = new TaskCompletionSource<CloakChannelResolutionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pendingChannelResolution.Add(operationId, completion);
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
        Stream destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("Attachment destination must be writable.",
                nameof(destination));
        var operationId = Guid.NewGuid();
        var completion = new TaskCompletionSource<AttachmentOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pendingAttachments.Add(operationId, completion);
        var path = Path.Combine(mediaRoot, $"{operationId:D}.attachment");
        try
        {
            await WriteAsync(new
            {
                type = "attachment_download",
                operationId,
                nativeId = attachment.NativeId,
                scopeId = attachment.Address.ScopeId
            }, cancellationToken);
            var result = await completion.Task.WaitAsync(
                TimeSpan.FromMinutes(2), cancellationToken);
            if (!result.Succeeded)
                throw new ChannelAttachmentUnavailableException(
                    result.Error ?? "Cloak could not download the attachment.",
                    result.Retryable);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != result.ByteLength
                || info.Length > AttachmentLimits.MaxFileBytes)
                throw new ChannelAttachmentUnavailableException(
                    "Cloak returned an invalid attachment spool.", retryable: false);
            await using var source = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await source.CopyToAsync(destination, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new ChannelAttachmentUnavailableException(
                "Cloak did not report an attachment outcome before the timeout.",
                retryable: true, exception);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            throw new ChannelAttachmentUnavailableException(
                "The Cloak attachment spool is unavailable.", retryable: true,
                exception);
        }
        finally
        {
            lock (_gate) _pendingAttachments.Remove(operationId);
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception,
                    "Could not remove Cloak attachment spool {AttachmentPath}", path);
            }
        }
    }

    internal Task<ChannelVoiceSession> ReadVoiceSessionAsync(
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_status", null, cancellationToken);

    internal Task<ChannelVoiceSession> JoinVoiceAsync(
        ChannelVoiceTarget target,
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_join", target, cancellationToken);

    internal Task<ChannelVoiceSession> LeaveVoiceAsync(
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_leave", null, cancellationToken);

    // Consumes this generated audio file, including failure before dispatch.
    internal Task<ChannelVoiceSession> PlayOwnedAudioAsync(
        ChannelVoiceTarget target,
        string audioPath,
        CancellationToken cancellationToken) =>
        VoiceOperationAsync("voice_play", target, cancellationToken, audioPath);

    private async Task<ChannelVoiceSession> VoiceOperationAsync(
        string type,
        ChannelVoiceTarget? target,
        CancellationToken cancellationToken,
        string? audioPath = null)
    {
        var operationId = Guid.NewGuid();
        var completion = new TaskCompletionSource<VoiceOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = false;
        try
        {
            lock (_gate)
            {
                if (_disposed || process.HasExited || _pendingVoice.Count >= MaxPendingSends)
                    throw new ChannelAuthenticationUnavailableException("The Cloak voice bridge is stopped or has too many unresolved operations.");
                _pendingVoice.Add(operationId, completion);
            }
            await WriteAsync(new
            {
                type,
                operationId,
                scopeId = target?.ScopeId,
                conversationId = target?.ConversationId,
                audioPath
            }, cancellationToken, beforeWrite: () =>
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
            return result.Session
                ?? throw new ChannelProtocolException(
                    "Cloak returned no voice-session state.");
        }
        catch (TimeoutException exception)
        {
            throw new ChannelAuthenticationUnavailableException(
                "Cloak did not report a voice-session outcome before the timeout.",
                exception);
        }
        finally
        {
            if (!dispatched)
            {
                lock (_gate) _pendingVoice.Remove(operationId);
                if (audioPath is not null) DeleteOutboundSpools([audioPath]);
            }
        }
    }

    internal async Task WriteAsync(object value, CancellationToken cancellationToken, Action? beforeWrite = null)
    {
        var json = JsonSerializer.Serialize(value);
        if (Encoding.UTF8.GetByteCount(json) > MaxLineCharacters)
            throw new ChannelProtocolException("Cloak bridge command exceeded its size limit.");
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
            {
                if (_disposed || process.HasExited)
                    throw new ChannelAuthenticationUnavailableException(
                        "The Cloak adapter bridge is not running.");
                cancellationToken.ThrowIfCancellationRequested();
                beforeWrite?.Invoke();
            }
            await process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadOutputAsync()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length > MaxLineCharacters)
                    throw new ChannelProtocolException(
                        "Cloak bridge response exceeded its size limit.");
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions
                {
                    MaxDepth = 16,
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow
                });
                var value = document.RootElement.Clone();
                var type = value.TryGetProperty("type", out var typeValue)
                           && typeValue.ValueKind == JsonValueKind.String
                    ? typeValue.GetString() : null;
                if (type == "send_result"
                    && TryReadSendResult(value, out var deliveryId, out var result))
                {
                    TaskCompletionSource<ChannelSendResult>? completion;
                    string[]? spools;
                    lock (_gate)
                    {
                        _pending.Remove(deliveryId, out completion);
                        _pendingSpools.Remove(deliveryId, out spools);
                    }
                    if (spools is not null) DeleteOutboundSpools(spools);
                    completion?.TrySetResult(result!);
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
                    if (spools is not null) DeleteOutboundSpools(spools);
                    completion?.TrySetResult(voiceResult!);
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
                    lock (_gate) _pendingAttachments.TryGetValue(
                        attachmentOperationId, out completion);
                    // The SDK may produce this file after its caller cancelled.
                    if (completion is null)
                        DeleteOutboundSpools([Path.Combine(mediaRoot, $"{attachmentOperationId:D}.attachment")]);
                    completion?.TrySetResult(attachmentResult!);
                }
                await onEvent(value);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Cloak bridge process {ProcessId} output loop failed", process.Id);
            // A stopped reader cannot supervise sends or inbound events. Terminate
            // the child so the runtime observes an exit and performs one clean
            // backoff/restart instead of retaining a falsely-ready zombie.
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
        }
        finally
        {
            // EOF alone is not proof the child stopped using staged files.
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            string[][] spools;
            lock (_gate)
            {
                spools = _pendingSpools.Values.ToArray();
                _pendingSpools.Clear();
                foreach (var completion in _pending.Values)
                    completion.TrySetResult(new(ChannelSendOutcome.Indeterminate,
                        "The Cloak bridge stopped after delivery dispatch."));
                foreach (var completion in _pendingTyping.Values)
                    completion.TrySetResult((false,
                        "The Cloak bridge stopped before updating its typing indicator."));
                foreach (var completion in _pendingActivity.Values)
                    completion.TrySetResult((false, true,
                        "The Cloak bridge stopped before updating its activity reactions."));
                foreach (var completion in _pendingVoice.Values)
                    completion.TrySetResult(new(false, null,
                        "The Cloak bridge stopped before updating its voice session."));
                foreach (var completion in _pendingChannelResolution.Values)
                    completion.TrySetResult(new(null, true,
                        "The Cloak bridge stopped before inspecting the channel."));
                foreach (var completion in _pendingAttachments.Values)
                    completion.TrySetResult(new(false, true, null,
                        "The Cloak bridge stopped before downloading the attachment."));
                _pending.Clear();
                _pendingVoice.Clear();
            }
            foreach (var paths in spools) DeleteOutboundSpools(paths);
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
            if (!length.TryGetInt64(out var parsed) || parsed < 0
                || parsed > AttachmentLimits.MaxFileBytes) return false;
            byteLength = parsed;
        }
        var didSucceed = succeeded.GetBoolean();
        if (didSucceed != byteLength.HasValue) return false;
        result = new(didSucceed, retryable.GetBoolean(), byteLength,
            value.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String
                ? CloakBridgeLauncher.Bound(error.GetString()!, 1_000) : null);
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

    internal static bool TryReadActivityResult(
        JsonElement value,
        out Guid activityId,
        out (bool Succeeded, bool Retryable, string? Error) result)
    {
        activityId = Guid.Empty;
        result = default;
        if (!value.TryGetProperty("activityId", out var id)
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
            || session.ValueKind != JsonValueKind.Object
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
                || !DateTime.TryParse(joinedValue.GetString(), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                || parsed.Kind == DateTimeKind.Unspecified
                || !session.TryGetProperty("participants", out var participantValues)
                || participantValues.ValueKind != JsonValueKind.Array
                || participantValues.GetArrayLength() > ChannelVoiceContract.MaxParticipants
                || !TryReadBoolean(session, "mediaReady", out mediaReady)
                || !TryReadBoundString(session, "mediaState", out mediaState)
                || !TryReadBoolean(session, "canListen", out canListen)
                || !TryReadBoolean(session, "canSpeak", out canSpeak))
                return false;
            joinedAt = parsed.ToUniversalTime();
            foreach (var participant in participantValues.EnumerateArray())
            {
                if (!TryReadVoiceParticipant(participant, out var parsedParticipant))
                    return false;
                participants.Add(parsedParticipant!);
            }
        }
        result = new(true, new(status, scopeId, conversationId, joinedAt,
            participants.AsReadOnly(), mediaReady, mediaState!, canListen, canSpeak), null);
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
    {
        deliveryId = Guid.Empty;
        result = null;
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
        result = new(parsed.Value, error, code, externalMessageId);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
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
                    try
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync();
                }
            }
            if (_reader is not null) await _reader;
        }
        finally
        {
            process.Dispose();
            // This semaphore never creates a wait handle. Let GC reclaim it:
            // writers released by child exit may still be unwinding their finally.
        }
    }
}

internal sealed record VoiceOperationResult(
    bool Succeeded,
    ChannelVoiceSession? Session,
    string? Error);

internal sealed record AttachmentOperationResult(
    bool Succeeded,
    bool Retryable,
    long? ByteLength,
    string? Error);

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
