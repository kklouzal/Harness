using Npgsql;

_ = RuntimeIdentity.Current;

if (args.Length > 0 && args[0] == ExecSandbox.InvocationArgument)
{
    Environment.ExitCode = ExecSandbox.Run(args);
    return;
}
if (args.Length > 0 && args[0] == ExecRuntimeHost.InvocationArgument)
{
    await ExecRuntimeHost.RunAsync(args);
    return;
}
if (args.Length > 0 && args[0] == NativeWorkerHost.InvocationArgument)
{
    await NativeWorkerHost.RunAsync();
    return;
}
if (AccountOperatorCommand.Handles(args))
{
    Environment.ExitCode = await AccountOperatorCommand.RunAsync(args);
    return;
}
if (HttpsOperatorCommand.Handles(args))
{
    Environment.ExitCode = await HttpsOperatorCommand.RunAsync(args);
    return;
}
if (ExecutionCheckCommand.Handles(args))
{
    Environment.ExitCode = await ExecutionCheckCommand.RunAsync(args);
    return;
}
if (args.Length > 0 && args[0] == DatabaseInitializer.MigrateArgument)
{
    Environment.ExitCode = await DatabaseInitializer.RunMigrationAsync();
    return;
}
// The root rotator's CronJob (docs/companion.md#root-rotator): holds none of the server's
// configuration, so this returns before the web host reads any of it.
if (args.Length > 0 && args[0] == RootRotatorHost.InvocationArgument)
{
    Environment.ExitCode = await RootRotatorHost.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
// Framework request-start/finish messages include the unredacted URL, which can carry voice-reply audio tickets.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = AttachmentLimits.MaxMultipartBytes;
    options.ValueLengthLimit = 16 * 1024;
});
builder.Services.AddApiErrors();
builder.Services.AddScoped<CurrentIdentity>();
builder.Services.AddHarnessAccounts();
builder.Services.AddSingleton<AccountLinks>();
builder.Services.AddSingleton<AccountResetStore>();
builder.Services.AddSingleton<AccountMailService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AccountMailService>());
builder.Services.AddSingleton<OwnerWorkFence>();
builder.Services.AddSingleton<AccountLifecycleWakeSignal>();
builder.Services.AddSingleton<AccountPurge>();
builder.Services.AddSingleton<AccountLifecycle>();
builder.Services.AddHostedService<AccountLifecycleWorker>();
builder.Services.AddSingleton<DatabaseInitializationReadiness>();
builder.Services.AddSingleton<ServerRecoveryReadiness>();
builder.Services.AddHostedService<DatabaseInitializer>();
builder.Services.AddSingleton<ProviderRetirementProcessor>();
builder.Services.AddHostedService<ProviderMaintenanceWorker>();
builder.Services.AddSingleton(sp => WorkspaceSettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
// The coding store is the execution-root source: a conversation with a coding row runs in its
// worktree, every other conversation in its agent workspace.
builder.Services.AddSingleton(sp => new CodingStore(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<ICodingRootSource>(sp => sp.GetRequiredService<CodingStore>());
builder.Services.AddSingleton<IPendingConversationRewindSource>(sp => sp.GetRequiredService<CodingStore>());
builder.Services.AddSingleton<CodingConversationGates>();
builder.Services.AddSingleton<GitEngine>();
builder.Services.AddSingleton<CodingService>();
// Project terminals (docs/coding.md#project-terminals): user PTYs in coding worktrees.
builder.Services.AddSingleton<CodingTerminalService>();
builder.Services.AddHostedService<CodingTerminalSweeper>();
builder.Services.AddSingleton<CodingRunHooks>();
builder.Services.AddSingleton<CodingMaintenance>();
// Channel replies of coding runs carry the turn's change summary (docs/channels.md#coding-bindings).
builder.Services.AddSingleton<IChannelTurnChangeSource, CodingChannelReplies>();
builder.Services.AddHostedService<CodingMaintenanceWorker>();
builder.Services.AddSingleton<ExecutionRootResolver>();
// Remote (NFS/SMB) project storage through the privileged storage-mount helper; the projects
// store lists remote projects, and ProjectStorage gates every server-side access to a tree.
builder.Services.AddSingleton(sp => ProjectStorageSettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<IStorageHelper>(sp => new StorageHelperClient(sp.GetRequiredService<ProjectStorageSettings>()));
builder.Services.AddSingleton<ProjectStorageCredentialStore>();
builder.Services.AddSingleton<IRemoteProjectSource>(sp => sp.GetRequiredService<CodingStore>());
builder.Services.AddSingleton<RemoteRootStore>();
builder.Services.AddSingleton<IRemoteRootApprovals>(sp => sp.GetRequiredService<RemoteRootStore>());
builder.Services.AddSingleton<ProjectStorage>();
builder.Services.AddSingleton<IProjectTreeGate>(sp => sp.GetRequiredService<ProjectStorage>());
builder.Services.AddHostedService<ProjectStorageMonitor>();
builder.Services.AddSingleton(sp => CompactionPolicySettings.FromConfiguration(
    sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<ProviderCredentialStore>();
builder.Services.AddSingleton<IProviderCredentialSource>(sp => sp.GetRequiredService<ProviderCredentialStore>());
builder.Services.AddProviderHttpClients();
builder.Services.AddSingleton<RuntimeSettingsStore>();
builder.Services.AddSingleton<IRuntimeSettingsStore>(sp => sp.GetRequiredService<RuntimeSettingsStore>());
builder.Services.AddSingleton<IRuntimeSettingsAccessor>(sp => sp.GetRequiredService<RuntimeSettingsStore>());
builder.Services.AddSingleton<ProviderStatusProbe>();
builder.Services.AddSingleton<MemoryStore>();
builder.Services.AddSingleton<ActiveMemoryService>();
builder.Services.AddSingleton<EmbeddingSpaceGuard>();
builder.Services.AddSingleton(sp => new ProviderPurposeCheck(ConfigurationValue.Required(
        sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres"), "ConnectionStrings:Postgres"),
    sp.GetRequiredService<ProviderAdapterCatalog>(), sp.GetRequiredService<MemoryIndexWakeSignal>(), sp.GetRequiredService<ILogger<ProviderPurposeCheck>>()));
builder.Services.AddSingleton(sp => new StorageGovernanceStore(
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ExecutionRootResolver>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => new MemoryWikiStore(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<MemoryWikiWakeSignal>();
builder.Services.AddSingleton(sp => new MemoryEditQueue(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<MemoryWikiWakeSignal>(),
    sp.GetRequiredService<UserNotificationBroadcaster>()));
builder.Services.AddSingleton(sp => new MemoryMaintenanceStore(
    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<MemoryMaintenanceCoordinator>();
builder.Services.AddHostedService<MemoryIndexWorker>();
builder.Services.AddSingleton<ActiveMemoryCalibrationWakeSignal>();
builder.Services.AddHostedService<ActiveMemoryCalibrationWorker>();
builder.Services.AddSingleton<SavedOutputRetention>();
builder.Services.AddHostedService<StorageGovernanceWorker>();
builder.Services.AddHostedService<MemoryCuratorWorker>();
builder.Services.AddSingleton<ProviderRegistryStore>();
builder.Services.AddSingleton<IProviderRegistryReader>(sp => sp.GetRequiredService<ProviderRegistryStore>());
builder.Services.AddSingleton(services => new SkillStore(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(services => new SkillOutcomeStore(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(services => new SkillMatchPass(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<SkillOutcomeStore>()));
builder.Services.AddSingleton<SkillProviderActivity>();
builder.Services.AddSingleton<SkillLearningStore>();
builder.Services.AddSingleton(services => new SkillCurationQueue(services.GetRequiredService<IConfiguration>(),
    services.GetRequiredService<SkillOutcomeStore>(), services.GetRequiredService<SkillLearningStore>()));
builder.Services.AddHostedService<SkillLearningWorker>();
builder.Services.AddSingleton<WebSearchSettingsStore>();
builder.Services.AddSingleton(_ => new BraveSearchClient());
builder.Services.AddSingleton<WebSearchService>();
builder.Services.AddSingleton<WebFetchService>();
builder.Services.AddSingleton<EbaySettingsStore>();
builder.Services.AddSingleton(services => new EbayClient(services.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<EbayService>();
builder.Services.AddSingleton<MemoryIndexWakeSignal>();
builder.Services.AddSingleton<ICodexProviderReconciler, CodexProviderReconciler>();
builder.Services.AddSingleton<IProviderAuthenticationReconciler, CodexAuthenticationReconciler>();
builder.Services.AddSingleton<ProviderAuthenticationReconcilerCatalog>();
builder.Services.AddSingleton<ThinkingControlDiscovery>();
builder.Services.AddSingleton<OpenAiCompatibleContextService>();
builder.Services.AddSingleton<TensorFoldContextService>();
builder.Services.AddSingleton<TensorFoldServerStatsReader>();
builder.Services.AddSingleton(sp => new BackgroundProviderLoadGate(sp.GetRequiredService<TensorFoldServerStatsReader>(),
    sp.GetRequiredService<ILogger<BackgroundProviderLoadGate>>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ProviderOutageTracker>(), sp.GetRequiredService<RunProviderPlaces>()));
// Pause on provider outage (ProviderOutage.cs): one tracker per provider, shared by runs and background work.
builder.Services.AddSingleton<IProviderOutageStore, ProviderOutageStore>();
builder.Services.AddSingleton<IProviderOutageProbe, ProviderOutageProbe>();
builder.Services.AddSingleton(sp => new ProviderOutageTracker(sp.GetRequiredService<IProviderOutageProbe>(),
    sp.GetRequiredService<IProviderOutageStore>(), sp.GetRequiredService<ILogger<ProviderOutageTracker>>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<RunProviderPauses>();
builder.Services.AddSingleton<LlamaCppRequestSlotResolver>();
builder.Services.AddSingleton<OpenAiChatTransport>();
builder.Services.AddSingleton<OpenAiEmbeddingTransport>();
builder.Services.AddSingleton<OpenAiSpeechTransport>();
builder.Services.AddSingleton<VoiceExpressionSelector>();
builder.Services.AddHttpClient(VoiceExpressionSelector.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
builder.Services.AddSingleton<Automatic1111Transport>();
builder.Services.AddSingleton<GradioAudioTransport>();
builder.Services.AddSingleton<LlamaCppRerankTransport>();
// Usage statistics (docs/usage.md): every model call the provider adapters send is counted here.
builder.Services.AddSingleton<ProviderCallRecorder>();
// Native providers run only in each owner's Pod. These reach them through its typed bridge.
builder.Services.AddSingleton<INativeProviderMetadata, NativeProviderMetadataStore>();
builder.Services.AddSingleton<NativeLoginRegistry>();
builder.Services.AddSingleton(sp => new CodexWorkerProviderAdapter(sp.GetRequiredService<IOwnerRuntimes>(), sp.GetRequiredService<INativeProviderMetadata>(),
    sp.GetRequiredService<NativeLoginRegistry>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<OwnerRuntimeSettings>()?.NativeImage,
    sp.GetRequiredService<ProviderCallRecorder>()));
builder.Services.AddSingleton(sp => new ClaudeCodeWorkerProviderAdapter(sp.GetRequiredService<IOwnerRuntimes>(), sp.GetRequiredService<INativeProviderMetadata>(),
    sp.GetRequiredService<NativeLoginRegistry>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<OwnerRuntimeSettings>()?.NativeImage,
    sp.GetRequiredService<ProviderCallRecorder>()));
builder.Services.AddSingleton<IProviderPlugin, LlamaCppProviderAdapter>();
builder.Services.AddSingleton<IProviderPlugin, VllmProviderAdapter>();
builder.Services.AddSingleton<IProviderPlugin, TensorFoldProviderAdapter>();
builder.Services.AddSingleton<NativeWorkerProviderAdapter>(sp => sp.GetRequiredService<CodexWorkerProviderAdapter>());
builder.Services.AddSingleton<NativeWorkerProviderAdapter>(sp => sp.GetRequiredService<ClaudeCodeWorkerProviderAdapter>());
builder.Services.AddSingleton<IProviderPlugin>(sp => sp.GetRequiredService<CodexWorkerProviderAdapter>());
builder.Services.AddSingleton<IProviderPlugin>(sp => sp.GetRequiredService<ClaudeCodeWorkerProviderAdapter>());
builder.Services.AddSingleton<IProviderPlugin, OpenAiSpeechToTextProviderAdapter>();
builder.Services.AddSingleton<IProviderPlugin, OpenAiTextToSpeechProviderAdapter>();
builder.Services.AddSingleton<IProviderPlugin, Automatic1111ProviderAdapter>();
builder.Services.AddSingleton<IProviderPlugin, StableAudioMusicProviderAdapter>();
builder.Services.AddSingleton<IProviderPlugin, StableAudioSoundEffectsProviderAdapter>();
builder.Services.AddSingleton(sp => new ProviderAdapterCatalog(sp.GetServices<IProviderPlugin>()));
builder.Services.AddSingleton<ProviderPluginDescriptorCatalog>();
builder.Services.AddSingleton<ProviderSpeechService>();
builder.Services.AddSingleton<EsphomeVoiceStore>();
builder.Services.AddSingleton<EsphomeVoicePresence>();
builder.Services.AddSingleton<EsphomeVoiceChangeSignal>();
builder.Services.AddSingleton<EsphomeVoiceTurns>();
builder.Services.AddSingleton<EsphomeReplyAudio>();
builder.Services.AddHostedService<EsphomeVoiceRuntime>();
builder.Services.AddSingleton<ProviderImageGenerationService>();
builder.Services.AddSingleton<ProviderVideoGenerationService>();
builder.Services.AddSingleton<ProviderAudioGenerationService>();
builder.Services.AddSingleton<AudioSourceResolver>();
builder.Services.AddSingleton<AssistantAttachmentService>();
builder.Services.AddSingleton(sp => new ChannelAdapterCatalog(sp.GetServices<IChannelPlugin>()));
builder.Services.AddSingleton<ChannelPluginDescriptorCatalog>();
builder.Services.AddSingleton<ChannelConversationControl>();
builder.Services.AddSingleton<ChannelSubconversationRouter>();
builder.Services.AddSingleton<IChannelConversationControl>(sp =>
    sp.GetRequiredService<ChannelConversationControl>());
builder.Services.AddSingleton<CloakAdapterSettings>();
builder.Services.AddSingleton<CloakSpoolOwnership>();
builder.Services.AddSingleton<CloakCredentialStore>();
builder.Services.AddSingleton<ICloakBridgeLauncher, CloakBridgeLauncher>();
builder.Services.AddSingleton<ChannelRuntimeWakeSignal>();
builder.Services.AddSingleton<ChannelTransportWakeSignal>();
builder.Services.AddSingleton<ChannelInboxWakeSignal>();
builder.Services.AddSingleton<ChannelVoiceOutboxWakeSignal>();
builder.Services.AddSingleton<ChannelTypingWakeSignal>();
builder.Services.AddSingleton<ChannelActivityWakeSignal>();
builder.Services.AddSingleton<ChannelVoiceActivityWakeSignal>();
builder.Services.AddSingleton<ChannelVoiceActivityLog>();
builder.Services.AddSingleton<ChannelKnownNames>();
builder.Services.AddSingleton<ChannelMcpElicitationCardWakeSignal>();
builder.Services.AddSingleton<ChannelBindingNameBackfillSignal>();
builder.Services.AddSingleton<ChannelTopologyWakeSignal>();
builder.Services.AddSingleton<RunActivityTracker>();
builder.Services.AddSingleton<ChannelInboxStore>();
builder.Services.AddSingleton<ChannelLifecycleWakeSignal>();
builder.Services.AddSingleton<ChannelRouteLifecycle>();
builder.Services.AddSingleton<ChannelMessageMutationService>();
builder.Services.AddSingleton<ChannelAttachmentIngressService>();
builder.Services.AddSingleton<ChannelOutboxStore>();
builder.Services.AddSingleton<ChannelTopologyStore>();
builder.Services.AddSingleton<ChannelVoiceOutboxStore>();
builder.Services.AddSingleton<ChannelVoiceLiveReplies>();
builder.Services.AddSingleton<ChannelVoiceIngressQueue>();
builder.Services.AddSingleton<ChannelVoiceContextStore>();
builder.Services.AddSingleton<IChannelVoicePresence>(services => services.GetRequiredService<ChannelVoiceContextStore>().Presence);
builder.Services.AddSingleton<ChannelReplyRoster>();
builder.Services.AddSingleton<ChannelVoiceContextAuthorization>();
// One command registry for web and channels. Feature modules add commands with
// AddSingleton<ICommandModule, ...>(); the interpolation policy is the deny-rule seam.
builder.Services.AddSingleton<ICommandModule, BuiltInCommands>();
builder.Services.AddSingleton<ICommandModule, CodingCommands>();
builder.Services.AddSingleton<SideQuestionService>();
builder.Services.AddSingleton<ICommandModule, SideQuestionCommands>();
builder.Services.AddSingleton<ICommandModule, GoalCommands>();
builder.Services.AddSingleton<ICommandInterpolationPolicy, ToolPolicyCommandInterpolationPolicy>();
builder.Services.AddSingleton<CommandInterpolationRunner>();
builder.Services.AddSingleton(sp => new CommandExecutionRoots(
    new Lazy<ExecutionRootResolver>(sp.GetRequiredService<ExecutionRootResolver>),
    new Lazy<CodingRunHooks>(sp.GetRequiredService<CodingRunHooks>)));
builder.Services.AddSingleton<CommandTemplateStore>();
builder.Services.AddSingleton<CommandTemplateExpander>();
builder.Services.AddSingleton<CommandTemplateCatalog>();
builder.Services.AddSingleton<AttachmentStaging>();
builder.Services.AddSingleton<CommandRegistry>();
// Read when a bridge starts: adapter discovery at startup must not build the registry graph.
builder.Services.AddSingleton(sp => new Lazy<ChannelNativeCommandSet>(
    () => sp.GetRequiredService<CommandRegistry>().NativeChannelCommands));
builder.Services.AddSingleton<ChannelCommandService>();
builder.Services.AddSingleton<CloakRuntimeControl>();
builder.Services.AddSingleton<CloakRuntimeHost>();
builder.Services.AddSingleton<ICloakMediaTransport>(sp => sp.GetRequiredService<CloakRuntimeHost>());
builder.Services.AddSingleton<ICloakBotStateWriter>(sp => sp.GetRequiredService<CloakRuntimeHost>());
builder.Services.AddSingleton<IChannelVoicePlayer>(sp => sp.GetRequiredService<CloakRuntimeHost>());
builder.Services.AddSingleton<ICloakToolService, CloakToolService>();
builder.Services.AddSingleton<IChannelRuntimeTransport>(sp =>
    sp.GetRequiredService<CloakRuntimeHost>());
builder.Services.AddSingleton<ChannelRuntimeTransportCatalog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CloakRuntimeHost>());
builder.Services.AddSingleton<VoiceSidechatAdmission>();
builder.Services.AddSingleton<ChannelReplyAdmission>();
builder.Services.AddSingleton<ChannelChatterNotifier>();
builder.Services.AddHostedService<ChannelInboxWorker>();
builder.Services.AddHostedService<ChannelTypingWorker>();
builder.Services.AddHostedService<ChannelActivityWorker>();
// Cloak notices for runs paused on a provider outage (ChannelOutageNotices.cs); it attaches to RunProviderPauses.
builder.Services.AddSingleton<ChannelOutageNotices>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChannelOutageNotices>());
builder.Services.AddHostedService<ChannelMcpElicitationCardWorker>();
// Channel names filled in after a connection becomes ready (ChannelBindingNames.BackfillAsync).
builder.Services.AddHostedService<ChannelBindingNameBackfill>();
builder.Services.AddHostedService<ChannelOutboxWorker>();
builder.Services.AddHostedService<ChannelTopologyWorker>();
builder.Services.AddHostedService<ChannelLifecycleWorker>();
builder.Services.AddSingleton(sp => new ChannelVoicePlaybackStops(sp.GetRequiredService<CloakRuntimeHost>().StopVoicePlaybackAsync));
builder.Services.AddHostedService<ChannelVoiceOutboxWorker>();
builder.Services.AddHostedService<ChannelVoiceActivityWorker>();
builder.Services.AddHostedService<ChannelVoiceIngressWorker>();
builder.Services.AddSingleton<IChannelPlugin, CloakChannelAdapter>();
builder.Services.AddSingleton<ChannelMcpElicitationPresenter>();
builder.Services.AddSingleton<IMcpElicitationObserver>(sp => sp.GetRequiredService<ChannelMcpElicitationPresenter>());
builder.Services.AddSingleton<IDeviceConfirmationObserver>(sp => sp.GetRequiredService<ChannelMcpElicitationPresenter>());
builder.Services.AddSingleton<ProviderCompactionService>();
builder.Services.AddSingleton<PromptTokenBounds>();
builder.Services.AddSingleton<ConversationContextService>();
builder.Services.AddSingleton<ToolPairCompactionMaintenance>();
builder.Services.AddSingleton<ConversationCompactionMaintenance>();
builder.Services.AddSingleton<ManualConversationCompactionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ManualConversationCompactionService>());
builder.Services.AddSingleton<RuntimeContextStatusService>();
builder.Services.AddSingleton<ContextStatusService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AssistantDeltaBroadcaster>();
builder.Services.AddSingleton<UserNotificationBroadcaster>();
builder.Services.AddSingleton(sp => WebPushSettings.FromConfiguration(
    sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => HttpsAutomationSettings.FromConfiguration(
    sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => sp.GetRequiredService<HttpsAutomationSettings>().CreateApiClient());
builder.Services.AddSingleton<CompanionInstanceStore>();
builder.Services.AddSingleton<IHttpsAutomationState>(sp => sp.GetRequiredService<CompanionInstanceStore>());
builder.Services.AddSingleton<IManagedHostnameSource>(sp => sp.GetRequiredService<CompanionInstanceStore>());
builder.Services.AddSingleton<CompanionTrustView>();
builder.Services.AddSingleton<KubernetesHttpsAutomation>();
builder.Services.AddSingleton<IHttpsAutomation>(sp =>
    sp.GetRequiredService<KubernetesHttpsAutomation>());
// Native desktop companions (docs/companion.md): device registry, issuance through cert-manager,
// the device router, and the trust lifecycle. The router is the interface node routing calls.
builder.Services.AddSingleton<CompanionDeviceStore>();
builder.Services.AddSingleton<CompanionPayloadStore>();
builder.Services.AddSingleton<CompanionClientAuthenticator>();
builder.Services.AddSingleton<ICompanionCertificateSigner>(sp =>
    new KubernetesCertificateSigner(sp.GetRequiredService<HttpsAutomationSettings>(), sp.GetRequiredService<KubernetesApiClient>()));
builder.Services.AddSingleton<CompanionEnrollmentService>();
builder.Services.AddSingleton<ICompanionRouterPersistence, CompanionRouterPersistence>();
builder.Services.AddSingleton(sp => new CompanionDeviceRouter(
    sp.GetRequiredService<ICompanionRouterPersistence>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<CompanionDeviceRouter>>()));
builder.Services.AddSingleton<ICompanionDeviceRouter>(sp => sp.GetRequiredService<CompanionDeviceRouter>());
builder.Services.AddSingleton<CompanionDeviceManagement>();
// Node routing, device tools and model-sized media (docs/companion.md#nodes).
builder.Services.AddSingleton<INodeBookSource, CompanionNodeBookSource>();
builder.Services.AddSingleton<NodeDirectory>();
builder.Services.AddSingleton<IDeviceCallJournal, PostgresDeviceCallJournal>();
builder.Services.AddSingleton<MediaMemoryGate>(_ => new MediaMemoryGate());
builder.Services.AddSingleton<MediaAdmission>();
builder.Services.AddSingleton<DeviceJobWakeSignal>();
builder.Services.AddSingleton<DeviceJobSupervisor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceJobSupervisor>());
builder.Services.AddSingleton<DeviceConfirmationService>();
builder.Services.AddSingleton<NodeToolService>();
// SSH hosts (docs/design/ssh-implementation.md).
builder.Services.AddSingleton(sp => new SshStore(ConfigurationValue.Required(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres"), "ConnectionStrings:Postgres")));
builder.Services.AddSingleton<SshProxyRelay>();
builder.Services.AddSingleton<SshSessions>();
builder.Services.AddSingleton<SshService>();
builder.Services.AddSingleton<FeedbackStore>();
builder.Services.AddSingleton<FeedbackCurationStore>();
builder.Services.AddSingleton(services => new FeedbackSourceSnapshot(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<FeedbackCurator>();
builder.Services.AddSingleton<FeedbackCurationWakeSignal>();
builder.Services.AddHostedService<FeedbackCurationWorker>();
builder.Services.AddHostedService<MediaRetentionService>();
builder.Services.AddSingleton(sp => new CompanionTrustBundleClient(
    sp.GetRequiredService<HttpsAutomationSettings>().Namespace, sp.GetRequiredService<KubernetesApiClient>()));
builder.Services.AddHostedService<CompanionLifecycleWorker>();
builder.Services.AddSingleton(_ => new SseBaselineIdGenerator());
builder.Services.AddSingleton<RunWorkerWakeSignal>();
builder.Services.AddSingleton<RunExecutionSettlement>();
builder.Services.AddSingleton<VllmLoadReader>();
builder.Services.AddSingleton<RunProviderPlaces>();
builder.Services.AddSingleton<ConversationDeletionSettlement>();
builder.Services.AddSingleton<ConversationTurnAdmissionService>();
builder.Services.AddSingleton<ConversationTurnEditService>();
builder.Services.AddSingleton<ConversationBranchService>();
builder.Services.AddSingleton<ConversationWakeSignal>();
builder.Services.AddSingleton<SubagentWakeSignal>();
builder.Services.AddSingleton<ConversationWakeStore>();
builder.Services.AddSingleton<CronJobWakeSignal>();
builder.Services.AddSingleton<RunCancellationCoordinator>();
builder.Services.AddSingleton<RunSteeringCoordinator>();
builder.Services.AddSingleton<RunSteeringService>();
builder.Services.AddSingleton<ConversationTurnQueueService>();
builder.Services.AddSingleton<CronJobStore>();
builder.Services.AddSingleton<HeartbeatStore>();
builder.Services.AddSingleton<HeartbeatAdmission>();
builder.Services.AddSingleton<CronDelivery>();
builder.Services.AddSingleton<DenyRuleStore>();
builder.Services.AddSingleton(_ => BashParserLibrary.FromApplicationDirectory());
// Order matters: an offline project's calls are refused before any other policy reads its tree.
builder.Services.AddSingleton<IToolCallPolicy, ProjectStorageToolPolicy>();
builder.Services.AddSingleton<IToolCallPolicy, ChannelToolsPolicy>();
builder.Services.AddSingleton<IToolCallPolicy, PlanModeToolPolicy>();
builder.Services.AddSingleton<DenyRuleToolPolicy>();
builder.Services.AddSingleton<IToolCallPolicy>(sp => sp.GetRequiredService<DenyRuleToolPolicy>());
builder.Services.AddSingleton<ToolCallPolicyChain>();
builder.Services.AddSingleton<SubagentStore>();
// Before the run worker: MCP elicitations and device confirmations a previous process left pending are
// closed before any run can create new ones (hosted services start in registration order).
builder.Services.AddHostedService(sp => sp.GetRequiredService<McpElicitationService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceConfirmationService>());
builder.Services.AddHostedService<RunWorker>();
builder.Services.AddHostedService<RunCancellationListener>();
builder.Services.AddHostedService<ConversationDirectoryListener>();
builder.Services.AddHostedService<SubagentWorker>();
builder.Services.AddHostedService<ConversationWakeWorker>();
builder.Services.AddHostedService<CronJobWorker>();
builder.Services.AddHostedService<CronJobRetirementWorker>();
builder.Services.AddHostedService<CronDeliveryWorker>();
// One instance, hosted and resolvable: the test-notification route sends through the worker that owns the push transport.
builder.Services.AddSingleton<UserNotificationWakeSignal>();
builder.Services.AddSingleton<UserNotificationWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<UserNotificationWorker>());
builder.Services.AddSingleton<ExecJobWakeSignal>();
var execScheduling = ExecJobSchedulingPolicy.Read(builder.Configuration);
builder.Services.AddSingleton(execScheduling);
builder.Services.AddSingleton<ExecJobCancellationCoordinator>();
builder.Services.AddSingleton<ExecJobStore>();
builder.Services.AddSingleton<ExecJobRecovery>();
// One on-demand Pod per owner (docs/execution.md). Without Execution settings (Compose) every operation that needs
// execution reports it plainly: nothing runs on the server or in another owner's runtime.
builder.Services.AddOwnerRuntimes(OwnerRuntimeSettings.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<GitRunnerClient>();
builder.Services.AddSingleton(_ => LanguagePackCatalog.LoadShipped());
builder.Services.AddSingleton(sp => new LanguagePackStore(sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Language packs require the PostgreSQL connection string.")));
builder.Services.AddSingleton(sp => new LanguagePackInstaller(
    LanguagePackFiles.FromConfiguration(sp.GetRequiredService<IConfiguration>()),
    new LanguagePackDownloader(LanguagePackDownloader.CreateTransport())));
builder.Services.AddSingleton<LanguagePackManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LanguagePackManager>());
builder.Services.AddSingleton(sp => new LanguageToolService(sp.GetRequiredService<LanguagePackManager>(),
    sp.GetRequiredService<IOwnerRuntimes>(), sp.GetRequiredService<CodingStore>().GetLanguageSettingsAsync));
// Project-wide diagnostics (docs/language-packs.md#project-wide-diagnostics): on-demand analyses of coding
// worktrees, one at a time, cached for the turn frame, the diagnostics tool's project scope and the Problems view.
builder.Services.AddSingleton<IProjectCheckRunner>(sp => new LanguagePackProjectChecks(sp.GetRequiredService<LanguagePackManager>(),
    sp.GetRequiredService<IOwnerRuntimes>()));
builder.Services.AddSingleton(sp => new ProjectDiagnosticsStore(sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Project diagnostics require the PostgreSQL connection string.")));
builder.Services.AddSingleton<IProjectAnalysisExecutor, ProjectAnalysisExecutor>();
builder.Services.AddSingleton<ProjectDiagnosticsScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProjectDiagnosticsScheduler>());
builder.Services.AddSingleton<ProjectDiagnosticsService>();
builder.Services.AddSingleton<ExecJobWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExecJobWorker>());
builder.Services.AddSingleton<ForegroundCommands>();
// GitHub upstream and pull requests; the coding store is the upstream's project directory.
builder.Services.AddSingleton<IUpstreamProjectDirectory, CodingUpstreamDirectory>();
builder.Services.AddSingleton(UpstreamEndpoints.GitHub);
builder.Services.AddSingleton<CredentialProtector>();
builder.Services.AddSingleton(sp => new UpstreamCredentialProtector(sp.GetRequiredService<CredentialProtector>()));
builder.Services.AddSingleton<UpstreamStore>();
builder.Services.AddSingleton<UpstreamGitRunner>();
builder.Services.AddSingleton<GitHubClient>();
builder.Services.AddSingleton<UpstreamWakeSignal>();
builder.Services.AddSingleton<UpstreamService>();
builder.Services.AddSingleton<ICommandModule, UpstreamCommands>();
// MCP client (docs/mcp.md): remote servers only, connections held by this process.
builder.Services.AddSingleton<McpStore>();
builder.Services.AddSingleton<McpSelectionStore>();
builder.Services.AddSingleton<IMcpClientFactory>(_ => new McpSdkClientFactory(McpHttp.AddressPolicy.Production));
builder.Services.AddSingleton<McpOAuthSettings>();
builder.Services.AddSingleton<McpOAuthRefreshGates>();
builder.Services.AddSingleton<McpConnectionManager>();
builder.Services.AddSingleton<McpOAuthService>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, McpOAuthCallbackRefusal>();
builder.Services.AddSingleton<McpServerViews>();
builder.Services.AddSingleton<McpElicitationService>();
builder.Services.AddSingleton<McpToolExecutor>();
builder.Services.AddSingleton<McpPromptCatalog>();
builder.Services.AddSingleton<McpResourceService>();
builder.Services.AddSingleton<ICommandModule, McpCommands>();
builder.Services.AddHostedService<UpstreamWorker>();
builder.Services.AddHostedService<BackgroundWorkWatch>();

var app = builder.Build();
// Settings an earlier version kept per account become the instance's once, here, before anything reads them.
if (app.Services.GetRequiredService<WebSearchSettingsStore>().AdoptLegacyState() is { } webSearchAdoption)
    app.Logger.LogError(webSearchAdoption, "Web Search settings from an earlier version were not adopted; Web Search reads answer unavailable until an operator resolves it and restarts the server.");
// Channel descriptors are a startup contract. Force the otherwise-lazy singleton
// graph to snapshot and validate every installed plugin before serving requests.
_ = app.Services.GetRequiredService<ChannelPluginDescriptorCatalog>().All;
// API bodies are owner data that is re-read on every use: keep them out of browser
// and intermediary caches unless an endpoint states its own policy (attachments, SSE).
app.Use((context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api", StringComparison.Ordinal))
        context.Response.OnStarting(static state =>
        {
            var headers = ((HttpResponse)state).Headers;
            if (!headers.ContainsKey("Cache-Control")) headers.CacheControl = "no-store";
            return Task.CompletedTask;
        }, context.Response);
    return next(context);
});
// Every request except the probes must carry the web proxy's key (ApiProxyKeyGate.cs);
// startup fails when the key is not configured.
app.Use(ApiProxyKeyGate.FromConfiguration(app.Configuration,
    app.Services.GetRequiredService<ILogger<ApiProxyKeyGate>>()).InvokeAsync);
// DNS-rebinding and cross-site refusal for every owner route (OwnerOriginGate.cs).
app.Use(OwnerOriginGate.FromConfiguration(app.Configuration,
    app.Services.GetRequiredService<IManagedHostnameSource>(),
    app.Services.GetRequiredService<ILogger<OwnerOriginGate>>()).InvokeAsync);
app.UseApiErrors();
app.UseHarnessAccounts();
// WebSockets exist for one route only: a device's control connection.
app.UseWhen(
    context => string.Equals(context.Request.Path.Value, "/api/companion/connect", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseWebSockets());

app.MapGet("/api/health/live", () => Results.Ok(new { status = "live", runtime = RuntimeIdentity.Current })).AllowAnonymous();
// Passive, and only the caller's own environment: a stopped one reports stopped and is not started to ask.
app.MapGet("/api/runtime", async (IOwnerRuntimes owners, CurrentIdentity identity, CancellationToken cancellationToken) =>
{
    var execution = owners.TryRunning(identity.User.Id);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(TimeSpan.FromSeconds(1));
    RuntimeLifecycleSnapshot? snapshot = null;
    try { if (execution is not null) snapshot = await execution.GetLifecycleAsync(deadline.Token); }
    catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
        exception is HttpRequestException or IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or OperationCanceledException)
    {
        // Public diagnostics explicitly report unavailable; no invented runtime identity.
    }
    // The owner's environment as the coordinator holds it: a quarantine (its previous Pod's end is not proved) needs an
    // Administrator, which the web says where commands and terminals are refused for it.
    var environment = await owners.GetStatusAsync(identity.User.Id, cancellationToken);
    return Results.Ok(new
    {
        server = RuntimeIdentity.Current,
        environment = new { state = environment.State, reason = environment.ReasonCode, operator_action_required = environment.OperatorActionRequired },
        execution = snapshot?.Runtime,
        execution_status = execution is null ? "stopped" : snapshot is null ? "unavailable" : "available",
        event_journal = snapshot is null ? null : (object)new
        {
            capacity = RuntimeLifecycleJournal.Capacity,
            buffered = snapshot.Events.Length,
            dropped_oldest = snapshot.DroppedOldest
        },
        workers = new
        {
            runs = RunWorker.ReadMaxConcurrency(app.Configuration),
            runs_per_provider = RunProviderPlaces.ReadPerProvider(app.Configuration),
            background_exec = execScheduling.TotalConcurrency,
            background_exec_finite = execScheduling.FiniteConcurrency,
            background_exec_service = execScheduling.ServiceConcurrency,
            background_exec_queued_limit = execScheduling.MaxQueued,
            background_exec_owner_limit = execScheduling.MaxOutstandingPerOwner
        }
    });
}).RequireAdministrator();

app.MapGet("/api/health/ready", async (IConfiguration configuration, ILogger<Program> logger, CancellationToken cancellationToken) =>
{
    var connectionString = configuration.GetConnectionString("Postgres");

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("PostgreSQL connection string is not configured");
        return Results.Json(
            new { error = "The database is unavailable.", status = "not_ready", database = "unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    try
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync(cancellationToken);

        return Results.Ok(new { status = "ready", database = "ready" });
    }
    catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
    {
        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "PostgreSQL readiness check failed");
        return Results.Json(
            new { error = "The database is unavailable.", status = "not_ready", database = "unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapGet("/api/provider/status", async (
    ProviderAdapterCatalog providerAdapters,
    IProviderRegistryReader providerRegistry,
    INativeProviderMetadata nativeStatuses,
    CurrentIdentity currentIdentity,
    IRuntimeSettingsAccessor runtimeSettingsStore,
    TensorFoldServerStatsReader tensorFoldStats,
    CancellationToken cancellationToken) =>
{
    var provider = await providerRegistry.GetDefaultChatAsync(
        currentIdentity.User.Id,
        cancellationToken);
    if (provider is null)
    {
        // Not an outage: nothing is chosen for this account's new conversations yet (a new installation, or an account
        // without a personal provider where no shared default is set). The code lets the page say what to do.
        return Results.Json(
            new { error = "No provider is set up for new conversations yet.", code = "no_chat_provider" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    if (ProviderScope.IsNative(provider.Type))
    {
        var known = await nativeStatuses.ReadAsync(currentIdentity.User.Id, provider.Type, cancellationToken);
        return Results.Ok(new
        {
            provider = provider.Type,
            // Which registered provider this is (the type names only its kind), so a page can match it to the list.
            providerId = provider.Id,
            model = provider.Model,
            status = NativeAccountMetadata.StatusOf(known),
            verifiedAt = known?.AccountVerifiedAt,
            contextMaximum = (int?)null,
            contextCapabilityStatus = "unavailable",
            compatibilityStatus = "unavailable",
            reservedCompletionTokens = (await runtimeSettingsStore.GetAsync(cancellationToken)).ReservedCompletionTokens,
            exactPromptCountingStatus = "not_probed",
            providerRuntime = (ProviderRuntimeStatusResponse?)null
        });
    }

    try
    {
        var health = ProviderResultContract.Validate(await providerAdapters
            .ResolveCapability<IProviderHealthCapability>(provider.Type)
            .GetHealthAsync(provider, cancellationToken));
        ProviderMetadata? metadata = null;
        if (providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                provider.Type, out var promptMetrics))
            metadata = ProviderResultContract.Validate(
                await promptMetrics!.GetMetadataAsync(provider, cancellationToken));
        var runtimeSettings = await runtimeSettingsStore.GetAsync(cancellationToken);
        // Volatile server load for operators; never part of the agent's status block.
        var providerRuntime = provider.Type == ProviderTypes.TensorFold && currentIdentity.User.Role == AccountRoles.Administrator
            ? ProviderRuntimeStatusResponse.From(await tensorFoldStats.ReadAsync(provider, cancellationToken))
            : null;
        return Results.Ok(new
        {
            provider = provider.Type,
            // Which registered provider this is (the type names only its kind), so a page can match it to the list.
            providerId = provider.Id,
            model = provider.Model,
            status = health.Status,
            contextMaximum = metadata?.Capability.ContextMaximum,
            contextCapabilityStatus = metadata?.Capability.Status ?? "unavailable",
            compatibilityStatus = metadata?.Compatibility.Status ?? "unavailable",
            reservedCompletionTokens = runtimeSettings.ReservedCompletionTokens,
            exactPromptCountingStatus = "not_probed",
            providerRuntime
        });
    }
    catch (Exception exception) when (
        exception is UnsupportedProviderCapabilityException
            or UnsupportedProviderTypeException
            or ProviderUnavailableException
            or ProviderProtocolException
        || (exception is OperationCanceledException
            && !cancellationToken.IsCancellationRequested))
    {
        return Results.Json(
            new { error = "The default chat provider status is unavailable." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapGet("/api/provider-plugins", (ProviderPluginDescriptorCatalog descriptors) =>
    Results.Ok(descriptors.All));

app.MapGet("/api/channel-plugins", (ChannelPluginDescriptorCatalog descriptors) =>
    Results.Ok(descriptors.All)).RequireAdministrator();

app.MapGet("/api/settings", async (
    IRuntimeSettingsStore store,
    CancellationToken cancellationToken) =>
    Results.Ok(await store.GetAsync(cancellationToken))).RequireAdministrator();

app.MapPut("/api/settings", async (
    UpdateRuntimeSettingsRequest request,
    IRuntimeSettingsStore store,
    IProviderRegistryReader providerRegistry,
    ProviderAdapterCatalog providerAdapters,
    CancellationToken cancellationToken) =>
{
    if (!RuntimeSettingsDefaults.IsValidReservedCompletionTokens(request.ReservedCompletionTokens))
    {
        return Results.BadRequest(new { error = "Reserved completion tokens must be from 1 to 131072." });
    }
    if (!RuntimeSettingsDefaults.IsValidForegroundExecTimeoutSeconds(request.ForegroundExecTimeoutSeconds))
    {
        return Results.BadRequest(new { error = "Foreground exec timeout seconds must be from 1 to 86400." });
    }
    if (!RuntimeSettingsDefaults.IsValidBackgroundExecTimeoutSeconds(request.BackgroundExecTimeoutSeconds))
    {
        return Results.BadRequest(new { error = "Background exec timeout seconds must be from 1 to 604800." });
    }
    if (request.DeviceCaptureRetentionDays is { } captureRetention && !RuntimeSettingsDefaults.IsValidDeviceCaptureRetentionDays(captureRetention))
    {
        return Results.BadRequest(new { error = "Device capture retention days must be from 1 to 365." });
    }
    if (request.TaskLedgerMaximumContinuations is { } continuations && !RuntimeSettingsDefaults.IsValidTaskLedgerMaximumContinuations(continuations))
    {
        return Results.BadRequest(new { error = $"Task ledger maximum continuations must be from 0 to {TaskLedgerStore.HighestMaximumContinuations}." });
    }
    if (request.GoalMaximumFollowUps is { } followUps && !RuntimeSettingsDefaults.IsValidGoalMaximumFollowUps(followUps))
    {
        return Results.BadRequest(new { error = $"Goal maximum follow-ups must be from 1 to {ConversationGoals.HighestMaximumFollowUps}." });
    }
    if (!RuntimeSettingsDefaults.IsValidInteractiveSessionLimit(request.InteractiveSessionLimit))
    {
        return Results.BadRequest(new { error = "Interactive session limit must be from 1 to 8." });
    }
    if (!RuntimeSettingsDefaults.IsValidSummaryTargetCharacters(request.ArchiveSummaryTargetCharacters))
    {
        return Results.BadRequest(new { error = "Archive summary target characters must be from 512 to 32768." });
    }
    if (!RuntimeSettingsDefaults.IsValidSummaryTargetCharacters(request.RecentSummaryTargetCharacters))
    {
        return Results.BadRequest(new { error = "Recent summary target characters must be from 512 to 32768." });
    }
    if (request.RecentSummaryTargetCharacters < request.ArchiveSummaryTargetCharacters)
    {
        return Results.BadRequest(new { error = "Recent summary target characters must be greater than or equal to the archive target." });
    }
    if (request.ExpectedRevision < 0)
    {
        return Results.BadRequest(new { error = "Expected revision must be non-negative." });
    }

    // The headroom is checked against the context window of the instance's own default, never whatever this
    // Administrator personally chats with. A new instance has none yet, and then there is no maximum to check against.
    // Only a changed headroom is checked: an unchanged one was accepted before, and every other setting must stay
    // savable while that provider is down.
    ProviderContextCapability? capability = null;
    if (request.ReservedCompletionTokens != (await store.GetAsync(cancellationToken)).ReservedCompletionTokens)
    {
        var provider = await providerRegistry.GetInstanceDefaultChatAsync(cancellationToken);
        try
        {
            if (provider is not null && providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                    provider.Type, out var promptMetrics))
                capability = ProviderResultContract.Validate(
                    await promptMetrics!.GetMetadataAsync(provider, cancellationToken)).Capability;
        }
        catch (Exception exception) when (
            exception is ProviderUnavailableException or ProviderProtocolException
            || (exception is OperationCanceledException
                && !cancellationToken.IsCancellationRequested))
        {
            return Results.Json(
                new
                {
                    error = "The chat default provider is not answering, so the new context headroom cannot be checked against its context window. "
                        + "Save again when it answers, or leave the headroom unchanged to save the other settings now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
    if (capability?.ContextMaximum is int contextMaximum
        && request.ReservedCompletionTokens >= contextMaximum)
    {
        return Results.BadRequest(new
        {
            error = $"Reserved completion tokens must be less than the provider context maximum of {contextMaximum}."
        });
    }

    var updated = await store.UpdateAsync(
        request.ReservedCompletionTokens,
        request.ForegroundExecTimeoutSeconds,
        request.BackgroundExecTimeoutSeconds,
        request.InteractiveSessionLimit,
        request.ArchiveSummaryTargetCharacters,
        request.RecentSummaryTargetCharacters,
        request.ExpectedRevision,
        cancellationToken,
        request.CompactionEnableThinking, request.CompactionPromptCaching,
        request.MemoryPromptCaching, request.SkillLearningPromptCaching, request.DeviceCaptureRetentionDays,
        request.TaskLedgerEnabled, request.TaskLedgerMaximumContinuations, request.GoalMaximumFollowUps);
    return updated is null
        ? Results.Conflict(new { error = "Settings changed since they were loaded. Refresh and try again." })
        : Results.Ok(updated);
}).RequireAdministrator();

SubagentSettings.Map(app);
app.MapAccounts();
app.MapClientBootstrap();
app.MapAccountProviders();
app.MapHarnessFeatures();
app.MapCommandEndpoints();
app.MapConversationTurnEdits();
app.MapConversationBranch();
app.MapConversationTurnQueue();
app.MapToolCallDetails();
app.MapProviderOutages();
app.MapSkills();
app.MapSkillOutcomes();
app.MapWebSearch();
app.MapEbay();
app.MapAttachments();
app.MapCronJobs();
app.MapAgentHeartbeat();
app.MapConversationWakes();
app.MapMaintenanceFailureEndpoints();
app.MapDenyRules();
app.MapUpstream();
app.MapMemoryWiki();
app.MapActiveMemory();
app.MapContextInjections();
app.MapChannelChatter();
app.MapStorageGovernance();
app.MapUsageReports();
app.MapCoding();
app.MapRemoteRoots();
app.MapProviderAuthentication();
app.MapCodexAuthenticationDiagnostics();
app.MapChannelManagement();
app.MapUserNotifications();
app.MapHttpsAutomation();
app.MapCompanion();
app.MapCompanionOwner();
app.MapDeviceProtections();
app.MapEsphomeVoiceDevices();
EsphomeReplyAudio.MapEsphomeReplyAudio(app);
app.MapSshEndpoints();
app.MapFeedback();
app.MapNodes();
app.MapLanguagePacks();
app.MapMcp();

await app.RunAsync();

internal sealed record UpdateRuntimeSettingsRequest(
    int ReservedCompletionTokens,
    int ForegroundExecTimeoutSeconds,
    int BackgroundExecTimeoutSeconds,
    int InteractiveSessionLimit,
    int ArchiveSummaryTargetCharacters,
    int RecentSummaryTargetCharacters,
    [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision,
    bool? CompactionEnableThinking = null,
    bool? CompactionPromptCaching = null,
    bool? MemoryPromptCaching = null,
    bool? SkillLearningPromptCaching = null,
    int? DeviceCaptureRetentionDays = null,
    bool? TaskLedgerEnabled = null,
    int? TaskLedgerMaximumContinuations = null,
    int? GoalMaximumFollowUps = null);
