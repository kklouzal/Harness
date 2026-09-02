internal sealed class ChannelAdapterCatalog
{
    private readonly Dictionary<string, IChannelPlugin> _plugins;
    private readonly Dictionary<string, ChannelPluginDescriptor> _descriptors;

    internal ChannelAdapterCatalog(IEnumerable<IChannelPlugin> plugins)
    {
        _plugins = new Dictionary<string, IChannelPlugin>(StringComparer.Ordinal);
        _descriptors = new Dictionary<string, ChannelPluginDescriptor>(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            var descriptor = plugin.Descriptor
                ?? throw new InvalidOperationException("Channel plugin returned no descriptor.");
            var configurationFields = descriptor.ConfigurationFields
                ?? throw new InvalidOperationException(
                    $"Channel plugin '{descriptor.Type}' returned no configuration schema.");
            descriptor = descriptor with
            {
                ConfigurationFields = Array.AsReadOnly(configurationFields.ToArray())
            };
            ValidatePlugin(plugin, descriptor);
            if (!_plugins.TryAdd(descriptor.Type, plugin))
                throw new InvalidOperationException(
                    $"Channel plugin type '{descriptor.Type}' was registered more than once.");
            _descriptors.Add(descriptor.Type, descriptor);
        }
    }

    internal IReadOnlyList<IChannelPlugin> All =>
        _plugins.OrderBy(item => item.Key).Select(item => item.Value).ToArray();

    internal IReadOnlyList<ChannelPluginDescriptor> Descriptors =>
        Array.AsReadOnly(_descriptors.Values
            .OrderBy(descriptor => descriptor.Type).ToArray());

    internal bool TryGetDescriptor(string channelType, out ChannelPluginDescriptor descriptor) =>
        _descriptors.TryGetValue(channelType, out descriptor!);

    internal ChannelPluginDescriptor GetDescriptor(string channelType) =>
        _descriptors.TryGetValue(channelType, out var descriptor)
            ? descriptor
            : throw new UnsupportedChannelTypeException(channelType);

    internal bool TryResolvePlugin(string channelType, out IChannelPlugin? plugin) =>
        _plugins.TryGetValue(channelType, out plugin);

    internal IChannelPlugin ResolvePlugin(string channelType)
    {
        if (!_plugins.TryGetValue(channelType, out var plugin))
            throw new UnsupportedChannelTypeException(channelType);
        return plugin;
    }

    internal TCapability ResolveCapability<TCapability>(string channelType)
        where TCapability : class
    {
        var plugin = ResolvePlugin(channelType);
        if (plugin is TCapability capability) return capability;
        throw new UnsupportedChannelCapabilityException(channelType, typeof(TCapability).Name);
    }

    internal bool TryResolveCapability<TCapability>(
        string channelType,
        out TCapability? capability)
        where TCapability : class
    {
        capability = _plugins.TryGetValue(channelType, out var plugin)
            ? plugin as TCapability
            : null;
        return capability is not null;
    }

    private static void ValidatePlugin(
        IChannelPlugin plugin,
        ChannelPluginDescriptor descriptor)
    {
        ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor);
        ValidateCapability<IChannelInboundTextCapability>(
            plugin, descriptor, ChannelCapabilities.InboundText);
        ValidateCapability<IChannelOutboundTextCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundText);
        ValidateCapability<IChannelInboundDirectMessagesCapability>(
            plugin, descriptor, ChannelCapabilities.InboundDirectMessages);
        ValidateCapability<IChannelOutboundDirectMessagesCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundDirectMessages);
        ValidateCapability<IChannelInboundGroupMessagesCapability>(
            plugin, descriptor, ChannelCapabilities.InboundGroupMessages);
        ValidateCapability<IChannelOutboundGroupMessagesCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundGroupMessages);
        ValidateCapability<IChannelInboundThreadsCapability>(
            plugin, descriptor, ChannelCapabilities.InboundThreads);
        ValidateCapability<IChannelOutboundThreadsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundThreads);
        ValidateCapability<IChannelInboundRepliesCapability>(
            plugin, descriptor, ChannelCapabilities.InboundReplies);
        ValidateCapability<IChannelOutboundRepliesCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundReplies);
        ValidateCapability<IChannelInboundMentionsCapability>(
            plugin, descriptor, ChannelCapabilities.InboundMentions);
        ValidateCapability<IChannelOutboundMentionsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundMentions);
        ValidateCapability<IChannelOutboundRichMessagesCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundRichMessages);
        ValidateCapability<IChannelInboundAttachmentsCapability>(
            plugin, descriptor, ChannelCapabilities.InboundAttachments);
        ValidateCapability<IChannelOutboundAttachmentsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundAttachments);
        ValidateCapability<IChannelInboundReactionsCapability>(
            plugin, descriptor, ChannelCapabilities.InboundReactions);
        ValidateCapability<IChannelOutboundReactionsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundReactions);
        ValidateCapability<IChannelInboundMessageEditsCapability>(
            plugin, descriptor, ChannelCapabilities.InboundMessageEdits);
        ValidateCapability<IChannelOutboundMessageEditsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundMessageEdits);
        ValidateCapability<IChannelInboundMessageDeletesCapability>(
            plugin, descriptor, ChannelCapabilities.InboundMessageDeletes);
        ValidateCapability<IChannelOutboundMessageDeletesCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundMessageDeletes);
        ValidateCapability<IChannelInboundReadReceiptsCapability>(
            plugin, descriptor, ChannelCapabilities.InboundReadReceipts);
        ValidateCapability<IChannelOutboundReadReceiptsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundReadReceipts);
        ValidateCapability<IChannelOutboundTypingIndicatorsCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundTypingIndicators);
        ValidateCapability<IChannelOutboundPresenceCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundPresence);
        ValidateCapability<IChannelOutboundStreamingCapability>(
            plugin, descriptor, ChannelCapabilities.OutboundStreaming);
        ValidateCapability<IChannelHealthCapability>(
            plugin, descriptor, ChannelCapabilities.Health);
        ValidateCapability<IChannelAuthenticationCapability>(
            plugin, descriptor, ChannelCapabilities.Authentication);
        ValidateCapability<IChannelInteractiveAuthenticationCapability>(
            plugin, descriptor, ChannelCapabilities.InteractiveAuthentication);
        ValidateCapability<IChannelVoiceControlCapability>(
            plugin, descriptor, ChannelCapabilities.VoiceControl);
        if ((plugin is IChannelBindingDiscoveryCapability)
            != (descriptor.BindingPresentation?.DiscoverTopology == true))
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' binding topology discovery descriptor and implementation disagree.");
    }

    private static void ValidateCapability<TCapability>(
        IChannelPlugin plugin,
        ChannelPluginDescriptor descriptor,
        ChannelCapabilities flag)
    {
        var advertised = descriptor.Supports(flag);
        var implemented = plugin is TCapability;
        if (advertised != implemented)
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' capability '{flag}' is " +
                $"advertised={advertised} but implemented={implemented}.");
    }
}

internal sealed class UnsupportedChannelTypeException(string channelType)
    : InvalidOperationException($"Channel type '{channelType}' is not supported.");

internal sealed class UnsupportedChannelCapabilityException(
    string channelType,
    string capability)
    : InvalidOperationException(
        $"Channel type '{channelType}' does not support capability '{capability}'.");
