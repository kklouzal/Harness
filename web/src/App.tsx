import { WikiTopicTree } from './WikiTopicTree.tsx'
import { decodeWikiDirectory, decodeWikiLinks, wikiPageEndpoint, type WikiDirectoryPage, type WikiLinks } from './wikiNavigation.ts'
import { WebSearchSettings } from './WebSearchSettings.tsx'
import { goalDeliveryLabel } from './goalGuidance.ts'
import { TurnTimer } from './TurnTimer.tsx'
import {
  ClipboardEvent,
  FormEvent,
  KeyboardEvent,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react'
import {
  applyAssistantDelta,
  isAssistantDelta,
  reconcilePartialAssistant,
  retainPartialAssistantForRun,
  type PartialAssistant,
} from './assistantDelta.ts'
import { useChatHistory } from './useChatHistory.ts'
import { SkillModeSettings } from './SkillModeSettings.tsx'
import { CompactionSnapshotProtocolError, compareCompactions, loadSuccessfulCompaction, loadRecentCompactions, mergeHistoricalCompactions, reconcileCompactionSnapshot } from './compactionHistory.ts'
import { MaintenanceFailureNotices } from './MaintenanceFailureNotices.tsx'
import { MemoryIndexPanel } from './MemoryIndexPanel.tsx'
import { CurationRecoveryControl } from './CurationRecoveryControl.tsx'
import { describeCurationFailures } from './curationRecovery.ts'
import { decodeExecJobScheduling, decodeExecJobsScheduling, ExecJobSchedulingDecodeError } from './execJobScheduling.ts'
import { isRecord } from './jsonValues.ts'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { stagedAttachmentRetirementConfirmed } from './attachmentRetirement.ts'
import {
  appendQueuedTurn,
  composerActionLabel,
  dispatchableHead,
  removeDispatchedHead,
  removeLocalQueuedTurn,
  restoreEditingQueuedTurn,
  queuedTurnPreview,
  shouldWaitForTerminalAfterConflict,
  transitionQueuedTurn,
  updateQueuedTurn,
  type QueuedTurn,
} from './composerQueue.ts'
import { composerDraft, setComposerDraft } from './composerDrafts.ts'
import {
  activeQuestionExecutionId,
  projectedQuestionExecutionIds,
  questionTerminalMessageIds,
} from './askUser.ts'
import { prepareTranscript, renderTranscript } from './transcriptView.ts'
import { hasRunDiagnostic, hasTerminalRunError } from './transcript.ts'
import { GoalLedgerTree } from './GoalLedgerTree.ts'
import { GoalHistory } from './GoalHistoryPanel.ts'
import { SkillLibraryView } from './SkillLibraryView.tsx'
import { HelpView } from './HelpView.tsx'
import {
  COMPOSER_SESSION_KEY,
  createQueueItemId,
  createTurnRequest,
  decodeComposerSession,
  encodeComposerSession,
  normalizeComposerSession,
  recoverComposerSession,
  type ComposerSessionState,
} from './composerSession.ts'
import {
  canDeleteConversation,
  describeLocalUnsentWork,
  knownConversationIdsForAgent,
  removeAgentFromComposerSession,
  removeConversationsFromComposerSession,
  resolveUnsentNavigation,
  safeUnsentRoute,
  summarizeAgentUnsentWork,
  summarizeConversationUnsentWork,
  summarizeUnsentWork,
  unsentNavigationMatchesLoad,
  type UnsentNavigationRequest,
} from './unsentWork.ts'
import {
  candidateMessageLabel,
  captureContextEstimateSource,
  composerContextStatus,
  contextEstimateDurableSubjectMatches,
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  contextEstimateSourcesEqual,
  decodeContextEstimate,
  normalizeCandidateMessage,
  type ContextEstimate,
  type ContextEstimateIdentity,
} from './contextEstimate.ts'
import { createdConversationNavigation } from './conversationCreation.ts'
import { providerDeletionBlocker, providerDeletionConfirmation, providerDeletionPath, type ProviderDeletionPreview } from './providerDeletion.ts'
import { captureProviderDiscoverySource, providerDiscoveryRequestIsCurrent, providerDiscoverySourceMatches, type ProviderDiscoverySource } from './providerDiscovery.ts'
import { MessageBody } from './messageBody.ts'
import { decodeHttpsAutomationStatus } from './httpsAutomation.ts'
import { CronJobsView } from './CronJobsView.tsx'
import { ChannelSettings } from './ChannelsView.tsx'
import {
  MEMORY_WIKI_QUERY_MAX_LENGTH,
  normalizeMemoryWikiQuery,
  reconcileMemoryWikiSelection,
} from './memoryWikiState.ts'
import { messageUsageLabel } from './messageUsage.ts'
import { goalLedgerFailureConsequence, goalLedgerStatusLabel } from './goalLedgerStatus.ts'
import { conciseTerminalRunStatus, reconcileRuns } from './runStatus.ts'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'
import {
  defaultPushPreferences,
  disablePush,
  enablePush,
  inspectPushState,
  isHarnessNotification,
  isNotificationState,
  notificationText,
  readPushPreferences,
  updatePushPreferences,
  writePushPreferences,
  type HarnessNotification,
  type PendingUserQuestion,
  type PushConfiguration,
  type PushPreferences,
  type PushUiState,
} from './notifications.ts'
import {
  isProviderProgress,
  providerMetricsLabel,
  providerProgressLabel,
  type ProviderProgress,
} from './providerTelemetry.ts'
import { compactModelName, shellHealthLabel } from './shellStatus.ts'
import { AGENT_SYSTEM_PROMPT_MAX_BYTES, agentDraftIsDirty, agentPromptPreview, agentSystemPromptBytes } from './agentView.ts'
import {
  reservePercentage,
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateGoalLedgerMaxTokens,
  validateSummaryTargetCharacters,
} from './runtimeSettings.ts'
import {
  RuntimeInspector,
  decodeExecJobDetail,
  execJobDetailRequestMatches,
  execJobDetailPath,
  execJobDetailRevision,
  execJobsPath,
  reconcileExecJobs,
  requestExecJobCancellation,
  requestExecJobSettlement,
  type ExecJob,
  type ExecJobDetail,
  type ExecJobDetailRequest,
  type InteractiveSession,
} from './execJobs.ts'
import {
  decodeProviders,
  decodeProviderPlugins,
  defaultGoalLedgerProviderPath,
  defaultSkillLearningProviderPath,
  defaultImageGenerationProviderPath,
  defaultMemoryCuratorProviderPath,
  defaultSpeechToTextProviderPath,
  defaultTextToSpeechProviderPath,
  providerDraft,
  providerModelValue,
  providerRequest,
  providerSupports,
  providerSupportsPurpose,
  providerStatusRequestIsCurrent,
  reorderedProviderIds,
  validateProviderDraft,
  type ProviderDraft,
  type ProviderDraftErrors,
  type ProviderRecord,
  type ProviderPluginDescriptor,
  type ProviderStatusRequestIdentity,
} from './providerRegistry.ts'
import {
  decodeProviderModelCatalog,
  deriveProviderSelection,
  providerModelLabel,
  providerSelectionRequest,
  providerSelectionRequestIsCurrent,
  selectionForModel,
  type ConversationProviderSelection,
  type ProviderModelCatalog,
  type ProviderSelectionRequestIdentity,
} from './providerSelection.ts'
import {
  decodeProviderAccount,
  decodeProviderAuthenticationChallenge,
  decodeProviderAuthenticationPoll,
  formatProviderAuthenticationExpiry,
  providerAccountDetails,
  providerAuthenticationIsExpired,
  providerAuthenticationRequestIsCurrent,
  type ProviderAccount,
  type ProviderAuthenticationChallenge,
} from './providerAuth.ts'
import {
  renderWorkspaceView,
  workspaceClasses,
  workspaceViewIds,
  workspaceViews,
  type WorkspaceViewId,
} from './viewArchitecture.ts'
import {
  readWorkspaceNavigation,
  writeWorkspaceNavigation,
  type SettingsRegistryId,
  type SettingsSectionId,
  type WorkspaceNavigation,
} from './workspaceNavigation.ts'
import {
  ApiError,
  api,
  jsonRequest,
  mergeOrdered,
  providerAuthenticationFailureMessage,
} from './appApi.ts'
import {
  AttachmentInlineMedia,
  ConversationCompactionBubble,
  ToolCallStartedGroupBubble,
  ToolGroupBubble,
  UserQuestionCard,
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceEmptyState,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
  attachmentKindLabel,
  compactByteCount,
} from './AppPrimitives.tsx'
import type {
  Agent,
  Attachment,
  Conversation,
  ConversationCompaction,
  MaintenanceFailure,
  ConversationGoalLedger,
  ConversationState,
  CurrentUser,
  Health,
  HttpsAutomationStatus,
  GoalLedgerDeploymentStatus,
  MemoryMaintenanceStatus,
  MemoryWikiPage,
  MemoryWikiPageSummary,
  Message,
  ProviderStatus,
  ReasoningMessage,
  RegistryProviderStatus,
  Run,
  RuntimeSettings,
  StorageGovernanceStatus,
  ToolExecution,
  Turn,
} from './appTypes.ts'
import {
  acquireRequest,
  adjacentConversationIdAfterDelete,
  applyToolCallStart,
  conversationDeletionConfirmationMatches,
  conversationSelectionMatches,
  decodeRunProviderMetrics,
  decodeRunsProviderMetrics,
  decodeSteerRunResponse,
  emptyErrors,
  initialConversationLoad,
  isConversationState,
  isToolCallStart,
  latestRequestGuard,
  reconcileToolCallStarts,
  reconcileToolExecutions,
  retainToolCallStartsForRun,
  reconcileConversationResource,
  releaseRequest,
  relevantError,
  RunProviderMetricsDecodeError,
  setErrorChannel,
  shouldSubmitComposerKey,
  transitionConversationDeletion,
  transitionConversationLoad,
  type ConversationDeletionConfirmation,
  type ErrorChannel,
  type ErrorChannels,
  type ErrorScope,
  type LiveToolCallStart,
  type RequestGuard,
} from './appState.ts'

const EMPTY_EXEC_JOBS: ExecJob[] = []
const EMPTY_QUEUED_TURNS: QueuedTurn[] = []
type SettingsSection = SettingsSectionId
type SettingsRegistry = SettingsRegistryId

const SETTINGS_SECTION_PRESENTATION: Record<SettingsSection, { title: string; description: string }> = {
  connections: {
    title: 'Connections',
    description: 'Accounts, browser trust, and attention preferences.',
  },
  channels: {
    title: 'Channels',
    description: 'External accounts, authentication, and default-deny routing.',
  },
  runtime: {
    title: 'Runtime',
    description: 'Context allocation and native command limits.',
  },
  'web-search': {
    title: 'Web Search',
    description: 'Owner-wide Brave search, protected credentials, and access defaults.',
  },
  storage: {
    title: 'Storage',
    description: 'Durable data usage and housekeeping policy.',
  },
}

export function App() {
  const initialNotificationRouteRef = useRef<{ agentId: string; conversationId: string } | null>((() => {
    const query = new URLSearchParams(window.location.search)
    const agentId = query.get('agent')
    const conversationId = query.get('conversation')
    return agentId && conversationId ? { agentId, conversationId } : null
  })())
  const initialWorkspaceNavigationRef = useRef<WorkspaceNavigation | null>((() => {
    try { return readWorkspaceNavigation(sessionStorage) } catch { return null }
  })())
  const [workspaceNavigationReady, setWorkspaceNavigationReady] = useState(false)
  const [composerRecovery] = useState(() => {
    try {
      return { failed: false, session: recoverComposerSession(sessionStorage) }
    } catch {
      return { failed: true, session: decodeComposerSession(null) }
    }
  })
  const [apiStatus, setApiStatus] = useState<Health>('checking')
  const [databaseStatus, setDatabaseStatus] = useState<Health>('checking')
  const [providerStatus, setProviderStatus] = useState<ProviderStatus | null>(null)
  const [currentUser, setCurrentUser] = useState<CurrentUser | null>(null)
  const [agents, setAgents] = useState<Agent[]>([])
  const [activeView, setActiveView] = useState<WorkspaceViewId>(() =>
    initialNotificationRouteRef.current ? 'chat' : initialWorkspaceNavigationRef.current?.view ?? 'chat')
  const [wikiQueryInput, setWikiQueryInput] = useState('')
  const [wikiQuery, setWikiQuery] = useState('')
  const [wikiAfter, setWikiAfter] = useState<string | null>(null)
  const [wikiNext, setWikiNext] = useState<string | null>(null)
  const wikiCursorHistory = useRef<Array<string | null>>([])
  const wikiPageNavigationPending = useRef(false)
  const wikiDirectoryOwner = useRef('')
  const [wikiLinks, setWikiLinks] = useState<WikiLinks | null>(null)
  const [wikiPages, setWikiPages] = useState<MemoryWikiPageSummary[]>([])
  const [selectedWikiPageId, setSelectedWikiPageId] = useState<string | null>(() =>
    initialWorkspaceNavigationRef.current?.wikiPageId ?? null)
  const [selectedWikiPage, setSelectedWikiPage] = useState<MemoryWikiPage | null>(null)
  const [wikiLoading, setWikiLoading] = useState(false)
  const [wikiPageLoading, setWikiPageLoading] = useState(false)
  const [wikiRefresh, setWikiRefresh] = useState(0)
  const [wikiError, setWikiError] = useState<string | null>(null)
  const [wikiMaintenance, setWikiMaintenance] = useState<MemoryMaintenanceStatus | null>(null)
  const [wikiMaintenanceUnavailable, setWikiMaintenanceUnavailable] = useState(false)
  const [wikiMaintenanceRefresh, setWikiMaintenanceRefresh] = useState(0)
  const wikiListGenerationRef = useRef(0)
  const wikiPageGenerationRef = useRef(0)
  const [runtimeSettings, setRuntimeSettings] = useState<RuntimeSettings | null>(null)
  const [settingsTokens, setSettingsTokens] = useState('')
  const [settingsPercentage, setSettingsPercentage] = useState('')
  const [settingsForegroundExecSeconds, setSettingsForegroundExecSeconds] = useState('')
  const [settingsBackgroundExecSeconds, setSettingsBackgroundExecSeconds] = useState('')
  const [settingsInteractiveSessionLimit, setSettingsInteractiveSessionLimit] = useState('')
  const [settingsArchiveSummaryCharacters, setSettingsArchiveSummaryCharacters] = useState('')
  const [settingsRecentSummaryCharacters, setSettingsRecentSummaryCharacters] = useState('')
  const [settingsGoalLedgerMaxTokens, setSettingsGoalLedgerMaxTokens] = useState('')
  const [settingsGoalLedgerMode, setSettingsGoalLedgerMode] = useState<GoalLedgerDeploymentStatus['mode']>('disabled')
  const [settingsGoalLedgerEnableThinking, setSettingsGoalLedgerEnableThinking] = useState(false)
  const [settingsCompactionEnableThinking, setSettingsCompactionEnableThinking] = useState(false)
  const [settingsGoalLedgerPromptCaching, setSettingsGoalLedgerPromptCaching] = useState(false)
  const [settingsCompactionPromptCaching, setSettingsCompactionPromptCaching] = useState(false)
  const [settingsMemoryPromptCaching, setSettingsMemoryPromptCaching] = useState(false)
  const [settingsSkillLearningPromptCaching, setSettingsSkillLearningPromptCaching] = useState(false)
  const [settingsLoading, setSettingsLoading] = useState(false)
  const [settingsSaving, setSettingsSaving] = useState(false)
  const settingsRequestGenerationRef = useRef(0)
  const settingsWritePendingRef = useRef(false)
  const [settingsError, setSettingsError] = useState<string | null>(null)
  const [settingsStatus, setSettingsStatus] = useState<string | null>(null)
  const [httpsAutomation, setHttpsAutomation] = useState<HttpsAutomationStatus | null>(null)
  const [httpsHostname, setHttpsHostname] = useState('')
  const [httpsLoading, setHttpsLoading] = useState(false)
  const [httpsSaving, setHttpsSaving] = useState(false)
  const [httpsError, setHttpsError] = useState<string | null>(null)
  const [httpsNotice, setHttpsNotice] = useState<string | null>(null)
  const httpsReadGenerationRef = useRef(0)
  const httpsReadAbortRef = useRef<AbortController | null>(null)
  const httpsWritePendingRef = useRef(false)
  const httpsMountedRef = useRef(true)
  const [pendingQuestions, setPendingQuestions] = useState<PendingUserQuestion[]>([])
  const [toasts, setToasts] = useState<HarnessNotification[]>([])
  const [pushConfiguration, setPushConfiguration] = useState<PushConfiguration | null>(null)
  const [pushPreferences, setPushPreferences] = useState<PushPreferences>(() => {
    try { return readPushPreferences(localStorage) } catch { return defaultPushPreferences }
  })
  const [pushState, setPushState] = useState<PushUiState>('checking')
  const [pushBusy, setPushBusy] = useState(false)
  const [pushStatus, setPushStatus] = useState<string | null>(null)
  const [storageStatus, setStorageStatus] = useState<StorageGovernanceStatus | null>(null)
  const [storageLoading, setStorageLoading] = useState(false)
  const [storageError, setStorageError] = useState<string | null>(null)
  const storageRequestGenerationRef = useRef(0)
  const storageAbortRef = useRef<AbortController | null>(null)
  const [providerAccount, setProviderAccount] = useState<ProviderAccount | null>(null)
  const [providerAccountLoading, setProviderAccountLoading] = useState(false)
  const [providerAccountError, setProviderAccountError] = useState<string | null>(null)
  const [providerAccountRevision, setProviderAccountRevision] = useState(0)
  const [providerLogin, setProviderLogin] = useState<ProviderAuthenticationChallenge | null>(null)
  const [providerLoginStarting, setProviderLoginStarting] = useState(false)
  const [providerLoginError, setProviderLoginError] = useState<string | null>(null)
  const [authenticationPluginType, setAuthenticationPluginType] = useState<string | null>(null)
  const providerAccountGenerationRef = useRef(0)
  const providerLoginGenerationRef = useRef(0)
  const providerStartGenerationRef = useRef(0)
  const providerStartAbortRef = useRef<AbortController | null>(null)
  const providerPollAbortRef = useRef<AbortController | null>(null)
  const providerPollTimerRef = useRef<number | null>(null)
  const activeViewRef = useRef(activeView)
  const [providers, setProviders] = useState<ProviderRecord[]>([])
  const [providerPlugins, setProviderPlugins] = useState<ProviderPluginDescriptor[]>([])
  const [providersLoading, setProvidersLoading] = useState(false)
  const providerLoadGenerationRef = useRef(0)
  const [providerMutation, setProviderMutation] = useState<string | null>(null)
  const providerMutationPendingRef = useRef(false)
  const providerEditorGenerationRef = useRef(0)
  const [providerError, setProviderError] = useState<string | null>(null)
  const [providerNotice, setProviderNotice] = useState<string | null>(null)
  const [providerFormMode, setProviderFormMode] = useState<'closed' | 'add' | 'edit'>('closed')
  const [editingProviderId, setEditingProviderId] = useState<string | null>(null)
  const [providerForm, setProviderForm] = useState<ProviderDraft>(() => providerDraft(undefined, []))
  const providerFormRef = useRef(providerForm)
  const providerDiscoveryRequestRef = useRef<{ generation: number; source: ProviderDiscoverySource } | null>(null)
  const providerDiscoveryAbortRef = useRef<AbortController | null>(null)
  const [providerFormErrors, setProviderFormErrors] = useState<ProviderDraftErrors>({})
  const [providerModelCatalog, setProviderModelCatalog] = useState<ProviderModelCatalog | null>(null)
  const [providerModelCatalogLoading, setProviderModelCatalogLoading] = useState(false)
  const [providerDiscoveryConnectionStatus, setProviderDiscoveryConnectionStatus] = useState<string | null>(null)
  const providerFormReturnFocusRef = useRef<HTMLElement | null>(null)
  const [settingsSection, setSettingsSection] = useState<SettingsSection>(() =>
    initialWorkspaceNavigationRef.current?.settingsSection ?? 'connections')
  const [settingsRegistry, setSettingsRegistry] = useState<SettingsRegistry>(() =>
    initialWorkspaceNavigationRef.current?.settingsRegistry ?? 'providers')
  const [selectedSettingsProviderId, setSelectedSettingsProviderId] = useState<string | null>(null)
  const [registryProviderStatus, setRegistryProviderStatus] = useState<RegistryProviderStatus | null>(null)
  const [registryStatusLoading, setRegistryStatusLoading] = useState(false)
  const [registryStatusRefreshRevision, setRegistryStatusRefreshRevision] = useState(0)
  const registryStatusRequestGenerationRef = useRef(0)
  const registryStatusRequestRef = useRef<ProviderStatusRequestIdentity | null>(null)
  const registryStatusAbortRef = useRef<AbortController | null>(null)
  const selectedSettingsProviderIdRef = useRef(selectedSettingsProviderId)
  const [switchingProvider, setSwitchingProvider] = useState(false)
  const [conversationProviderError, setConversationProviderError] = useState<string | null>(null)
  const [conversationModelCatalog, setConversationModelCatalog] = useState<ProviderModelCatalog | null>(null)
  const [conversationModelCatalogLoading, setConversationModelCatalogLoading] = useState(false)
  const conversationCatalogGenerationRef = useRef(0)
  const conversationCatalogRequestRef = useRef<ProviderSelectionRequestIdentity | null>(null)
  const conversationCatalogAbortRef = useRef<AbortController | null>(null)
  const conversationSelectionGenerationRef = useRef(0)
  const conversationSelectionRequestRef = useRef<ProviderSelectionRequestIdentity | null>(null)
  const conversationSelectionAbortRef = useRef<AbortController | null>(null)
  const [selectedAgentId, setSelectedAgentId] = useState<string | null>(null)
  const [conversations, setConversations] = useState<Conversation[]>([])
  const [selectedConversationId, setSelectedConversationId] = useState<string | null>(null)
  const [messages, setMessages] = useState<Message[]>([])
  const [stagedAttachments, setStagedAttachments] = useState<Attachment[]>([])
  const [uploadingAttachments, setUploadingAttachments] = useState(false)
  const [attachmentError, setAttachmentError] = useState<string | null>(null)
  const attachmentInputRef = useRef<HTMLInputElement>(null)
  const attachmentUploadRef = useRef<{
    conversationId: string
    controller: AbortController
  } | null>(null)
  const [reasoningMessages, setReasoningMessages] = useState<ReasoningMessage[]>([])
  const [runs, setRuns] = useState<Run[]>([])
  const [toolExecutions, setToolExecutions] = useState<ToolExecution[]>([])
  const [compactions, setCompactionState] = useState<ConversationCompaction[]>([])
  const compactionsRef = useRef<ConversationCompaction[]>([])
  // Observed receipt authority advances synchronously before React publication,
  // so deferred first SSE can be checked against the just-loaded REST receipt.
  const setCompactions = (update: ConversationCompaction[] | ((current: ConversationCompaction[]) => ConversationCompaction[])) => {
    const next = typeof update === 'function' ? update(compactionsRef.current) : update
    compactionsRef.current = next
    setCompactionState(next)
  }
  const [maintenanceFailures, setMaintenanceFailures] = useState<MaintenanceFailure[]>([])
  const [goalLedger, setGoalLedger] = useState<ConversationGoalLedger | null>(null)
  const [goalLedgerDeployment, setGoalLedgerDeployment] = useState<GoalLedgerDeploymentStatus | null>(null)
  const [toolCallStarts, setToolCallStarts] = useState<LiveToolCallStart[]>([])
  const [providerProgress, setProviderProgress] = useState<ProviderProgress | null>(null)
  const [partialAssistant, setPartialAssistant] = useState<PartialAssistant | null>(null)
  const [partialReasoning, setPartialReasoning] = useState<PartialAssistant | null>(null)
  const [expandReasoningBlocks, setExpandReasoningBlocks] = useState(false)
  const [queuedTurnsByConversation, setQueuedTurnsByConversation] = useState<Record<string, QueuedTurn[]>>(
    () => composerRecovery.session.queues,
  )
  const [editingQueuedTurn, setEditingQueuedTurn] = useState<{
    conversationId: string
    original: QueuedTurn
  } | null>(() => {
    for (const [conversationId, queue] of Object.entries(composerRecovery.session.queues)) {
      const original = queue.find((turn) => turn.phase === 'editing')
      if (original) return {
        conversationId,
        original: restoreEditingQueuedTurn(original),
      }
    }
    return null
  })
  const [executionScopes, setExecutionScopes] = useState<{ conversationId: string; selectionRequired: boolean; scopes: { resumeRunId: string; createdAt: string; kind: 'ordinary' | 'isolated' }[] } | null>(null)
  const [resumeRuns, setResumeRuns] = useState<Record<string, string>>({})
  const [steeringQueuedTurnId, setSteeringQueuedTurnId] = useState<string | null>(null)
  const [composerConversations, setComposerConversations] = useState(
    () => composerRecovery.session.conversations,
  )
  const [composerStorageWarning, setComposerStorageWarning] = useState<string | null>(
    () => composerRecovery.failed
      ? 'Same-tab reload recovery is unavailable because browser session storage could not be read. Keep this tab open; composing and sending still work.'
      : null,
  )
  const [reconciledConversationAgentId, setReconciledConversationAgentId] = useState<string | null>(null)
  const pendingUnsentNavigationRef = useRef<UnsentNavigationRequest | null>(null)
  const unsentNavigationGenerationRef = useRef(0)
  const [conversationListRevision, setConversationListRevision] = useState(0)
  const conversationListGenerationRef = useRef(0)
  const dispatchingConversationIdsRef = useRef(new Set<string>())
  const [cancellingRunId, setCancellingRunId] = useState<string | null>(null)
  const [execJobsOpen, setExecJobsOpen] = useState(false)
  const [execJobs, setExecJobs] = useState<ExecJob[]>([])
  const [interactiveSessions, setInteractiveSessions] = useState<InteractiveSession[]>([])
  const [execJobsConversationId, setExecJobsConversationId] = useState<string | null>(null)
  const [selectedExecJobId, setSelectedExecJobId] = useState<string | null>(null)
  const [execJobDetail, setExecJobDetail] = useState<ExecJobDetail | null>(null)
  const [execJobDetailLoading, setExecJobDetailLoading] = useState(false)
  const [execJobError, setExecJobError] = useState<string | null>(null)
  const [execJobNotice, setExecJobNotice] = useState<{ conversationId: string; jobId: string; text: string } | null>(null)
  const [cancellingExecJobId, setCancellingExecJobId] = useState<string | null>(null)
  const execJobDetailRequestRef = useRef<ExecJobDetailRequest | null>(null)
  const [agentName, setAgentName] = useState('')
  const [systemPrompt, setSystemPrompt] = useState('')
  const [createAgentOpen, setCreateAgentOpen] = useState(false)
  const [creatingAgent, setCreatingAgent] = useState(false)
  const creatingAgentRef = useRef(false)
  const [editAgentName, setEditAgentName] = useState('')
  const [editSystemPrompt, setEditSystemPrompt] = useState('')
  const [agentMutations, setAgentMutations] = useState<RequestGuard>(() => new Set())
  const agentMutationsRef = useRef<RequestGuard>(new Set())
  const [savingAgentId, setSavingAgentId] = useState<string | null>(null)
  const [deletingAgentId, setDeletingAgentId] = useState<string | null>(null)
  const [agentEditStatus, setAgentEditStatus] = useState<string | null>(null)
  const [conversationTitle, setConversationTitle] = useState('')
  const [newConversationAgentId, setNewConversationAgentId] = useState('')
  const [creatingConversation, setCreatingConversation] = useState(false)
  const creatingConversationRef = useRef(false)
  const [editConversationTitle, setEditConversationTitle] = useState('')
  const [conversationMutations, setConversationMutations] = useState<RequestGuard>(() => new Set())
  const conversationMutationsRef = useRef<RequestGuard>(new Set())
  const [savingConversationId, setSavingConversationId] = useState<string | null>(null)
  const [deletingConversationId, setDeletingConversationId] = useState<string | null>(null)
  const [conversationDeletionConfirmation, setConversationDeletionConfirmation] =
    useState<ConversationDeletionConfirmation | null>(null)
  const [conversationEditStatus, setConversationEditStatus] = useState<string | null>(null)
  const [composerDrafts, setComposerDrafts] = useState<Record<string, string>>(
    () => composerRecovery.session.drafts,
  )
  const [contextEstimate, setContextEstimate] = useState<ContextEstimate | null>(null)
  const [contextControlRevision, setContextControlRevision] = useState(0)
  const [contextEstimateIdentity, setContextEstimateIdentity] = useState<ContextEstimateIdentity | null>(null)
  const [contextEstimateStatus, setContextEstimateStatus] = useState<'pending' | 'loading' | 'unavailable'>('pending')
  const [contextEstimateStatusIdentity, setContextEstimateStatusIdentity] = useState<ContextEstimateIdentity | null>(null)
  const [manualCompacting, setManualCompacting] = useState(false)
  const [clearingContext, setClearingContext] = useState(false)
  const contextEstimateSequenceRef = useRef(0)
  const contextEstimateIdentityRef = useRef<ContextEstimateIdentity | null>(null)
  const contextEstimateWorkRef = useRef<{ controller: AbortController; timer: number } | null>(null)
  const contextEstimateQueueCountRef = useRef(-1)
  const [loadingAgents, setLoadingAgents] = useState(true)
  const [loadingConversations, setLoadingConversations] = useState(false)
  const [loadingMessages, setLoadingMessages] = useState(false)
  const [conversationReload, setConversationReload] = useState(0)
  const [errors, setErrors] = useState<ErrorChannels>(emptyErrors)
  const conversationReloadingRef = useRef(false)
  const conversationLifecycleRef = useRef(0)
  const selectedConversationIdRef = useRef(selectedConversationId)
  const selectedAgentIdRef = useRef(selectedAgentId)
  const agentsRef = useRef(agents)
  const explicitNavigationGenerationRef = useRef(0)
  const conversationSelectionVersionRef = useRef(0)
  const compactionPagingRef = useRef<{ conversationId: string; beforeId: string | null; coverage: 'unknown' | 'exhausted' } | null>(null)
  const [compactionAttemptPage, setCompactionAttemptPage] = useState<{ beforeId: string | null; hasMore: boolean } | null>(null)
  const [hasEarlierCompactions, setHasEarlierCompactions] = useState(false)
  const compactionSnapshotRef = useRef<ConversationCompaction[] | null>(null)
  const composerSession = useMemo(() => normalizeComposerSession({
    drafts: composerDrafts,
    queues: queuedTurnsByConversation,
    conversations: composerConversations,
  }, conversations), [
    composerConversations,
    composerDrafts,
    conversations,
    queuedTurnsByConversation,
  ])
  const composerSessionFingerprint = useMemo(
    () => encodeComposerSession(composerSession),
    [composerSession],
  )
  const composerSessionRef = useRef<ComposerSessionState>(composerSession)

  const selectedAgent = agents.find((agent) => agent.id === selectedAgentId) ?? null
  const newConversationAgent = agents.find((agent) => agent.id === newConversationAgentId) ?? null
  const selectedConversation =
    conversations.find((conversation) => conversation.id === selectedConversationId) ?? null
  const selectedConversationModel = selectedConversation && conversationModelCatalog?.providerId === selectedConversation.providerId
    ? conversationModelCatalog.models.find((model) => model.id === selectedConversation.selectedModel) ?? null
    : null
  const selectedReasoningEfforts = selectedConversationModel?.supportedReasoningEfforts ?? null
  const visibleExecJobs = execJobsConversationId === selectedConversationId
    ? execJobs
    : EMPTY_EXEC_JOBS
  const selectedExecJob = visibleExecJobs.find((job) => job.id === selectedExecJobId) ?? null
  const selectedExecJobRevision = execJobDetailRevision(selectedExecJob)
  const enabledProviders = providers.filter((provider) => provider.enabled
    && providerSupportsPurpose(providerPlugins.find((plugin) => plugin.type === provider.type), 'chat'))
  const selectedRegistryProvider = providers.find((provider) => provider.id === selectedSettingsProviderId) ?? null
  const settingsSectionPresentation = SETTINGS_SECTION_PRESENTATION[settingsSection]
  const selectedRegistryPlugin = providerPlugins.find(
    (plugin) => plugin.type === selectedRegistryProvider?.type,
  )
  const authenticationPlugins = providerPlugins.filter((plugin) =>
    providerSupports(plugin, 'interactiveAuthentication'))
  const authenticationPlugin = authenticationPlugins.find((plugin) =>
    plugin.type === authenticationPluginType) ?? authenticationPlugins[0]
  const providerFormPlugin = providerPlugins.find((plugin) => plugin.type === providerForm.type)
  const selectedProviderFormModel = providerModelCatalog?.models.find((model) => model.id === providerForm.model) ?? null
  const visibleProviderFormErrors = Object.keys(providerFormErrors).length > 0
    ? validateProviderDraft(providerForm, providerPlugins)
    : providerFormErrors
  const settingsTokenError = validateReservedCompletionTokens(
    Number(settingsTokens), providerStatus?.contextMaximum ?? null)
  const settingsForegroundError = validateExecTimeoutSeconds(
    Number(settingsForegroundExecSeconds), 'foreground')
  const settingsBackgroundError = validateExecTimeoutSeconds(
    Number(settingsBackgroundExecSeconds), 'background')
  const settingsInteractiveError = validateInteractiveSessionLimit(
    Number(settingsInteractiveSessionLimit))
  const settingsArchiveError = validateSummaryTargetCharacters(
    Number(settingsArchiveSummaryCharacters), 'archive')
  const settingsRecentError = validateSummaryTargetCharacters(
    Number(settingsRecentSummaryCharacters), 'recent')
    ?? (Number(settingsRecentSummaryCharacters) < Number(settingsArchiveSummaryCharacters)
      ? 'The recent summary target must be greater than or equal to the archive target.'
      : null)
  const settingsGoalLedgerError = validateGoalLedgerMaxTokens(Number(settingsGoalLedgerMaxTokens))
  const settingsValidation = settingsTokenError
    ?? settingsForegroundError
    ?? settingsBackgroundError
    ?? settingsInteractiveError
    ?? settingsArchiveError
    ?? settingsRecentError
    ?? settingsGoalLedgerError
  const settingsValidationTarget = settingsTokenError
    ? 'settings-reserve-tokens'
    : settingsForegroundError
      ? 'settings-foreground-exec-seconds'
      : settingsBackgroundError
        ? 'settings-background-exec-seconds'
        : settingsInteractiveError
          ? 'settings-interactive-session-limit'
          : settingsArchiveError
            ? 'settings-archive-summary-characters'
            : settingsRecentError
              ? 'settings-recent-summary-characters'
              : settingsGoalLedgerError
                ? 'settings-goal-ledger-max-tokens'
                : null
  const latestToast = toasts.at(-1)
  const latestToastCopy = latestToast ? notificationText(latestToast) : null
  const activeRun = runs.find((run) => run.status === 'queued' || run.status === 'running') ?? null
  const pendingCompaction = compactions.find((compaction) => compaction.status === 'pending') ?? null
  const successfulCompactions = useMemo(() => {
    // Only an explicit latest/previous-success lookup advances this floor.
    // An old active SSE outlier must not skip unloaded successful boundaries.
    const floor = hasEarlierCompactions
      ? compactions.find((item) => item.id === compactionPagingRef.current?.beforeId) : undefined
    return compactions.filter((item) => item.status === 'succeeded'
      && (!floor || compareCompactions(item, floor) >= 0))
  }, [compactions, hasEarlierCompactions])
  const completedCompactionForActiveRun = activeRun
    ? [...successfulCompactions].reverse().find((compaction) =>
        compaction.triggerRunId === activeRun.id) ?? null
    : null
  const latestCompaction = compactions.length > 0 ? compactions[compactions.length - 1] : null
  const latestRun = runs.at(-1) ?? null
  const timerRun = activeRun ?? latestRun
  const latestFailedCompaction = latestCompaction?.status === 'failed'
    && (latestCompaction.triggerRunId === null
      || latestCompaction.triggerRunId === (activeRun?.id ?? latestRun?.id))
    ? latestCompaction
    : null
  const visiblePartialAssistant = reconcilePartialAssistant(partialAssistant, messages, runs)
  const reasoningRunMessages = useMemo(
    () => reasoningMessages.map((message) => ({
      role: 'assistant' as const,
      runId: message.runId,
    })),
    [reasoningMessages],
  )
  const visiblePartialReasoning = reconcilePartialAssistant(
    partialReasoning, reasoningRunMessages, runs)
  const visibleToolCallStarts = useMemo(
    () => reconcileToolCallStarts(toolCallStarts, toolExecutions, runs),
    [runs, toolCallStarts, toolExecutions],
  )
  const visibleProviderProgress = providerProgress?.runId === activeRun?.id
    ? providerProgress
    : null
  const hasVisiblePartialReasoning = Boolean(
    visiblePartialReasoning && !visiblePartialReasoning.suppressed &&
    visiblePartialReasoning.content.trim().length > 0,
  )
  const hasVisiblePartialAssistant = Boolean(
    visiblePartialAssistant && !visiblePartialAssistant.suppressed &&
    visiblePartialAssistant.content.trim().length > 0,
  )
  const activeToolExecution = activeRun && toolExecutions.some((tool) =>
    tool.runId === activeRun.id && (tool.status === 'pending' || tool.status === 'running'))
  const goalAnalysisActive = activeRun?.status === 'running' && goalLedger?.status === 'pending'
  const providerActivityVisible = Boolean(activeRun && (goalAnalysisActive ||
    !hasVisiblePartialReasoning && !hasVisiblePartialAssistant &&
    visibleToolCallStarts.length === 0 && !activeToolExecution && !pendingCompaction))

  useEffect(() => {
    if (authenticationPluginType !== authenticationPlugin?.type) {
      setAuthenticationPluginType(authenticationPlugin?.type ?? null)
      setProviderAccount(null)
      setProviderLogin(null)
      setProviderAccountError(null)
      setProviderLoginError(null)
    }
  }, [authenticationPlugin?.type, authenticationPluginType])
  const queuedTurns = selectedConversationId
    ? queuedTurnsByConversation[selectedConversationId] ?? EMPTY_QUEUED_TURNS
    : EMPTY_QUEUED_TURNS
  const presentedQuestionIds = useMemo(
    () => projectedQuestionExecutionIds(toolExecutions, runs),
    [runs, toolExecutions],
  )
  const pendingQuestionExecutionId = pendingQuestions.find((question) =>
    question.conversationId === selectedConversationId)?.executionId ?? null
  const latestQuestionExecutionId = useMemo(
    () => activeQuestionExecutionId(toolExecutions, pendingQuestionExecutionId),
    [pendingQuestionExecutionId, toolExecutions],
  )
  const queuedQuestionIds = useMemo(() => new Set(queuedTurns.flatMap((turn) =>
    turn.answerToQuestionId ? [turn.answerToQuestionId] : [])), [queuedTurns])
  const activeQuestionId = queuedTurns.length === 0 ? latestQuestionExecutionId : null
  const terminalMessageIds = useMemo(
    () => questionTerminalMessageIds(toolExecutions, presentedQuestionIds, messages),
    [messages, presentedQuestionIds, toolExecutions],
  )
  const { questionByTerminalMessageId, deferredQuestionIds } = useMemo(() => {
    const questions = new Map<string, ToolExecution & {
      question: NonNullable<ToolExecution['question']>
    }>()
    const deferred = new Set<string>()
    for (const tool of toolExecutions) {
      const terminalMessageId = terminalMessageIds.get(tool.id)
      if (!terminalMessageId || tool.question === null) continue
      questions.set(terminalMessageId, { ...tool, question: tool.question })
      deferred.add(tool.id)
    }
    return {
      questionByTerminalMessageId: questions,
      deferredQuestionIds: deferred,
    }
  }, [terminalMessageIds, toolExecutions])
  const editedQueuedTurn = editingQueuedTurn?.conversationId === selectedConversationId
    ? queuedTurns.find((turn) => turn.id === editingQueuedTurn.original.id) ?? null
    : null
  const conversationSelectionLocked = switchingProvider || Boolean(activeRun) || queuedTurns.length > 0
  const messageContent = composerDraft(composerDrafts, selectedConversationId)
  const contextSource = useMemo(
    () => captureContextEstimateSource({
      agent: selectedAgent, conversation: selectedConversation,
      provider: providers.find((provider) => provider.id === selectedConversation?.providerId) ?? null,
      settings: runtimeSettings, messages, tools: toolExecutions, runs, compactions, goals: goalLedger,
      acknowledgedControlRevision: contextControlRevision,
    }),
    [selectedAgent, selectedConversation, providers, runtimeSettings, messages, toolExecutions, runs, compactions, goalLedger, contextControlRevision],
  )
  const contextResumeRunId = selectedConversationId ? resumeRuns[selectedConversationId] || undefined : undefined
  const normalizedCandidateMessage = normalizeCandidateMessage(messageContent)
  const contextEstimateIsCurrent = contextEstimateSubjectMatches(
    contextEstimateIdentity,
    selectedConversationId,
    normalizedCandidateMessage,
    contextSource,
    contextResumeRunId,
  )
  const contextEstimateDurableIsCurrent = contextEstimateDurableSubjectMatches(
    contextEstimateIdentity,
    selectedConversationId,
    contextSource,
    contextResumeRunId,
  )
  const exactEstimateReadyForCurrentDraft = queuedTurns.length === 0 && contextEstimateIsCurrent
  const messageLabel = candidateMessageLabel(
    normalizedCandidateMessage !== null,
    exactEstimateReadyForCurrentDraft,
    contextEstimate,
  )
  const conciseLatestRunStatus = latestRun
    ? conciseTerminalRunStatus(latestRun.status, latestRun.error)
    : null
  const failedQueuedTurn = queuedTurns[0]?.phase === 'failed' ? queuedTurns[0] : null
  const contextStatus = composerContextStatus(
    contextEstimate,
    contextEstimateDurableIsCurrent,
    contextEstimateStatusIdentity
      && contextEstimateStatusIdentity.conversationId === selectedConversationId
      && contextEstimateSourcesEqual(contextEstimateStatusIdentity.source, contextSource)
      && contextEstimateStatusIdentity.resumeRunId === contextResumeRunId
      ? contextEstimateStatus
      : 'pending',
    queuedTurns.length,
    failedQueuedTurn?.error ?? null,
  )
  const selectedAgentMutating = selectedAgent ? agentMutations.has(selectedAgent.id) : false
  const systemPromptBytes = useMemo(() => agentSystemPromptBytes(systemPrompt), [systemPrompt])
  const editSystemPromptBytes = useMemo(() => agentSystemPromptBytes(editSystemPrompt), [editSystemPrompt])
  const systemPromptTooLarge = systemPromptBytes > AGENT_SYSTEM_PROMPT_MAX_BYTES
  const editSystemPromptTooLarge = editSystemPromptBytes > AGENT_SYSTEM_PROMPT_MAX_BYTES
  const selectedAgentDirty = selectedAgent
    ? agentDraftIsDirty(selectedAgent, { name: editAgentName, systemPrompt: editSystemPrompt })
    : false
  const newConversationAgentMutating = newConversationAgent
    ? agentMutations.has(newConversationAgent.id)
    : false
  const selectedConversationMutating = selectedConversation
    ? conversationMutations.has(selectedConversation.id)
    : false
  const conversationDeletionAllowed = canDeleteConversation({
    selectedAgentId,
    selectedConversationId,
    activeRun: Boolean(activeRun),
    conversationMutationInFlight: selectedConversationMutating,
    agentMutationInFlight: selectedAgentMutating,
    deletionInProgress: deletingConversationId === selectedConversationId,
    localQueuedTurnCount: queuedTurns.length,
  })
  const conversationDeletionArmed = conversationDeletionAllowed &&
    conversationDeletionConfirmationMatches(
      conversationDeletionConfirmation,
      selectedAgentId && selectedConversationId
        ? { agentId: selectedAgentId, conversationId: selectedConversationId }
        : null,
    )
  const selectedConversationUnsentWork = selectedConversationId
    ? summarizeConversationUnsentWork(composerSession, selectedConversationId)
    : null
  const conversationDeletionAriaLabel = selectedConversation
    ? conversationDeletionArmed
      ? `Confirm deletion of conversation ${selectedConversation.title}. This cannot be undone.${
          selectedConversationUnsentWork?.conversationCount
            ? ` Local unsent work will also be deleted: ${describeLocalUnsentWork(selectedConversationUnsentWork)}`
            : ''
        }`
      : `Delete conversation ${selectedConversation.title}`
    : undefined
  const unsentWork = summarizeUnsentWork(
    { drafts: composerDrafts, queues: queuedTurnsByConversation, conversations: composerConversations },
    selectedConversationId,
    conversations,
    reconciledConversationAgentId,
  )

  const setChannelError = (
    channel: ErrorChannel,
    error: string | null,
    scope?: ErrorScope,
  ) => setErrors((current) => setErrorChannel(
    current,
    channel,
    error === null ? null : { message: error, ...(scope ? { scope } : {}) },
  ))

  const acknowledgeContextControlChange = () => setContextControlRevision((current) => current + 1)

  useLayoutEffect(() => {
    providerFormRef.current = providerForm
    activeViewRef.current = activeView
    selectedSettingsProviderIdRef.current = selectedSettingsProviderId
    selectedConversationIdRef.current = selectedConversationId
    selectedAgentIdRef.current = selectedAgentId
    agentsRef.current = agents
    composerSessionRef.current = composerSession
  })

  useEffect(() => {
    const request = providerDiscoveryRequestRef.current
    if (request && (providerFormMode === 'closed' || request.generation !== providerEditorGenerationRef.current
        || !providerDiscoverySourceMatches(request.source, providerForm))) {
      providerDiscoveryAbortRef.current?.abort()
      providerDiscoveryAbortRef.current = null
      providerDiscoveryRequestRef.current = null
      setProviderModelCatalogLoading(false)
    }
  }, [providerForm, providerFormMode])

  useEffect(() => () => {
    providerDiscoveryAbortRef.current?.abort()
    providerDiscoveryRequestRef.current = null
    storageAbortRef.current?.abort()
  }, [])

  useEffect(() => {
    try {
      sessionStorage.setItem(COMPOSER_SESSION_KEY, composerSessionFingerprint)
      setComposerStorageWarning(null)
    } catch {
      setComposerStorageWarning('Same-tab reload recovery is unavailable because browser session storage could not be updated. Keep this tab open; composing and sending still work.')
    }
  }, [composerSessionFingerprint])

  useEffect(() => {
    if (!workspaceNavigationReady) return
    try {
      writeWorkspaceNavigation(sessionStorage, {
        view: activeView,
        agentId: selectedAgentId,
        conversationId: selectedConversationId,
        settingsSection,
        settingsRegistry,
        wikiPageId: selectedWikiPageId,
      })
    } catch {
      // Navigation recovery is optional; a blocked storage area must not affect the workspace.
    }
  }, [
    activeView,
    selectedAgentId,
    selectedConversationId,
    selectedWikiPageId,
    settingsRegistry,
    settingsSection,
    workspaceNavigationReady,
  ])

  useEffect(() => {
    if (!editingQueuedTurn) return
    const current = queuedTurnsByConversation[editingQueuedTurn.conversationId]
      ?.find((turn) => turn.id === editingQueuedTurn.original.id)
    if (!current || current.phase !== 'editing') setEditingQueuedTurn(null)
  }, [editingQueuedTurn, queuedTurnsByConversation])

  useEffect(() => {
    setComposerConversations((current) => {
      const next = normalizeComposerSession({
        drafts: composerDrafts,
        queues: queuedTurnsByConversation,
        conversations: current,
      }, conversations).conversations
      return JSON.stringify(next) === JSON.stringify(current) ? current : next
    })
  }, [composerDrafts, queuedTurnsByConversation, conversations])

  const bootstrapError = relevantError(errors.bootstrap, selectedAgentId, selectedConversationId)
  const conversationError = relevantError(errors.conversation, selectedAgentId, selectedConversationId)
  const mutationError = relevantError(errors.mutation, selectedAgentId, selectedConversationId)

  const transcriptRows = useMemo(() => prepareTranscript(
    messages, toolExecutions, reasoningMessages, runs.filter(hasRunDiagnostic), successfulCompactions,
  ), [messages, toolExecutions, reasoningMessages, runs, successfulCompactions])
  // An unanswered question owns an unsent answer inside its card. Keep its one
  // carrier mounted even when background work advances the history window.
  const retainedQuestionRowKey = useMemo(() => {
    if (!latestQuestionExecutionId) return null
    const messageId = terminalMessageIds.get(latestQuestionExecutionId)
    if (messageId) return `message:${messageId}`
    return transcriptRows.find((row) => row.kind === 'tool-group'
      && row.tools.some((tool) => tool.id === latestQuestionExecutionId))?.key ?? null
  }, [latestQuestionExecutionId, terminalMessageIds, transcriptRows])
  const chatHistory = useChatHistory(
    transcriptRows, `${selectedConversationId ?? 'none'}:${conversationReload}`, activeView === 'chat',
    hasEarlierCompactions,
    async (signal) => {
      const paging = compactionPagingRef.current
      if (!paging || paging.coverage !== 'unknown' || !paging.beforeId || paging.conversationId !== selectedConversationId)
        throw new Error('Older history is no longer available. Reload the conversation.')
      const cursor = compactions.find((item) => item.id === paging.beforeId)
      if (!cursor) throw new Error('The history boundary changed. Reload the conversation.')
      const boundary = await loadSuccessfulCompaction(paging.conversationId, cursor, signal)
      if (signal.aborted || compactionPagingRef.current !== paging
        || selectedConversationIdRef.current !== paging.conversationId) return
      compactionPagingRef.current = { conversationId: paging.conversationId,
        beforeId: boundary?.id ?? paging.beforeId, coverage: boundary ? 'unknown' : 'exhausted' }
      const snapshot = compactionSnapshotRef.current
      setCompactions((current) => mergeHistoricalCompactions(current, boundary ? [boundary] : [], snapshot))
      setHasEarlierCompactions(boundary !== null)
    },
    retainedQuestionRowKey,
  )
  const forceMessagesScrollToBottom = chatHistory.forceBottom

  const tryAcquireAgentMutation = (agentId: string) => {
    const next = acquireRequest(agentMutationsRef.current, agentId)
    if (next === agentMutationsRef.current) return false
    agentMutationsRef.current = next
    setAgentMutations(next)
    return true
  }

  const releaseAgentMutation = (agentId: string) => {
    const next = releaseRequest(agentMutationsRef.current, agentId)
    agentMutationsRef.current = next
    setAgentMutations(next)
  }

  const tryAcquireConversationMutation = (conversationId: string) => {
    const next = acquireRequest(conversationMutationsRef.current, conversationId)
    if (next === conversationMutationsRef.current) return false
    conversationMutationsRef.current = next
    setConversationMutations(next)
    return true
  }

  const releaseConversationMutation = (conversationId: string) => {
    const next = releaseRequest(conversationMutationsRef.current, conversationId)
    conversationMutationsRef.current = next
    setConversationMutations(next)
  }

  useEffect(() => {
    const agent = agents.find((item) => item.id === selectedAgentId)
    setEditAgentName(agent?.name ?? '')
    setEditSystemPrompt(agent?.systemPrompt ?? '')
    setAgentEditStatus(null)
  }, [selectedAgentId])

  useEffect(() => {
    wikiListGenerationRef.current++
    wikiPageGenerationRef.current++
    setWikiQueryInput('')
    setWikiQuery('')
    setWikiPages([])
    setSelectedWikiPageId(null)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiLoading(false)
    setWikiPageLoading(false)
    setWikiError(null)
    setWikiMaintenance(null)
    setWikiMaintenanceUnavailable(false)
  }, [selectedAgentId])

  useEffect(() => {
    if (activeView !== 'memory-wiki' || !selectedAgentId) {
      setWikiMaintenance(null)
      setWikiMaintenanceUnavailable(false)
      return
    }
    const controller = new AbortController()
    setWikiMaintenanceUnavailable(false)
    void api<MemoryMaintenanceStatus>(
      `/api/agents/${encodeURIComponent(selectedAgentId)}/memory-wiki/maintenance`,
      { signal: controller.signal },
    ).then((status) => {
      if (!controller.signal.aborted) setWikiMaintenance(status)
    }).catch((error) => {
      if (!controller.signal.aborted && (error as Error).name !== 'AbortError') {
        setWikiMaintenance(null)
        setWikiMaintenanceUnavailable(true)
      }
    })
    return () => controller.abort()
  }, [activeView, selectedAgentId, wikiMaintenanceRefresh])

  useEffect(() => {
    if (activeView !== 'memory-wiki' || !selectedAgentId) {
      wikiPageNavigationPending.current = false
      setWikiLoading(false)
      setWikiPageLoading(false)
      setWikiPages([])
      setSelectedWikiPageId(null)
      setSelectedWikiPage(null)
      setWikiLinks(null)
      return
    }
    const ownerKey = `${selectedAgentId}:${wikiQuery}`
    const changedOwner = wikiDirectoryOwner.current !== ownerKey
    const after = changedOwner ? null : wikiAfter
    if (changedOwner) {
      wikiDirectoryOwner.current = ownerKey
      wikiCursorHistory.current = []
      setWikiAfter(null)
    }
    wikiPageNavigationPending.current = true
    const agentId = selectedAgentId
    const generation = ++wikiListGenerationRef.current
    // Invalidate an old page immediately, including before React processes the
    // cleared selection. Late responses cannot restore it during a new list load.
    wikiPageGenerationRef.current++
    const controller = new AbortController()
    setWikiLoading(true)
    setWikiPages([])
    setSelectedWikiPageId(null)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiPageLoading(false)
    setWikiError(null)
    const params = new URLSearchParams({ limit: '50' })
    if (wikiQuery) params.set('query', wikiQuery)
    if (after) params.set('after', after)
    setWikiNext(null)
    void api<WikiDirectoryPage>(
      `/api/agents/${encodeURIComponent(agentId)}/memory-wiki/directory?${params.toString()}`,
      { signal: controller.signal },
    ).then((value) => {
      if (controller.signal.aborted || wikiListGenerationRef.current !== generation) return
      const page = decodeWikiDirectory(value, after)
      const pages = page.pages
      const restored = initialWorkspaceNavigationRef.current
      const restoredWikiPageId = restored?.agentId === agentId ? restored.wikiPageId : null
      if (restoredWikiPageId && restored) restored.wikiPageId = null
      setWikiNext(page.nextCursor)
      setWikiPages(pages)
      setSelectedWikiPageId((current) => reconcileMemoryWikiSelection(restoredWikiPageId ?? current, pages))
    }).catch((error) => {
      if (!controller.signal.aborted && (error as Error).name !== 'AbortError' && wikiListGenerationRef.current === generation) {
        setWikiPages([])
        setSelectedWikiPageId(null)
        setSelectedWikiPage(null)
        setWikiLinks(null)
        setWikiError((error as Error).message)
      }
    }).finally(() => {
      if (!controller.signal.aborted && wikiListGenerationRef.current === generation) {
        wikiPageNavigationPending.current = false
        setWikiLoading(false)
      }
    })
    return () => controller.abort()
  }, [activeView, selectedAgentId, wikiQuery, wikiRefresh, wikiAfter])

  useEffect(() => {
    const generation = ++wikiPageGenerationRef.current
    if (activeView !== 'memory-wiki' || !selectedAgentId || !selectedWikiPageId) {
      setSelectedWikiPage(null)
      setWikiLinks(null)
      return
    }
    const controller = new AbortController()
    setWikiPageLoading(true)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiError(null)
    void api<MemoryWikiPage>(
      wikiPageEndpoint(selectedAgentId, selectedWikiPageId),
      { signal: controller.signal },
    ).then((page) => {
      if (!controller.signal.aborted && wikiPageGenerationRef.current === generation) {
        setSelectedWikiPage(page)
      }
    }).catch((error) => {
      if (!controller.signal.aborted && (error as Error).name !== 'AbortError' && wikiPageGenerationRef.current === generation) {
        setSelectedWikiPage(null)
        setWikiLinks(null)
        setWikiError((error as Error).message)
      }
    }).finally(() => {
      if (!controller.signal.aborted && wikiPageGenerationRef.current === generation) setWikiPageLoading(false)
    })
    return () => controller.abort()
  }, [activeView, selectedAgentId, selectedWikiPageId])

  useEffect(() => {
    setWikiLinks(null)
    if (activeView !== 'memory-wiki' || !selectedAgentId || !selectedWikiPage) return
    const controller = new AbortController()
    const page = selectedWikiPage
    const generation = wikiPageGenerationRef.current
    void api<WikiLinks>(`/api/agents/${encodeURIComponent(selectedAgentId)}/memory-wiki/pages/${encodeURIComponent(page.id)}/links`,
      { signal: controller.signal }).then(value => {
      if (!controller.signal.aborted && wikiPageGenerationRef.current === generation && value.updatedAt === page.updatedAt)
        setWikiLinks(decodeWikiLinks(value))
    }).catch(() => { /* The article stays usable; no claim of complete link inspection. */ })
    return () => controller.abort()
  }, [activeView, selectedAgentId, selectedWikiPage])

  useEffect(() => {
    if (!loadingAgents && agents.length === 0) setCreateAgentOpen(true)
  }, [loadingAgents, agents.length])

  useEffect(() => {
    setNewConversationAgentId((current) => {
      if (selectedAgentId && agents.some((agent) => agent.id === selectedAgentId)) return selectedAgentId
      if (current && agents.some((agent) => agent.id === current)) return current
      return agents[0]?.id ?? ''
    })
  }, [agents, selectedAgentId])

  useEffect(() => {
    conversationSelectionVersionRef.current += 1
    conversationSelectionGenerationRef.current += 1
    conversationSelectionAbortRef.current?.abort()
    conversationSelectionAbortRef.current = null
    conversationSelectionRequestRef.current = null
    setSwitchingProvider(false)
    const conversation = conversations.find((item) => item.id === selectedConversationId)
    setEditConversationTitle(conversation?.title ?? '')
    setConversationEditStatus(null)
    setConversationProviderError(null)
  }, [selectedAgentId, selectedConversationId])

  useEffect(() => {
    conversationCatalogAbortRef.current?.abort()
    conversationCatalogAbortRef.current = null
    conversationCatalogRequestRef.current = null
    setConversationModelCatalog(null)
    setConversationModelCatalogLoading(false)
    if (!selectedConversationId || !selectedConversation) return

    const request = {
      generation: ++conversationCatalogGenerationRef.current,
      conversationId: selectedConversationId,
      providerId: selectedConversation.providerId,
    }
    const controller = new AbortController()
    conversationCatalogRequestRef.current = request
    conversationCatalogAbortRef.current = controller
    setConversationModelCatalogLoading(true)
    setConversationProviderError(null)
    void api<unknown>(`/api/providers/${encodeURIComponent(request.providerId)}/models`, { signal: controller.signal })
      .then((value) => {
        if (!providerSelectionRequestIsCurrent(
          request,
          conversationCatalogRequestRef.current,
          selectedConversationIdRef.current,
        )) return
        const catalog = decodeProviderModelCatalog(value)
        if (catalog.providerId !== request.providerId) {
          throw new Error('Provider model catalog returned for an unexpected provider.')
        }
        setConversationModelCatalog(catalog)
        if (catalog.availability === 'unavailable') {
          setConversationProviderError(catalog.error ?? 'Provider model catalog is unavailable.')
        } else if (catalog.models.length === 0) {
          setConversationProviderError('Provider returned no selectable models.')
        }
      })
      .catch((error) => {
        if (controller.signal.aborted || !providerSelectionRequestIsCurrent(
          request,
          conversationCatalogRequestRef.current,
          selectedConversationIdRef.current,
        )) return
        setConversationModelCatalog(null)
        setConversationProviderError(error instanceof Error ? error.message : 'Provider model catalog could not be loaded.')
      })
      .finally(() => {
        if (providerSelectionRequestIsCurrent(
          request,
          conversationCatalogRequestRef.current,
          selectedConversationIdRef.current,
        )) setConversationModelCatalogLoading(false)
      })

    return () => {
      controller.abort()
      if (conversationCatalogRequestRef.current?.generation === request.generation) {
        conversationCatalogRequestRef.current = null
      }
      if (conversationCatalogAbortRef.current === controller) conversationCatalogAbortRef.current = null
    }
  }, [selectedConversationId, selectedConversation?.providerId])

  useEffect(() => {
    setConversationDeletionConfirmation(null)
  }, [activeView, selectedAgentId, selectedConversationId])

  useEffect(() => {
    if (!conversationDeletionAllowed) setConversationDeletionConfirmation(null)
  }, [conversationDeletionAllowed])

  async function loadProviders(
    signal?: AbortSignal,
    plugins: ProviderPluginDescriptor[] = providerPlugins,
  ) {
    if (signal?.aborted) return
    const isCurrent = latestRequestGuard(providerLoadGenerationRef, signal)
    setProvidersLoading(true)
    setProviderError(null)
    try {
      const loaded = decodeProviders(await api<unknown>(
        '/api/providers', signal ? { signal } : undefined), plugins)
      if (!isCurrent()) return
      setProviders(loaded)
      setSelectedSettingsProviderId((current) => loaded.some((provider) => provider.id === current)
        ? current
        : null)
    } catch (error) {
      if (isCurrent()) setProviderError(error instanceof Error ? error.message : 'Providers could not be loaded.')
    } finally {
      if (isCurrent()) setProvidersLoading(false)
    }
  }

  async function loadProviderPlugins(signal?: AbortSignal) {
    const loaded = decodeProviderPlugins(await api<unknown>(
      '/api/provider-plugins', signal ? { signal } : undefined))
    setProviderPlugins(loaded)
    return loaded
  }

  useEffect(() => {
    const controller = new AbortController()

    api<{ status: string }>('/api/health/live', { signal: controller.signal })
      .then((result) => setApiStatus(result.status === 'live' ? 'ready' : 'unavailable'))
      .catch(() => !controller.signal.aborted && setApiStatus('unavailable'))

    api<{ status: string; database: string }>('/api/health/ready', { signal: controller.signal })
      .then((result) =>
        setDatabaseStatus(
          result.status === 'ready' && result.database === 'ready' ? 'ready' : 'unavailable',
        ),
      )
      .catch(() => !controller.signal.aborted && setDatabaseStatus('unavailable'))

    api<ProviderStatus>('/api/provider/status', { signal: controller.signal })
      .then(setProviderStatus)
      .catch(() =>
        !controller.signal.aborted &&
        setProviderStatus({
          provider: 'unavailable',
          model: 'unavailable',
          status: 'unavailable',
          contextMaximum: null,
          contextCapabilityStatus: 'unavailable',
          compatibilityStatus: 'unavailable',
          reservedCompletionTokens: 4096,
          exactPromptCountingStatus: 'not_probed',
        }),
      )

    api<CurrentUser>('/api/me', { signal: controller.signal })
      .then(setCurrentUser)
      .catch(() => !controller.signal.aborted &&
        setChannelError('bootstrap', 'Current user is unavailable.'))

    api<Agent[]>('/api/agents', { signal: controller.signal })
      .then((items) => {
        setAgents(items)
        const requestedAgent = initialNotificationRouteRef.current?.agentId
        const requestedMatch = items.find((agent) => agent.id === requestedAgent)
        if (requestedAgent && !requestedMatch) {
          initialNotificationRouteRef.current = null
          window.history.replaceState(null, '', window.location.pathname)
        }
        const restored = initialWorkspaceNavigationRef.current
        if (requestedMatch) initialWorkspaceNavigationRef.current = null
        const restoredMatch = items.find((agent) => agent.id === restored?.agentId)
        if (restored?.agentId && !restoredMatch) {
          restored.agentId = null
          restored.conversationId = null
          restored.wikiPageId = null
        }
        const firstAgent = requestedMatch ?? restoredMatch ?? items[0]
        if (firstAgent) setSelectedAgentId(firstAgent.id)
        setWorkspaceNavigationReady(true)
      })
      .catch((reason: Error) => !controller.signal.aborted &&
        setChannelError('bootstrap', reason.message))
      .finally(() => !controller.signal.aborted && setLoadingAgents(false))

    void loadProviderPlugins(controller.signal)
      .then((plugins) => loadProviders(controller.signal, plugins))
      .catch((error) => {
        if (!controller.signal.aborted) {
          setProviderError(error instanceof Error ? error.message : 'Provider plugins could not be loaded.')
        }
      })

    return () => controller.abort()
  }, [])

  useEffect(() => {
    let stopped = false
    api<PushConfiguration>('/api/push/configuration')
      .then(async (configuration) => {
        if (stopped) return
        setPushConfiguration(configuration)
        try {
          const state = await inspectPushState(configuration, pushPreferences)
          if (!stopped) setPushState(state)
        } catch {
          if (!stopped) setPushState('error')
        }
      })
      .catch(() => {
        if (!stopped) setPushState('unavailable')
      })
    return () => { stopped = true }
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    const attentionGeneration = { current: 0 }
    const initialStateIsCurrent = latestRequestGuard(attentionGeneration, controller.signal)
    api<unknown>('/api/notifications/state', { signal: controller.signal })
      .then((state) => {
        if (initialStateIsCurrent() && isNotificationState(state))
          setPendingQuestions(state.pendingQuestions)
      })
      .catch(() => undefined)
    const consumeAttention = (event: Event) => {
      try {
        const parsed: unknown = JSON.parse((event as MessageEvent).data)
        if (!controller.signal.aborted && isNotificationState(parsed)) {
          // A later live snapshot supersedes the initial REST request, even if
          // that slower request has not returned yet.
          attentionGeneration.current += 1
          setPendingQuestions(parsed.pendingQuestions)
        }
      } catch { /* A reconnect will replace malformed state. */ }
    }
    const consumeNotification = (event: Event) => {
      try {
        const parsed: unknown = JSON.parse((event as MessageEvent).data)
        if (!isHarnessNotification(parsed)) return
        setToasts((current) => current.some((item) => item.id === parsed.id)
          ? current
          : [...current.slice(-3), parsed])
        window.setTimeout(() => setToasts((current) =>
          current.filter((item) => item.id !== parsed.id)),
        parsed.kind.startsWith('needs_input') ? 15_000 : 8_000)
      } catch { /* Ignore an invalid transient event. */ }
    }
    const stop = openReconnectingEventSource(
      () => new EventSource('/api/notifications/events'),
      (events) => {
        events.addEventListener('attention-state', consumeAttention)
        events.addEventListener('notification', consumeNotification)
      },
      () => undefined,
      () => undefined,
    )
    return () => {
      controller.abort()
      stop()
    }
  }, [])

  useEffect(() => {
    document.title = pendingQuestions.length > 0
      ? `(${pendingQuestions.length}) Harness`
      : 'Harness'
    return () => { document.title = 'Harness' }
  }, [pendingQuestions.length])

  useEffect(() => {
    const receive = (event: MessageEvent) => {
      const value = event.data as { type?: unknown; conversationId?: unknown; agentId?: unknown }
      if (value?.type !== 'harness-open-conversation' ||
          typeof value.conversationId !== 'string' || typeof value.agentId !== 'string') return
      openChannelConversation(value.agentId, value.conversationId)
    }
    navigator.serviceWorker?.addEventListener('message', receive)
    return () => navigator.serviceWorker?.removeEventListener('message', receive)
  }, [])

  useEffect(() => {
    if (activeView !== 'settings' || !selectedSettingsProviderId
        || !providerSupports(selectedRegistryPlugin, 'health')) {
      registryStatusAbortRef.current?.abort()
      registryStatusAbortRef.current = null
      registryStatusRequestRef.current = null
      setRegistryProviderStatus(null)
      setRegistryStatusLoading(false)
      return
    }
    const request = {
      generation: ++registryStatusRequestGenerationRef.current,
      providerId: selectedSettingsProviderId,
    }
    const controller = new AbortController()
    registryStatusRequestRef.current = request
    registryStatusAbortRef.current = controller
    setRegistryStatusLoading(true)
    setRegistryProviderStatus(null)
    setProviderError(null)
    api<RegistryProviderStatus>(`/api/providers/${encodeURIComponent(selectedSettingsProviderId)}/status`, { signal: controller.signal })
      .then((status) => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        if (status.providerId !== request.providerId) {
          setProviderError('Provider status returned for an unexpected provider.')
          return
        }
        setRegistryProviderStatus(status)
      })
      .catch((error) => {
        if (controller.signal.aborted || !providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        setProviderError(error instanceof Error ? error.message : 'Provider status could not be loaded.')
      })
      .finally(() => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        setRegistryStatusLoading(false)
      })
    return () => {
      controller.abort()
      if (registryStatusRequestRef.current?.generation === request.generation) {
        registryStatusRequestRef.current = null
      }
      if (registryStatusAbortRef.current === controller) registryStatusAbortRef.current = null
    }
  }, [activeView, selectedSettingsProviderId, selectedRegistryPlugin?.capabilities, registryStatusRefreshRevision])

  useEffect(() => {
    const generation = ++providerAccountGenerationRef.current
    if (activeView !== 'settings') {
      providerStartAbortRef.current?.abort()
      providerStartAbortRef.current = null
      providerPollAbortRef.current?.abort()
      providerPollAbortRef.current = null
      if (providerPollTimerRef.current !== null) window.clearTimeout(providerPollTimerRef.current)
      providerPollTimerRef.current = null
      setProviderAccountLoading(false)
      setProviderLoginStarting(false)
      return
    }
    const controller = new AbortController()
    setProviderAccountLoading(true)
    setProviderAccountError(null)
    if (!authenticationPlugin) {
      setProviderAccountLoading(false)
      setProviderAccount(null)
      return
    }
    void api<unknown>(`/api/provider-plugins/${encodeURIComponent(authenticationPlugin.type)}/authentication`, { signal: controller.signal })
      .then((response) => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          const account = decodeProviderAccount(response)
          setProviderAccount(account)
          if (account.authenticated) void loadProviders(controller.signal)
        }
      })
      .catch(() => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          setProviderAccount(null)
          setProviderAccountError(`${authenticationPlugin.displayName} account status is temporarily unavailable. Please retry.`)
        }
      })
      .finally(() => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          setProviderAccountLoading(false)
        }
      })
    return () => controller.abort()
  }, [activeView, providerAccountRevision, authenticationPlugin?.type])

  useEffect(() => {
    const generation = ++providerLoginGenerationRef.current
    if (activeView !== 'settings' || !providerLogin) return
    const controller = new AbortController()
    providerPollAbortRef.current = controller
    let timer: number | null = null
    let polling = false
    const stopWithError = (message: string) => {
      if (!providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      setProviderLogin(null)
      setProviderLoginError(message)
    }
    const poll = async () => {
      if (controller.signal.aborted || polling || !providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      if (providerAuthenticationIsExpired(providerLogin.expiresAt, Date.now())) {
        stopWithError(`This ${authenticationPlugin?.displayName ?? 'provider'} sign-in code expired. Start again.`)
        return
      }
      polling = true
      try {
        const response = await api<unknown>(
          `/api/provider-plugins/${encodeURIComponent(authenticationPlugin?.type ?? '')}/authentication/login/${encodeURIComponent(providerLogin.loginId)}?waitSeconds=${providerLogin.maxWaitSeconds}`,
          { signal: controller.signal },
        )
        if (controller.signal.aborted || !providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
        const completion = decodeProviderAuthenticationPoll(response)
        if (completion.status === 'succeeded') {
          setProviderLogin(null)
          setProviderLoginError(null)
          setProviderAccountRevision((current) => current + 1)
          return
        }
        if (completion.status === 'failed') {
          stopWithError(completion.error ?? `${authenticationPlugin?.displayName ?? 'Provider'} sign-in was not completed. Start again.`)
          return
        }
        if (providerAuthenticationIsExpired(completion.expiresAt, Date.now())) {
          stopWithError(`This ${authenticationPlugin?.displayName ?? 'provider'} sign-in code expired. Start again.`)
          return
        }
        timer = window.setTimeout(poll, providerLogin.pollIntervalSeconds * 1000)
        providerPollTimerRef.current = timer
      } catch (error) {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) {
          stopWithError(providerAuthenticationFailureMessage(
            authenticationPlugin?.displayName ?? 'Provider', error, 'poll'))
        }
      } finally {
        polling = false
      }
    }
    void poll()
    return () => {
      controller.abort()
      if (timer !== null) window.clearTimeout(timer)
      if (providerPollTimerRef.current === timer) providerPollTimerRef.current = null
      if (providerPollAbortRef.current === controller) providerPollAbortRef.current = null
    }
  }, [activeView, providerLogin, authenticationPlugin?.type])

  useEffect(() => {
    const loadGeneration = ++conversationListGenerationRef.current
    const pending = pendingUnsentNavigationRef.current
    const navigationGeneration = pending?.agentId === selectedAgentId ? pending.generation : null
    setReconciledConversationAgentId(null)
    setConversations([])
    setSelectedConversationId(null)
    setMessages([])
    setStagedAttachments([])
    setAttachmentError(null)
    setUploadingAttachments(false)
    setReasoningMessages([])
    setRuns([])
    setToolExecutions([])
    setCompactions([])
    compactionPagingRef.current = null
    setCompactionAttemptPage(null)
    compactionSnapshotRef.current = null
    setMaintenanceFailures([])
    setHasEarlierCompactions(false)
    setGoalLedger(null)
    setToolCallStarts([])
    setProviderProgress(null)
    setExecJobs([])
    setInteractiveSessions([])
    setExecJobsConversationId(null)
    setSelectedExecJobId(null)
    setExecJobDetail(null)
    setExecJobError(null)
    setExecJobNotice(null)
    setPartialAssistant(null)
    setPartialReasoning(null)
    if (!selectedAgentId) return

    const controller = new AbortController()
    setLoadingConversations(true)
    setChannelError('conversation', null)
    api<Conversation[]>(`/api/agents/${encodeURIComponent(selectedAgentId)}/conversations`, {
      signal: controller.signal,
    })
      .then((items) => {
        if (conversationListGenerationRef.current !== loadGeneration) return
        setConversations(items)
        setReconciledConversationAgentId(selectedAgentId)
        const target = resolveUnsentNavigation(
          pendingUnsentNavigationRef.current,
          { generation: loadGeneration, agentId: selectedAgentId, navigationGeneration },
          conversationListGenerationRef.current,
          items,
        )
        const matchingPendingLoad = unsentNavigationMatchesLoad(
          pendingUnsentNavigationRef.current,
          { generation: loadGeneration, agentId: selectedAgentId, navigationGeneration },
          conversationListGenerationRef.current,
        )
        if (matchingPendingLoad) pendingUnsentNavigationRef.current = null
        const initialRoute = initialNotificationRouteRef.current
        const initialTarget = initialRoute?.agentId === selectedAgentId
          ? items.find((conversation) => conversation.id === initialRoute.conversationId)
          : null
        const restored = initialWorkspaceNavigationRef.current
        const restoredConversationId = restored?.agentId === selectedAgentId ? restored.conversationId : null
        if (restored?.agentId === selectedAgentId) restored.conversationId = null
        const restoredTarget = restoredConversationId
          ? items.find((conversation) => conversation.id === restoredConversationId) ?? null
          : null
        if (initialTarget) {
          initialNotificationRouteRef.current = null
          window.history.replaceState(null, '', window.location.pathname)
          setSelectedConversationId(initialTarget.id)
        } else if (target) setSelectedConversationId(target.conversationId)
        else if (restoredTarget) {
          setSelectedConversationId(restoredTarget.id)
        } else if (restored?.agentId === selectedAgentId) {
          const firstConversation = items[0]
          if (firstConversation) setSelectedConversationId(firstConversation.id)
        } else if (!matchingPendingLoad) {
          const firstConversation = items[0]
          if (firstConversation) setSelectedConversationId(firstConversation.id)
        }
      })
      .catch((reason: Error) => !controller.signal.aborted &&
        setChannelError('conversation', reason.message))
      .finally(() => !controller.signal.aborted && setLoadingConversations(false))

    return () => controller.abort()
  }, [selectedAgentId, conversationListRevision])

  useEffect(() => {
    conversationReloadingRef.current = false
    attachmentUploadRef.current?.controller.abort()
    attachmentUploadRef.current = null
    setUploadingAttachments(false)
    if (attachmentInputRef.current) attachmentInputRef.current.value = ''
    setMessages([])
    setReasoningMessages([])
    setStagedAttachments([])
    setAttachmentError(null)
    setRuns([])
    setToolExecutions([])
    setCompactions([])
    compactionPagingRef.current = null
    setCompactionAttemptPage(null)
    compactionSnapshotRef.current = null
    setMaintenanceFailures([])
    setHasEarlierCompactions(false)
    setGoalLedger(null)
    setToolCallStarts([])
    setProviderProgress(null)
    setExecJobs([])
    setInteractiveSessions([])
    setExecJobsConversationId(null)
    setSelectedExecJobId(null)
    setExecJobDetail(null)
    setExecJobDetailLoading(false)
    setExecJobError(null)
    setExecJobNotice(null)
    setCancellingExecJobId(null)
    execJobDetailRequestRef.current = null
    setPartialAssistant(null)
    setPartialReasoning(null)
    if (!selectedConversationId) return

    const conversationId = selectedConversationId
    const lifecycle = ++conversationLifecycleRef.current
    const isCurrentLifecycle = () =>
      conversationLifecycleRef.current === lifecycle &&
      selectedConversationIdRef.current === conversationId
    const controller = new AbortController()
    let stopEvents = () => {}
    let receivedSnapshot = false
    let loadState = initialConversationLoad<ConversationState>()
    let reportedSetupFailure = false
    const applySnapshot = (snapshot: ConversationState, merge: boolean) => {
      // Validate receipt transitions before committing any fields from this
      // snapshot. A conflicting terminal result is a protocol failure, not a
      // React updater exception after partially applying the foreign response.
      const nextCompactions = reconcileCompactionSnapshot(merge ? compactionsRef.current : [], snapshot.compactions)
      setMessages((current) => merge ? mergeOrdered(current, snapshot.messages) : snapshot.messages)
      setReasoningMessages((current) => merge
        ? mergeOrdered(current, snapshot.reasoningMessages)
        : snapshot.reasoningMessages)
      setRuns((current) => merge ? reconcileRuns(current, snapshot.runs) : snapshot.runs)
      setToolExecutions((current) => merge
        ? reconcileToolExecutions(current, snapshot.toolExecutions)
        : snapshot.toolExecutions)
      compactionSnapshotRef.current = snapshot.compactions
      setCompactions(nextCompactions)
      setMaintenanceFailures(snapshot.maintenanceFailures ?? [])
      setGoalLedger(snapshot.goalLedger)
      setToolCallStarts((current) => reconcileToolCallStarts(
        current, snapshot.toolExecutions, snapshot.runs,
      ))
      setProviderProgress((current) => current && snapshot.runs.some((run) =>
        run.id === current.runId && (run.status === 'queued' || run.status === 'running'))
        ? current
        : null)
      setExecJobs((current) => merge ? reconcileExecJobs(current, snapshot.execJobs) : snapshot.execJobs)
      setInteractiveSessions(snapshot.interactiveSessions)
      setExecJobsConversationId(conversationId)
    }
    const setupFailureTimer = window.setTimeout(() => {
      if (!receivedSnapshot && isCurrentLifecycle()) {
        reportedSetupFailure = true
        setChannelError(
          'conversation',
          'Live updates are unavailable; reconnecting in the background.',
          { conversationId },
        )
      }
    }, 10_000)

    setLoadingMessages(true)
    setChannelError('conversation', null)

    const consumeConversationState = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        parsed = null
      }
      if (!isConversationState(parsed, conversationId)) {
        window.clearTimeout(setupFailureTimer)
        if (isCurrentLifecycle()) {
          reportedSetupFailure = true
          setChannelError(
            'conversation',
            'Live updates returned an invalid response.',
            { conversationId },
          )
        }
        stopEvents()
        return
      }
      const snapshot = parsed as ConversationState

      if (!isCurrentLifecycle()) return

      receivedSnapshot = true
      const transition = transitionConversationLoad(loadState, { type: 'snapshot', snapshot })
      loadState = transition.state
      window.clearTimeout(setupFailureTimer)
      try {
        if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply, true)
      } catch (reason) {
        if (!(reason instanceof CompactionSnapshotProtocolError)) throw reason
        reportedSetupFailure = true
        setChannelError('conversation', reason.message, { conversationId })
        stopEvents()
        return
      }
      if (!loadState.restFailed && reportedSetupFailure) {
        reportedSetupFailure = false
        setChannelError('conversation', null)
      }
    }

    const resetPartial = () => {
      if (isCurrentLifecycle()) {
        setPartialAssistant(null)
        setPartialReasoning(null)
        setProviderProgress(null)
      }
    }
    const consumeDelta = (event: MessageEvent, reset: boolean) => {
      let parsed: unknown
      try {
        parsed = JSON.parse(event.data)
      } catch {
        resetPartial()
        return
      }
      if (!isAssistantDelta(parsed, conversationId)) {
        resetPartial()
        return
      }
      const delta = parsed
      if (!isCurrentLifecycle()) return
      setProviderProgress((current) => current?.runId === delta.runId ? null : current)
      if (delta.reasoning)
        setPartialReasoning((partial) => applyAssistantDelta(partial, delta, reset))
      else
        setPartialAssistant((partial) => applyAssistantDelta(partial, delta, reset))
    }
    const consumeToolCallStart = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        return
      }
      if (!isCurrentLifecycle() || !isToolCallStart(parsed, conversationId)) return
      setProviderProgress((current) => current?.runId === parsed.runId ? null : current)
      setToolCallStarts((current) => applyToolCallStart(current, parsed))
    }
    const consumeProviderProgress = (event: Event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse((event as MessageEvent).data)
      } catch {
        return
      }
      if (!isCurrentLifecycle() || !isProviderProgress(parsed, conversationId)) return
      if (parsed.reset) {
        setProviderProgress((current) => current?.runId === parsed.runId ? null : current)
        return
      }
      // Progress sequence numbers restart at each provider-turn boundary. SSE delivery is
      // ordered, so the most recently received valid report is authoritative.
      setProviderProgress(parsed)
    }

    stopEvents = openReconnectingEventSource(
      () => new EventSource(`/api/conversations/${encodeURIComponent(conversationId)}/events`),
      (events) => {
        events.addEventListener('conversation-state', consumeConversationState)
        events.addEventListener('assistant-delta', (event) =>
          consumeDelta(event as MessageEvent, false))
        events.addEventListener('assistant-reset', (event) =>
          consumeDelta(event as MessageEvent, true))
        events.addEventListener('tool-call-started', consumeToolCallStart)
        events.addEventListener('provider-progress', consumeProviderProgress)
      },
      () => {
        resetPartial()
        if (isCurrentLifecycle()) {
          setToolCallStarts([])
          setProviderProgress(null)
        }
      },
      () => {
        resetPartial()
        if (isCurrentLifecycle() && !loadState.restFailed) {
          reportedSetupFailure = true
          setChannelError(
            'conversation',
            'Live updates disconnected; reconnecting in the background.',
            { conversationId },
          )
        }
      },
    )

    const loadInitialState = async () => {
      try {
        const [loadedMessages, loadedReasoning, loadedRuns, loadedTools, loadedExecJobs, loadedCompactions, loadedAttachments] = await Promise.all([
          api<Message[]>(`/api/conversations/${encodeURIComponent(conversationId)}/messages`, {
            signal: controller.signal,
          }),
          api<ReasoningMessage[]>(`/api/conversations/${encodeURIComponent(conversationId)}/reasoning-messages`, {
            signal: controller.signal,
          }),
          api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/runs`, {
            signal: controller.signal,
          }).then(decodeRunsProviderMetrics),
          api<ToolExecution[]>(`/api/conversations/${encodeURIComponent(conversationId)}/tool-executions`, {
            signal: controller.signal,
          }),
          api<unknown>(execJobsPath(conversationId), {
            signal: controller.signal,
          }).then(decodeExecJobsScheduling),
          loadRecentCompactions(conversationId, controller.signal),
          api<Attachment[]>(`/api/conversations/${encodeURIComponent(conversationId)}/attachments`, {
            signal: controller.signal,
          }),
        ])
        if (isCurrentLifecycle()) {
          const transition = transitionConversationLoad(loadState, { type: 'rest-succeeded' })
          loadState = transition.state
          setMessages(loadedMessages)
          setReasoningMessages(loadedReasoning)
          setRuns(loadedRuns)
          setToolExecutions(loadedTools)
          setCompactions(loadedCompactions.items)
          compactionPagingRef.current = { conversationId, beforeId: loadedCompactions.boundary?.id ?? null,
            coverage: loadedCompactions.boundary ? 'unknown' : 'exhausted' }
          setCompactionAttemptPage({ beforeId: loadedCompactions.attempts.beforeId, hasMore: loadedCompactions.attempts.hasMore })
          setHasEarlierCompactions(loadedCompactions.boundary !== null)
          setExecJobs(loadedExecJobs)
          const queuedAttachmentIds = new Set(
            (composerSessionRef.current.queues[conversationId] ?? [])
              .flatMap((turn) => turn.attachmentIds ?? []),
          )
          setStagedAttachments(loadedAttachments.filter(
            (attachment) => !queuedAttachmentIds.has(attachment.id),
          ))
          setExecJobsConversationId(conversationId)
          if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply, true)
          if (!reportedSetupFailure) setChannelError('conversation', null)
        }
      } catch (reason) {
        if (!controller.signal.aborted && isCurrentLifecycle()) {
          if (reason instanceof CompactionSnapshotProtocolError) {
            reportedSetupFailure = true
            stopEvents()
            setChannelError('conversation', reason.message, { conversationId })
            return
          }
          const transition = transitionConversationLoad(loadState, { type: 'rest-failed' })
          loadState = transition.state
          if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply, false)
          const detail = reason instanceof Error ? reason.message : 'Could not load conversation.'
          setChannelError(
            'conversation',
            `Full conversation history could not be loaded (${detail}). Showing bounded live state; history may be incomplete.`,
            { conversationId },
          )
        }
      } finally {
        if (!controller.signal.aborted) setLoadingMessages(false)
      }
    }
    void loadInitialState()

    return () => {
      window.clearTimeout(setupFailureTimer)
      controller.abort()
      stopEvents()
      if (conversationLifecycleRef.current === lifecycle) conversationLifecycleRef.current += 1
    }
  }, [selectedConversationId, conversationReload])

  useEffect(() => {
    const narrowScreen = window.matchMedia('(max-width: 800px)')
    const collapse = (event: MediaQueryListEvent | MediaQueryList) => {
      if (event.matches) setExecJobsOpen(false)
    }
    collapse(narrowScreen)
    narrowScreen.addEventListener('change', collapse)
    return () => narrowScreen.removeEventListener('change', collapse)
  }, [])

  useEffect(() => {
    if (!execJobsOpen || visibleExecJobs.length === 0) return
    if (!selectedExecJobId || !visibleExecJobs.some((job) => job.id === selectedExecJobId)) {
      setSelectedExecJobId(visibleExecJobs[0]?.id ?? null)
    }
  }, [execJobsOpen, visibleExecJobs, selectedExecJobId])

  useEffect(() => {
    if (!execJobsOpen || !selectedConversationId || !selectedExecJob) {
      execJobDetailRequestRef.current = null
      setExecJobDetail(null)
      setExecJobDetailLoading(false)
      return
    }
    const controller = new AbortController()
    const conversationId = selectedConversationId
    const jobId = selectedExecJob.id
    const request = { conversationId, jobId, revision: selectedExecJobRevision }
    execJobDetailRequestRef.current = request
    setExecJobDetailLoading(true)
    setExecJobError(null)
    api<unknown>(execJobDetailPath(conversationId, jobId), { signal: controller.signal })
      .then(decodeExecJobDetail)
      .then((detail) => {
        if (!controller.signal.aborted && execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
          setExecJobDetail(detail)
        }
      })
      .catch((reason: Error) => {
        if (!controller.signal.aborted && execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
          setExecJobDetail(null)
          setExecJobError(reason.message || 'Could not load job output tails.')
        }
      })
      .finally(() => {
        if (!controller.signal.aborted && execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
          setExecJobDetailLoading(false)
        }
      })
    return () => {
      controller.abort()
      if (execJobDetailRequestMatches(request, execJobDetailRequestRef.current)) {
        execJobDetailRequestRef.current = null
      }
    }
  }, [execJobsOpen, selectedConversationId, selectedExecJobId, selectedExecJobRevision])

  useEffect(() => {
    const previous = contextEstimateIdentityRef.current
    const candidateMessage = normalizeCandidateMessage(messageContent)
    if (previous && previous.conversationId === selectedConversationId
        && previous.candidateMessage === candidateMessage && previous.resumeRunId === contextResumeRunId
        && contextEstimateSourcesEqual(previous.source, contextSource)
        && contextEstimateQueueCountRef.current === queuedTurns.length) return
    const oldWork = contextEstimateWorkRef.current
    if (oldWork) {
      window.clearTimeout(oldWork.timer)
      oldWork.controller.abort()
      contextEstimateWorkRef.current = null
    }
    contextEstimateQueueCountRef.current = queuedTurns.length
    const sequence = ++contextEstimateSequenceRef.current
    const conversationId = selectedConversationId
    const identity = conversationId ? {
      sequence,
      conversationId,
      candidateMessage,
      source: contextSource,
      ...(contextResumeRunId ? { resumeRunId: contextResumeRunId } : {}),
    } : null
    contextEstimateIdentityRef.current = identity
    setContextEstimateStatus('pending')
    setContextEstimateStatusIdentity(identity)

    if (!identity) {
      setContextEstimate(null)
      setContextEstimateIdentity(null)
      setContextEstimateStatus('pending')
      setContextEstimateStatusIdentity(null)
      return
    }
    if (queuedTurns.length > 0) return

    const controller = new AbortController()
    const timer = window.setTimeout(() => {
      setContextEstimateStatus('loading')
      setContextEstimateStatusIdentity(identity)
      api<unknown>(
        `/api/conversations/${encodeURIComponent(identity.conversationId)}/context-estimate`,
        { ...jsonRequest({ candidateMessage, resumeRunId: contextResumeRunId }), signal: controller.signal },
      ).then(decodeContextEstimate).then((estimate) => {
        const current = contextEstimateIdentityRef.current
        if (!controller.signal.aborted && current && contextEstimateIdentityMatches(identity, current)) {
          setContextEstimate(estimate)
          setContextEstimateIdentity(identity)
          setContextEstimateStatus('pending')
          setContextEstimateStatusIdentity(identity)
        }
      }).catch(() => {
        const current = contextEstimateIdentityRef.current
        if (!controller.signal.aborted && current && contextEstimateIdentityMatches(identity, current)) {
          setContextEstimateStatus('unavailable')
          setContextEstimateStatusIdentity(identity)
        }
      })
    }, 500)

    // Semantically identical SSE snapshots do not cancel/restart this work.
    // Its lifetime is ended only by a changed subject or unmount.
    contextEstimateWorkRef.current = { controller, timer }
  }, [selectedConversationId, messageContent, contextSource, queuedTurns.length, contextResumeRunId])

  useEffect(() => () => {
    const work = contextEstimateWorkRef.current
    if (work) {
      window.clearTimeout(work.timer)
      work.controller.abort()
      contextEstimateWorkRef.current = null
    }
    contextEstimateIdentityRef.current = null
  }, [])

  const reloadConversation = () => {
    if (!selectedConversationId || conversationReloadingRef.current) return
    conversationReloadingRef.current = true
    setPartialAssistant(null)
    setPartialReasoning(null)
    setToolCallStarts([])
    setConversationReload((current) => current + 1)
  }

  async function createAgent(event: FormEvent) {
    event.preventDefault()
    if (creatingAgentRef.current || systemPromptTooLarge) return
    creatingAgentRef.current = true
    setCreatingAgent(true)
    setChannelError('mutation', null)
    try {
      const created = await api<Agent>('/api/agents', jsonRequest({ name: agentName, systemPrompt }))
      setAgents((current) => [...current, created]
        .sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id)))
      setAgentName('')
      setSystemPrompt('')
      setCreateAgentOpen(false)
      setSelectedAgentId(created.id)
      window.requestAnimationFrame(() => document.getElementById('edit-agent-name')?.focus())
    } catch (reason) {
      setChannelError(
        'mutation',
        reason instanceof Error ? reason.message : 'Could not create agent.',
      )
    } finally {
      creatingAgentRef.current = false
      setCreatingAgent(false)
    }
  }

  async function createConversation(event: FormEvent) {
    event.preventDefault()
    if (!newConversationAgent || creatingConversationRef.current) return
    const agentId = newConversationAgent.id
    if (!tryAcquireAgentMutation(agentId)) return
    const request = {
      agentId,
      explicitNavigationGeneration: explicitNavigationGenerationRef.current,
    }
    creatingConversationRef.current = true
    setCreatingConversation(true)
    setChannelError('mutation', null)
    try {
      const created = await api<Conversation>(
        `/api/agents/${encodeURIComponent(agentId)}/conversations`,
        jsonRequest({ title: conversationTitle }),
      )
      if (created.agentId !== agentId)
        throw new Error('Created conversation returned an unexpected agent owner.')
      setConversationTitle('')
      const navigation = createdConversationNavigation(
        request,
        selectedAgentIdRef.current,
        explicitNavigationGenerationRef.current,
        created,
      )
      if (navigation) {
        pendingUnsentNavigationRef.current = {
          generation: ++unsentNavigationGenerationRef.current,
          agentId: navigation.agentId,
          conversationId: navigation.conversationId,
        }
        if (navigation.reloadCurrentAgent) setConversationListRevision((current) => current + 1)
        else setSelectedAgentId(navigation.agentId)
      }
    } catch (reason) {
      setChannelError(
        'mutation',
        reason instanceof Error ? reason.message : 'Could not create conversation.',
      )
    } finally {
      releaseAgentMutation(agentId)
      creatingConversationRef.current = false
      setCreatingConversation(false)
    }
  }

  async function updateAgent(event: FormEvent) {
    event.preventDefault()
    if (!selectedAgentId || editSystemPromptTooLarge || !tryAcquireAgentMutation(selectedAgentId)) return
    const agentId = selectedAgentId
    setSavingAgentId(agentId)
    setAgentEditStatus(null)
    setChannelError('mutation', null)
    try {
      const updated = await api<Agent>(
        `/api/agents/${encodeURIComponent(agentId)}`,
        jsonRequest({ name: editAgentName, systemPrompt: editSystemPrompt }, 'PUT'),
      )
      acknowledgeContextControlChange()
      setAgents((current) =>
        current.map((agent) => agent.id === updated.id ? updated : agent)
          .sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id)),
      )
      if (selectedAgentIdRef.current === agentId) {
        setEditAgentName(updated.name)
        setEditSystemPrompt(updated.systemPrompt)
        setAgentEditStatus('Saved.')
      }
    } catch (reason) {
      if (selectedAgentIdRef.current === agentId) {
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not update agent.',
          { agentId },
        )
      }
    } finally {
      releaseAgentMutation(agentId)
      setSavingAgentId((current) => current === agentId ? null : current)
    }
  }

  async function updateConversation(event: FormEvent) {
    event.preventDefault()
    if (!selectedAgentId || !selectedConversationId ||
        !tryAcquireConversationMutation(selectedConversationId)) return
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    const requestSelection = {
      agentId,
      conversationId,
      version: conversationSelectionVersionRef.current,
    }
    setSavingConversationId(conversationId)
    setConversationEditStatus(null)
    setChannelError('mutation', null)
    try {
      const updated = await api<Conversation>(
        `/api/conversations/${encodeURIComponent(conversationId)}`,
        jsonRequest({ title: editConversationTitle }, 'PUT'),
      )
      setConversations((current) => reconcileConversationResource(
        current,
        updated,
        selectedAgentIdRef.current,
      ))
      const currentSelection = {
        agentId: selectedAgentIdRef.current,
        conversationId: selectedConversationIdRef.current,
        version: conversationSelectionVersionRef.current,
      }
      if (conversationSelectionMatches(requestSelection, currentSelection)) {
        setEditConversationTitle(updated.title)
        setConversationEditStatus('Saved.')
      }
    } catch (reason) {
      const currentSelection = {
        agentId: selectedAgentIdRef.current,
        conversationId: selectedConversationIdRef.current,
        version: conversationSelectionVersionRef.current,
      }
      if (conversationSelectionMatches(requestSelection, currentSelection)) {
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not rename conversation.',
          { agentId, conversationId },
        )
      }
    } finally {
      releaseConversationMutation(conversationId)
      setSavingConversationId((current) => current === conversationId ? null : current)
    }
  }

  async function deleteAgent() {
    if (!selectedAgent) return
    const agentId = selectedAgent.id
    if (agentMutationsRef.current.has(agentId)) return
    const knownAgentConversations = conversations.filter((conversation) => conversation.agentId === agentId)
    const localSummary = summarizeAgentUnsentWork(composerSessionRef.current, agentId, knownAgentConversations)
    const localDescription = localSummary.conversationCount === 0
      ? 'No local drafts or queued turns are known for this agent.'
      : `${localSummary.conversationCount} ${localSummary.conversationCount === 1 ? 'conversation has' : 'conversations have'} local unsent work: ${describeLocalUnsentWork(localSummary)}`
    if (!window.confirm(`Permanently delete agent “${selectedAgent.name}” and all of its conversations and history? ${localDescription} That local unsent work will also be permanently deleted from this tab. This cannot be undone.`)) return
    if (!tryAcquireAgentMutation(agentId)) return
    setDeletingAgentId(agentId)
    setChannelError('mutation', null)
    try {
      await api<void>(`/api/agents/${encodeURIComponent(agentId)}`, { method: 'DELETE' })
      const conversationIds = knownConversationIdsForAgent(
        composerSessionRef.current,
        agentId,
        knownAgentConversations,
      )
      setComposerDrafts((current) => removeAgentFromComposerSession(
        { ...composerSessionRef.current, drafts: current }, agentId, knownAgentConversations,
      ).drafts)
      setQueuedTurnsByConversation((current) => removeAgentFromComposerSession(
        { ...composerSessionRef.current, queues: current }, agentId, knownAgentConversations,
      ).queues)
      setComposerConversations((current) => removeConversationsFromComposerSession(
        { ...composerSessionRef.current, conversations: current }, conversationIds,
      ).conversations)
      setAgents((current) => {
        const remaining = current.filter((agent) => agent.id !== agentId)
        if (selectedAgentIdRef.current === agentId) setSelectedAgentId(remaining[0]?.id ?? null)
        return remaining
      })
      if (selectedAgentIdRef.current === agentId) {
        setConversations([]); setSelectedConversationId(null); setMessages([]); setReasoningMessages([]); setRuns([])
        setToolExecutions([]); setCompactions([]); setToolCallStarts([]); setInteractiveSessions([]); setPartialAssistant(null); setPartialReasoning(null)
        setProviderProgress(null)
      }
    } catch (reason) {
      if (selectedAgentIdRef.current === agentId)
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not delete agent.',
          { agentId },
        )
    } finally {
      releaseAgentMutation(agentId)
      setDeletingAgentId((current) => current === agentId ? null : current)
    }
  }

  async function deleteConversation() {
    if (!canDeleteConversation({
      selectedAgentId,
      selectedConversationId,
      activeRun: Boolean(activeRun),
      conversationMutationInFlight: selectedConversationId
        ? conversationMutationsRef.current.has(selectedConversationId)
        : false,
      agentMutationInFlight: selectedAgentId ? agentMutationsRef.current.has(selectedAgentId) : false,
      deletionInProgress: deletingConversationId === selectedConversationId,
      localQueuedTurnCount: queuedTurns.length,
    })) return
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    if (!agentId || !conversationId) return
    const selectionVersion = conversationSelectionVersionRef.current
    const adjacentConversationId = adjacentConversationIdAfterDelete(conversations, conversationId)
    if (!tryAcquireConversationMutation(conversationId)) return
    setConversationDeletionConfirmation(null)
    setDeletingConversationId(conversationId)
    setChannelError('mutation', null)
    try {
      await api<void>(`/api/conversations/${encodeURIComponent(conversationId)}`, { method: 'DELETE' })
      setComposerDrafts((current) => removeConversationsFromComposerSession(
        { ...composerSessionRef.current, drafts: current }, [conversationId],
      ).drafts)
      setQueuedTurnsByConversation((current) => removeConversationsFromComposerSession(
        { ...composerSessionRef.current, queues: current }, [conversationId],
      ).queues)
      setComposerConversations((current) => removeConversationsFromComposerSession(
        { ...composerSessionRef.current, conversations: current }, [conversationId],
      ).conversations)
      if (selectedAgentIdRef.current === agentId)
        setConversations((current) => current.filter((item) => item.id !== conversationId))
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId) {
        setSelectedConversationId(adjacentConversationId)
        setMessages([]); setReasoningMessages([]); setRuns([]); setToolExecutions([]); setCompactions([]); setToolCallStarts([]); setInteractiveSessions([])
        setPartialAssistant(null); setPartialReasoning(null); setProviderProgress(null)
      }
    } catch (reason) {
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId)
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not delete conversation.',
          { agentId, conversationId },
        )
    } finally {
      setConversationDeletionConfirmation(null)
      releaseConversationMutation(conversationId)
      setDeletingConversationId((current) => current === conversationId ? null : current)
    }
  }

  function confirmConversationDeletion() {
    const selection = selectedAgentId && selectedConversationId
      ? { agentId: selectedAgentId, conversationId: selectedConversationId }
      : null
    const transition = transitionConversationDeletion(
      conversationDeletionConfirmation,
      selection,
      conversationDeletionAllowed,
    )
    setConversationDeletionConfirmation(transition.confirmation)
    if (transition.shouldDelete) void deleteConversation()
  }

  async function uploadAttachments(files: Iterable<File> | null) {
    const conversationId = selectedConversationId
    if (!conversationId || !files || uploadingAttachments) return
    const selected = Array.from(files)
    if (selected.length === 0) return
    if (stagedAttachments.length + selected.length > 6) {
      setAttachmentError('A turn can include at most 6 files.')
      return
    }
    if (selected.some((file) => file.size > 25 * 1024 * 1024)) {
      setAttachmentError('Each file must be no larger than 25 MiB.')
      return
    }
    const currentBytes = stagedAttachments.reduce((sum, attachment) => sum + attachment.byteLength, 0)
    if (currentBytes + selected.reduce((sum, file) => sum + file.size, 0) > 150 * 1024 * 1024) {
      setAttachmentError('Files in one turn can total at most 150 MiB.')
      return
    }
    attachmentUploadRef.current?.controller.abort()
    const operation = { conversationId, controller: new AbortController() }
    attachmentUploadRef.current = operation
    setUploadingAttachments(true)
    setAttachmentError(null)
    try {
      for (const file of selected) {
        const form = new FormData()
        form.append('file', file, file.name)
        const uploaded = await api<Attachment>(
          `/api/conversations/${encodeURIComponent(conversationId)}/attachments`,
          { method: 'POST', body: form, signal: operation.controller.signal },
        )
        if (attachmentUploadRef.current === operation &&
            selectedConversationIdRef.current === conversationId) {
          setStagedAttachments((current) => [...current, uploaded])
        }
      }
    } catch (reason) {
      if (attachmentUploadRef.current === operation && !operation.controller.signal.aborted &&
          selectedConversationIdRef.current === conversationId) {
        setAttachmentError(reason instanceof Error ? reason.message : 'File upload failed.')
      }
    } finally {
      if (attachmentUploadRef.current === operation) {
        attachmentUploadRef.current = null
        setUploadingAttachments(false)
        if (attachmentInputRef.current) attachmentInputRef.current.value = ''
      }
    }
  }

  async function removeStagedAttachment(attachmentId: string) {
    const conversationId = selectedConversationId
    if (!conversationId) return
    try {
      await api<void>(
        `/api/conversations/${encodeURIComponent(conversationId)}/attachments/${encodeURIComponent(attachmentId)}`,
        { method: 'DELETE' },
      )
      if (selectedConversationIdRef.current === conversationId) {
        setStagedAttachments((current) => current.filter((item) => item.id !== attachmentId))
        setAttachmentError(null)
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        if (stagedAttachmentRetirementConfirmed(reason, attachmentId))
          setStagedAttachments((current) => current.filter((item) => item.id !== attachmentId))
        setAttachmentError(reason instanceof Error ? reason.message : 'Could not remove file.')
      }
    }
  }

  useEffect(() => {
    if (!selectedConversationId) return
    const controller = new AbortController()
    void api<{ selectionRequired: boolean; scopes: { resumeRunId: string; createdAt: string; kind: 'ordinary' | 'isolated' }[] }>(
      `/api/conversations/${encodeURIComponent(selectedConversationId)}/execution-scopes`,
      { signal: controller.signal },
    ).then((result) => setExecutionScopes({ conversationId: selectedConversationId, ...result }))
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setChannelError('mutation', reason instanceof Error ? reason.message : 'Could not load scheduled occurrences.')
      })
    return () => controller.abort()
  }, [selectedConversationId, latestRun?.id])

  function enqueueTurn(
    conversationId: string,
    content: string,
    attachmentIds: string[] = [],
    answerToQuestionId?: string,
  ) {
    forceMessagesScrollToBottom()
    const turn: QueuedTurn = {
      id: `queued-turn-${createQueueItemId()}`,
      content,
      ...(attachmentIds.length ? { attachmentIds } : {}),
      ...(answerToQuestionId ? { answerToQuestionId } : resumeRuns[conversationId] ? { resumeRunId: resumeRuns[conversationId] } : {}),
      phase: 'pending',
    }
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: appendQueuedTurn(current[conversationId] ?? [], turn),
    }))
    setChannelError('mutation', null)
  }

  function answerQuestion(executionId: string, content: string) {
    const conversationId = selectedConversationId
    if (!conversationId || executionId !== activeQuestionId || queuedTurns.length > 0)
      return false
    enqueueTurn(conversationId, content, [], executionId)
    return true
  }

  function postMessage(event: FormEvent) {
    event.preventDefault()
    const content = messageContent
    if (selectedConversationId && editedQueuedTurn) {
      if (!content.trim() && (editedQueuedTurn.attachmentIds?.length ?? 0) === 0) return
      const conversationId = selectedConversationId
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: updateQueuedTurn(
          current[conversationId] ?? [],
          editedQueuedTurn.id,
          (turn) => transitionQueuedTurn({ ...turn, content, ...(!turn.answerToQuestionId && !turn.resumeRunId && resumeRuns[conversationId] ? { resumeRunId: resumeRuns[conversationId] } : {}) }, 'pending'),
        ),
      }))
      setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
      setEditingQueuedTurn(null)
      setChannelError('mutation', null)
      return
    }
    if (!selectedConversationId || clearingContext || manualCompacting || pendingCompaction || uploadingAttachments
        || (!content.trim() && stagedAttachments.length === 0)) return
    const conversationId = selectedConversationId
    if (executionScopes?.conversationId === conversationId && executionScopes.selectionRequired && !resumeRuns[conversationId]) {
      setChannelError('mutation', 'Choose the conversation or scheduled occurrence to continue.')
      return
    }
    enqueueTurn(
      conversationId,
      content,
      stagedAttachments.map((attachment) => attachment.id),
    )
    setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
    setStagedAttachments([])
  }

  function compactConversation() {
    const conversationId = selectedConversationId
    if (!conversationId || manualCompacting || activeRun || pendingCompaction || queuedTurns.length > 0) return
    setManualCompacting(true)
    setChannelError('mutation', null)
    void api<{ status: string; reason: string }>(
      `/api/conversations/${encodeURIComponent(conversationId)}/compactions`,
      { method: 'POST' },
    ).then((outcome) => {
      if (selectedConversationIdRef.current !== conversationId) return
      if (outcome.status === 'failed') setChannelError('mutation', outcome.reason)
    }).catch((reason: unknown) => {
      if (selectedConversationIdRef.current === conversationId)
        setChannelError('mutation', reason instanceof Error ? reason.message : 'Could not compact conversation context.')
    }).finally(() => {
      setManualCompacting(false)
    })
  }

  function clearConversationContext() {
    const conversationId = selectedConversationId
    if (!conversationId || clearingContext || manualCompacting || activeRun || pendingCompaction || queuedTurns.length > 0) return
    if (!window.confirm('Clear the model context for this conversation? The transcript stays visible, but the next message starts with no prior conversation context.')) return
    setClearingContext(true)
    setChannelError('mutation', null)
    void api<{ status: string }>(
      `/api/conversations/${encodeURIComponent(conversationId)}/context-reset`,
      { method: 'POST' },
    ).then(() => {
      if (selectedConversationIdRef.current !== conversationId) return
      // The durable-state event reloads the compaction projection. Keeping the
      // transcript intact is intentional; only its model-visible boundary moves.
    }).catch((reason: unknown) => {
      if (selectedConversationIdRef.current === conversationId)
        setChannelError('mutation', reason instanceof Error ? reason.message : 'Could not clear conversation context.')
    }).finally(() => {
      setClearingContext(false)
    })
  }

  useEffect(() => {
    const conversationId = selectedConversationId
    if (!conversationId || loadingMessages || dispatchingConversationIdsRef.current.has(conversationId)) return
    const observation = {
      activeRun: Boolean(activeRun),
      latestRun,
      runs,
    }
    const turn = dispatchableHead(queuedTurns, observation)
    if (!turn) return

    dispatchingConversationIdsRef.current.add(conversationId)
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(current[conversationId] ?? [], turn.id,
        (item) => transitionQueuedTurn(item, 'dispatching')),
    }))

    void api<Turn>(
      `/api/conversations/${encodeURIComponent(conversationId)}/turns`,
      jsonRequest(createTurnRequest(turn)),
    ).then((created) => {
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: removeDispatchedHead(current[conversationId] ?? [], turn.id),
      }))
      if (selectedConversationIdRef.current === conversationId) {
        forceMessagesScrollToBottom()
        setMessages((current) => current.some((message) => message.id === created.message.id)
          ? current : mergeOrdered(current, [created.message]))
        let acceptedRun: Run
        try {
          acceptedRun = decodeRunProviderMetrics(created.run)
        } catch (reason) {
          if (!(reason instanceof RunProviderMetricsDecodeError)) throw reason
          setChannelError('mutation',
            'Turn accepted, but returned provider metrics are invalid; awaiting refreshed run state.',
            { conversationId })
          return
        }
        // A fast provider can stream before this creation response returns. Preserve
        // live state for the validated run while discarding unrelated residue.
        setPartialAssistant((current) => retainPartialAssistantForRun(current, acceptedRun.id))
        setPartialReasoning((current) => retainPartialAssistantForRun(current, acceptedRun.id))
        setToolCallStarts((current) => retainToolCallStartsForRun(current, acceptedRun.id))
        setProviderProgress((current) => current?.runId === acceptedRun.id ? current : null)
        setRuns((current) => reconcileRuns(current, [acceptedRun]))
        setChannelError('mutation', null)
      }
    }).catch((reason: unknown) => {
      const conflict = reason instanceof ApiError && reason.status === 409
        && (reason.code === 'conversation_busy' || reason.code === 'conversation_wake_pending')
      if (conflict) {
        const wakePending = reason.code === 'conversation_wake_pending'
        const conflictedRunId = latestRun?.id ?? null
        return api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/runs`)
          .then(decodeRunsProviderMetrics).then((observedRuns) => {
          const observedLatest = observedRuns.at(-1) ?? null
          const disposition = shouldWaitForTerminalAfterConflict(observedRuns, observedLatest)
          if (selectedConversationIdRef.current === conversationId) {
            setRuns((current) => reconcileRuns(current, observedRuns))
          }
          setQueuedTurnsByConversation((current) => ({
            ...current,
            [conversationId]: updateQueuedTurn(
              current[conversationId] ?? [],
              turn.id,
              (item) => wakePending
                ? {
                    ...transitionQueuedTurn(
                      item, 'waiting-for-terminal', conflictedRunId),
                    waitForInternalWake: true,
                  }
                : transitionQueuedTurn(
                    item,
                    disposition.wait
                      ? 'waiting-for-terminal'
                      : (observedLatest?.id ?? null) !== conflictedRunId
                        ? 'pending'
                        : 'failed',
                    disposition.wait ? disposition.retryAfterRunId : undefined,
                    disposition.wait || (observedLatest?.id ?? null) !== conflictedRunId
                      ? undefined
                      : 'The server rejected this turn because an active run was not visible yet. Retry after the run state updates.',
                  ),
            ),
          }))
        }).catch((refreshReason: unknown) => {
          setQueuedTurnsByConversation((current) => ({
            ...current,
            [conversationId]: updateQueuedTurn(
              current[conversationId] ?? [],
              turn.id,
              (item) => transitionQueuedTurn(
                item,
                'failed',
                undefined,
                refreshReason instanceof Error
                  ? `Could not refresh active run state: ${refreshReason.message}`
                  : 'Could not refresh active run state.',
              ),
            ),
          }))
        })
      }
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: updateQueuedTurn(current[conversationId] ?? [], turn.id,
          (item) => transitionQueuedTurn(
            item,
            'failed',
            undefined,
            reason instanceof Error
            ? reason.message
            : 'Could not send message and start assistant.')),
      }))
      if (selectedConversationIdRef.current === conversationId) {
        setChannelError('mutation', null)
      }
      return undefined
    }).finally(() => {
      if (!dispatchingConversationIdsRef.current.has(conversationId)) return
      dispatchingConversationIdsRef.current.delete(conversationId)
    })
  }, [activeRun, latestRun, loadingMessages, queuedTurns, runs, selectedConversationId])

  function retryFailedQueuedTurn() {
    if (!selectedConversationId || !failedQueuedTurn) return
    if (failedQueuedTurn.steerRunId) {
      void steerQueuedTurn(failedQueuedTurn, failedQueuedTurn.steerRunId)
      return
    }
    const conversationId = selectedConversationId
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [],
        failedQueuedTurn.id,
        (turn) => transitionQueuedTurn({ ...turn, ...(!turn.answerToQuestionId && !turn.resumeRunId && resumeRuns[conversationId] ? { resumeRunId: resumeRuns[conversationId] } : {}) }, 'pending'),
      ),
    }))
    setChannelError('mutation', null)
  }

  function discardQueuedTurn(turnId: string) {
    if (!selectedConversationId) return
    const conversationId = selectedConversationId
    const discarded = (queuedTurnsByConversation[conversationId] ?? [])
      .find((turn) => turn.id === turnId)
    if (editingQueuedTurn?.conversationId === conversationId
        && editingQueuedTurn.original.id === turnId) {
      setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
      setEditingQueuedTurn(null)
    }
    setQueuedTurnsByConversation((current) => {
      const queue = current[conversationId] ?? []
      const remaining = removeLocalQueuedTurn(queue, turnId)
      if (remaining === queue) return current
      if (remaining.length === 0) {
        const { [conversationId]: _removed, ...rest } = current
        return rest
      }
      return { ...current, [conversationId]: remaining }
    })
    const discardedAttachmentIds = discarded?.attachmentIds ?? []
    if (discardedAttachmentIds.length > 0) void Promise.allSettled(
      discardedAttachmentIds.map((attachmentId) => api<void>(
        `/api/conversations/${encodeURIComponent(conversationId)}/attachments/${encodeURIComponent(attachmentId)}`,
        { method: 'DELETE' },
      )),
    ).then((outcomes) => {
      const failed = outcomes.filter((item): item is PromiseRejectedResult => item.status === 'rejected')
      if (failed.length === 0) return
      if (selectedConversationIdRef.current === conversationId) {
        setAttachmentError(
          'The queued turn was removed, but one or more file removals did not complete. ' +
          failed.map(item => item.reason instanceof Error ? item.reason.message : 'Removal status is unavailable.').join(' '),
        )
      }
    })
  }

  function beginQueuedTurnEdit(turn: QueuedTurn) {
    const conversationId = selectedConversationId
    if (!conversationId || turn.phase === 'dispatching') return
    if (turn.steerRunId) {
      setChannelError(
        'mutation',
        'Resolve or delete this ambiguous steering attempt before editing it.',
        { conversationId },
      )
      return
    }
    if (editingQueuedTurn) {
      setChannelError(
        'mutation',
        'Finish or cancel the queued message edit already in progress.',
        { conversationId },
      )
      return
    }
    if (messageContent.trim() || stagedAttachments.length > 0) {
      setChannelError(
        'mutation',
        'Queue or clear the current draft before editing a queued message.',
        { conversationId },
      )
      return
    }
    setEditingQueuedTurn({ conversationId, original: turn })
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [], turn.id,
        (item) => ({ ...item, phase: 'editing' }),
      ),
    }))
    setComposerDrafts((current) => setComposerDraft(current, conversationId, turn.content))
    setChannelError('mutation', null)
  }

  function cancelQueuedTurnEdit() {
    if (!editingQueuedTurn) return
    const { conversationId, original } = editingQueuedTurn
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [], original.id,
        (turn) => turn.phase === 'editing' ? original : turn,
      ),
    }))
    setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
    setEditingQueuedTurn(null)
  }

  function steerQueuedHead() {
    const conversationId = selectedConversationId
    const turn = queuedTurns[0]
    const run = activeRun
    if (!conversationId || !run || run.status !== 'running' || !turn
        || turn.phase === 'dispatching' || turn.phase === 'editing'
        || turn.steerRunId || turn.answerToQuestionId || turn.resumeRunId || (turn.attachmentIds?.length ?? 0) > 0
        || steeringQueuedTurnId) return
    void steerQueuedTurn(turn, run.id)
  }

  async function steerQueuedTurn(turn: QueuedTurn, runId: string) {
    const conversationId = selectedConversationId
    if (!conversationId || queuedTurns[0]?.id !== turn.id
        || turn.phase === 'dispatching' || turn.phase === 'editing'
        || turn.answerToQuestionId || turn.resumeRunId || (turn.attachmentIds?.length ?? 0) > 0 || steeringQueuedTurnId) return
    setSteeringQueuedTurnId(turn.id)
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [], turn.id,
        (item) => transitionQueuedTurn(
          item, 'dispatching', undefined, undefined, runId),
      ),
    }))
    try {
      const result = decodeSteerRunResponse(await api<unknown>(
        `/api/runs/${encodeURIComponent(runId)}/steer`,
        jsonRequest({ content: turn.content, requestId: turn.id }),
      ))
      let metricsRefreshError: string | null = null
      if (result.disposition === 'steered') {
        setQueuedTurnsByConversation((current) => ({
          ...current,
          [conversationId]: removeDispatchedHead(
            current[conversationId] ?? [], turn.id),
        }))
        try {
          const refreshed = await api<Message[]>(
            `/api/conversations/${encodeURIComponent(conversationId)}/messages`)
          if (selectedConversationIdRef.current === conversationId)
            setMessages((current) => mergeOrdered(current, refreshed))
        } catch { /* The durable SSE snapshot remains the fallback. */ }
      } else {
        setQueuedTurnsByConversation((current) => ({
          ...current,
          [conversationId]: updateQueuedTurn(
            current[conversationId] ?? [], turn.id,
            (item) => transitionQueuedTurn(item, 'pending'),
          ),
        }))
        try {
          const cancelled = await api<unknown>(`/api/runs/${encodeURIComponent(runId)}`)
            .then(decodeRunProviderMetrics)
          if (selectedConversationIdRef.current === conversationId)
            setRuns((current) => reconcileRuns(current, [cancelled]))
        } catch (reason) {
          // The restart is acknowledged; failed telemetry must not requeue its effects.
          if (reason instanceof RunProviderMetricsDecodeError) metricsRefreshError = reason.message
        }
      }
      setChannelError('mutation', metricsRefreshError, { conversationId })
    } catch (reason) {
      const sendAsNextTurn = reason instanceof ApiError
        && reason.status === 409
        && (reason.code === 'run_terminal' || reason.code === 'transcript_limit')
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: updateQueuedTurn(
          current[conversationId] ?? [], turn.id,
          (item) => transitionQueuedTurn(
            item,
            sendAsNextTurn ? 'pending' : 'failed',
            undefined,
            sendAsNextTurn
              ? undefined
              : reason instanceof Error ? reason.message : 'Could not steer the active run.',
            sendAsNextTurn ? undefined : runId,
          ),
        ),
      }))
      try {
        const observed = await api<unknown>(`/api/runs/${encodeURIComponent(runId)}`)
          .then(decodeRunProviderMetrics)
        if (selectedConversationIdRef.current === conversationId)
          setRuns((current) => reconcileRuns(current, [observed]))
      } catch (refreshReason) {
        if (refreshReason instanceof RunProviderMetricsDecodeError && selectedConversationIdRef.current === conversationId)
          setChannelError('mutation', refreshReason.message, { conversationId })
      }
    } finally {
      setSteeringQueuedTurnId((current) => current === turn.id ? null : current)
    }
  }

  function selectAgent(agentId: string) {
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    setSelectedAgentId(agentId)
  }

  function selectConversation(conversationId: string) {
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    setSelectedConversationId(conversationId)
  }

  async function dismissQuestion(executionId: string) {
    if (!selectedConversationId) return
    const conversationId = selectedConversationId
    try {
      await api(`/api/conversations/${encodeURIComponent(conversationId)}/pending-question/${encodeURIComponent(executionId)}`, {
        method: 'DELETE',
      })
      setPendingQuestions((current) => current.filter((question) =>
        question.executionId !== executionId))
    } catch (error) {
      setChannelError('mutation', error instanceof Error ? error.message : 'Could not dismiss the question.',
        { conversationId })
    }
  }

  async function enableDesktopNotifications() {
    if (!pushConfiguration || pushBusy) return
    setPushBusy(true)
    setPushStatus(null)
    try {
      await enablePush(pushConfiguration, pushPreferences)
      setPushState('enabled')
      setPushStatus('Desktop notifications enabled for this browser.')
    } catch (error) {
      setPushState('Notification' in window && Notification.permission === 'denied'
        ? 'denied' : 'error')
      setPushStatus(error instanceof Error ? error.message : 'Desktop notifications could not be enabled.')
    } finally {
      setPushBusy(false)
    }
  }

  async function disableDesktopNotifications() {
    if (pushBusy) return
    setPushBusy(true)
    setPushStatus(null)
    try {
      await disablePush()
      setPushState('disabled')
      setPushStatus('Desktop notifications disabled for this browser.')
    } catch (error) {
      setPushState('error')
      setPushStatus(error instanceof Error ? error.message : 'Desktop notifications could not be disabled.')
    } finally {
      setPushBusy(false)
    }
  }

  async function saveDesktopNotificationPreferences(next: PushPreferences) {
    setPushPreferences(next)
    try { writePushPreferences(localStorage, next) } catch { /* Settings still apply this session. */ }
    if (pushState !== 'enabled') return
    setPushBusy(true)
    setPushStatus(null)
    try {
      await updatePushPreferences(next)
      setPushStatus('Notification preferences saved.')
    } catch (error) {
      setPushState('error')
      setPushStatus(error instanceof Error ? error.message : 'Notification preferences could not be saved.')
    } finally {
      setPushBusy(false)
    }
  }

  async function loadRuntimeSettings() {
    if (settingsWritePendingRef.current) return
    const generation = ++settingsRequestGenerationRef.current
    setSettingsLoading(true)
    setSettingsError(null)
    try {
      const [settingsResult, ledgerResult] = await Promise.allSettled([
        api<RuntimeSettings>('/api/settings'),
        api<GoalLedgerDeploymentStatus>('/api/goal-ledger/status'),
      ])
      if (generation !== settingsRequestGenerationRef.current) return
      if (settingsResult.status === 'rejected') throw settingsResult.reason
      const loaded = settingsResult.value
      setRuntimeSettings(loaded)
      setGoalLedgerDeployment(ledgerResult.status === 'fulfilled' ? ledgerResult.value : null)
      setSettingsTokens(String(loaded.reservedCompletionTokens))
      setSettingsForegroundExecSeconds(String(loaded.foregroundExecTimeoutSeconds))
      setSettingsBackgroundExecSeconds(String(loaded.backgroundExecTimeoutSeconds))
      setSettingsInteractiveSessionLimit(String(loaded.interactiveSessionLimit))
      setSettingsArchiveSummaryCharacters(String(loaded.archiveSummaryTargetCharacters))
      setSettingsRecentSummaryCharacters(String(loaded.recentSummaryTargetCharacters))
      setSettingsGoalLedgerMaxTokens(String(loaded.goalLedgerMaxTokens))
      setSettingsGoalLedgerMode(loaded.goalLedgerMode)
      setSettingsGoalLedgerEnableThinking(loaded.goalLedgerEnableThinking)
      setSettingsCompactionEnableThinking(loaded.compactionEnableThinking)
      setSettingsGoalLedgerPromptCaching(loaded.goalLedgerPromptCaching)
      setSettingsCompactionPromptCaching(loaded.compactionPromptCaching)
      setSettingsMemoryPromptCaching(loaded.memoryPromptCaching)
      setSettingsSkillLearningPromptCaching(loaded.skillLearningPromptCaching)
      const percentage = reservePercentage(loaded.reservedCompletionTokens, providerStatus?.contextMaximum ?? null)
      setSettingsPercentage(percentage === null ? '' : percentage.toFixed(2).replace(/\.?0+$/, ''))
    } catch (error) {
      if (generation === settingsRequestGenerationRef.current)
        setSettingsError(error instanceof Error ? error.message : 'Settings could not be loaded.')
    } finally {
      if (generation === settingsRequestGenerationRef.current) setSettingsLoading(false)
    }
  }

  async function loadHttpsAutomation() {
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    httpsReadAbortRef.current?.abort()
    const controller = new AbortController()
    httpsReadAbortRef.current = controller
    const isCurrent = latestRequestGuard(httpsReadGenerationRef, controller.signal)
    setHttpsLoading(true)
    setHttpsError(null)
    try {
      const loaded = decodeHttpsAutomationStatus(await api<unknown>('/api/https', { signal: controller.signal }))
      if (!httpsMountedRef.current || !isCurrent()) return
      setHttpsAutomation(loaded)
      setHttpsNotice(null)
      if (loaded.hostname) setHttpsHostname(loaded.hostname)
    } catch (error) {
      if (httpsMountedRef.current && isCurrent())
        setHttpsError(error instanceof Error ? error.message : 'Automatic HTTPS status could not be loaded.')
    } finally {
      if (httpsMountedRef.current && isCurrent()) {
        httpsReadAbortRef.current = null
        setHttpsLoading(false)
      }
    }
  }

  function invalidateHttpsRead() {
    httpsReadGenerationRef.current += 1
    httpsReadAbortRef.current?.abort()
    httpsReadAbortRef.current = null
    setHttpsLoading(false)
  }

  useEffect(() => {
    httpsMountedRef.current = true
    return () => {
      httpsMountedRef.current = false
      httpsReadGenerationRef.current += 1
      httpsReadAbortRef.current?.abort()
      httpsReadAbortRef.current = null
    }
  }, [])

  async function configureHttps(event: FormEvent) {
    event.preventDefault()
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    const hostname = httpsHostname.trim()
    if (!hostname) { setHttpsError('Enter a DNS hostname.'); return }
    httpsWritePendingRef.current = true
    invalidateHttpsRead()
    setHttpsSaving(true)
    setHttpsError(null)
    setHttpsNotice(null)
    let acknowledged = false
    try {
      const value = await api<unknown>('/api/https', jsonRequest({ hostname }, 'PUT'), () => {
        acknowledged = true
        if (httpsMountedRef.current) {
          invalidateHttpsRead()
          setHttpsAutomation(null)
          setHttpsNotice('HTTPS configuration request acknowledged. Current configuration and certificate readiness are unverified until status is loaded.')
        }
      })
      if (!httpsMountedRef.current) return
      const updated = decodeHttpsAutomationStatus(value)
      setHttpsAutomation(updated)
      setHttpsHostname(updated.hostname ?? hostname)
      setHttpsNotice(updated.state === 'ready'
        ? 'Managed HTTPS is ready.'
        : 'Hostname saved. cert-manager is issuing the certificate; refresh status shortly.')
    } catch (error) {
      if (httpsMountedRef.current) setHttpsError(acknowledged
        ? 'HTTPS configuration request was acknowledged, but returned status is invalid or unavailable. Refresh status; do not repeat the change automatically.'
        : error instanceof Error ? error.message : 'Automatic HTTPS could not be configured.')
    } finally {
      httpsWritePendingRef.current = false
      if (httpsMountedRef.current) setHttpsSaving(false)
    }
  }

  async function disableHttps() {
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    if (!window.confirm('Disable the managed HTTPS route? Existing HTTPS tabs will need the direct HTTP address. The private CA is retained so future certificates remain trusted.')) return
    httpsWritePendingRef.current = true
    invalidateHttpsRead()
    setHttpsSaving(true)
    setHttpsError(null)
    setHttpsNotice(null)
    let acknowledged = false
    try {
      const value = await api<unknown>('/api/https', { method: 'DELETE' }, () => {
        acknowledged = true
        if (httpsMountedRef.current) {
          invalidateHttpsRead()
          setHttpsAutomation(null)
          setHttpsNotice('HTTPS disable request acknowledged. Current configuration is unverified until status is loaded.')
        }
      })
      if (!httpsMountedRef.current) return
      const updated = decodeHttpsAutomationStatus(value)
      setHttpsAutomation(updated)
      setHttpsHostname('')
      setHttpsNotice('Managed HTTPS is disabled. The private CA was retained for trust continuity.')
    } catch (error) {
      if (httpsMountedRef.current) setHttpsError(acknowledged
        ? 'HTTPS disable request was acknowledged, but returned status is invalid or unavailable. Refresh status; do not repeat the change automatically.'
        : error instanceof Error ? error.message : 'Automatic HTTPS could not be disabled.')
    } finally {
      httpsWritePendingRef.current = false
      if (httpsMountedRef.current) setHttpsSaving(false)
    }
  }

  async function loadStorageStatus() {
    storageAbortRef.current?.abort()
    const controller = new AbortController()
    storageAbortRef.current = controller
    const current = latestRequestGuard(storageRequestGenerationRef, controller.signal)
    setStorageLoading(true)
    setStorageError(null)
    try {
      const status = readStorageGovernanceStatus(await api<unknown>('/api/storage', { signal: controller.signal }))
      if (current()) setStorageStatus(status)
    } catch (error) {
      if (!current()) return
      setStorageStatus(null)
      setStorageError(error instanceof Error ? error.message : 'Storage status could not be loaded.')
    } finally {
      if (current()) setStorageLoading(false)
    }
  }

  async function startProviderLogin() {
    if (providerLoginStarting || providerLogin || activeViewRef.current !== 'settings') return
    const generation = ++providerStartGenerationRef.current
    const controller = new AbortController()
    providerStartAbortRef.current?.abort()
    providerStartAbortRef.current = controller
    setProviderLoginStarting(true)
    setProviderLoginError(null)
    try {
      if (!authenticationPlugin) return
      const login = decodeProviderAuthenticationChallenge(await api<unknown>(`/api/provider-plugins/${encodeURIComponent(authenticationPlugin.type)}/authentication/login`, {
        method: 'POST',
        signal: controller.signal,
      }))
      if (controller.signal.aborted || generation !== providerStartGenerationRef.current || activeViewRef.current !== 'settings') return
      setProviderLogin(login)
    } catch (error) {
      if (!controller.signal.aborted && generation === providerStartGenerationRef.current && activeViewRef.current === 'settings') {
        setProviderLoginError(providerAuthenticationFailureMessage(
          authenticationPlugin?.displayName ?? 'Provider', error, 'start'))
      }
    } finally {
      if (generation === providerStartGenerationRef.current) {
        if (providerStartAbortRef.current === controller) providerStartAbortRef.current = null
        if (activeViewRef.current === 'settings') setProviderLoginStarting(false)
      }
    }
  }

  function restartProviderLogin() {
    providerStartAbortRef.current?.abort()
    providerStartAbortRef.current = null
    providerPollAbortRef.current?.abort()
    providerPollAbortRef.current = null
    if (providerPollTimerRef.current !== null) window.clearTimeout(providerPollTimerRef.current)
    providerPollTimerRef.current = null
    providerStartGenerationRef.current += 1
    providerLoginGenerationRef.current += 1
    setProviderLogin(null)
    setProviderLoginError(null)
    setProviderLoginStarting(false)
  }

  async function saveRuntimeSettings(event: FormEvent) {
    event.preventDefault()
    if (!runtimeSettings || settingsSaving || settingsWritePendingRef.current) return
    const tokens = Number(settingsTokens)
    if (settingsValidation) {
      setSettingsError(settingsValidation)
      window.requestAnimationFrame(() => {
        if (settingsValidationTarget) document.getElementById(settingsValidationTarget)?.focus()
      })
      return
    }
    settingsWritePendingRef.current = true
    settingsRequestGenerationRef.current += 1
    setSettingsLoading(false)
    setSettingsSaving(true)
    setSettingsError(null)
    setSettingsStatus(null)
    try {
      const saved = await api<RuntimeSettings>('/api/settings', jsonRequest({
        reservedCompletionTokens: tokens,
        foregroundExecTimeoutSeconds: Number(settingsForegroundExecSeconds),
        backgroundExecTimeoutSeconds: Number(settingsBackgroundExecSeconds),
        interactiveSessionLimit: Number(settingsInteractiveSessionLimit),
        archiveSummaryTargetCharacters: Number(settingsArchiveSummaryCharacters),
        recentSummaryTargetCharacters: Number(settingsRecentSummaryCharacters),
        goalLedgerMaxTokens: Number(settingsGoalLedgerMaxTokens),
        goalLedgerMode: settingsGoalLedgerMode,
        goalLedgerEnableThinking: settingsGoalLedgerEnableThinking,
        compactionEnableThinking: settingsCompactionEnableThinking,
        goalLedgerPromptCaching: settingsGoalLedgerPromptCaching,
        compactionPromptCaching: settingsCompactionPromptCaching,
        memoryPromptCaching: settingsMemoryPromptCaching,
        skillLearningPromptCaching: settingsSkillLearningPromptCaching,
        expectedRevision: runtimeSettings.revision,
      }, 'PUT'))
      acknowledgeContextControlChange()
      setRuntimeSettings(saved)
      setSettingsTokens(String(saved.reservedCompletionTokens))
      setSettingsForegroundExecSeconds(String(saved.foregroundExecTimeoutSeconds))
      setSettingsBackgroundExecSeconds(String(saved.backgroundExecTimeoutSeconds))
      setSettingsInteractiveSessionLimit(String(saved.interactiveSessionLimit))
      setSettingsArchiveSummaryCharacters(String(saved.archiveSummaryTargetCharacters))
      setSettingsRecentSummaryCharacters(String(saved.recentSummaryTargetCharacters))
      setSettingsGoalLedgerMaxTokens(String(saved.goalLedgerMaxTokens))
      setSettingsGoalLedgerMode(saved.goalLedgerMode)
      setSettingsGoalLedgerEnableThinking(saved.goalLedgerEnableThinking)
      setSettingsCompactionEnableThinking(saved.compactionEnableThinking)
      setSettingsGoalLedgerPromptCaching(saved.goalLedgerPromptCaching)
      setSettingsCompactionPromptCaching(saved.compactionPromptCaching)
      setSettingsMemoryPromptCaching(saved.memoryPromptCaching)
      setSettingsSkillLearningPromptCaching(saved.skillLearningPromptCaching)
      setSettingsStatus('Saved. New provider calls, context summaries, exec commands, and interactive terminal starts will use these runtime settings.')
      // The saved override may be null (deployment fallback). Only the status
      // endpoint resolves the effective mode, canary policy and provider state.
      setGoalLedgerDeployment(null)
      const refreshed = await Promise.allSettled([
        api<ProviderStatus>('/api/provider/status'),
        api<GoalLedgerDeploymentStatus>('/api/goal-ledger/status'),
      ])
      if (refreshed[0].status === 'fulfilled') setProviderStatus(refreshed[0].value)
      if (refreshed[1].status === 'fulfilled') setGoalLedgerDeployment(refreshed[1].value)
      if (refreshed.some((result) => result.status === 'rejected'))
        setSettingsStatus('Settings saved. Live provider or goal-ledger status could not be refreshed; reopen Settings to retry.')
    } catch (error) {
      setSettingsError(error instanceof Error ? error.message : 'Settings could not be saved.')
    } finally {
      settingsWritePendingRef.current = false
      setSettingsSaving(false)
    }
  }

  function updateSettingsPercentage(value: string) {
    setSettingsPercentage(value)
    setSettingsError(null)
    setSettingsStatus(null)
    const percentage = Number(value)
    const maximum = providerStatus?.contextMaximum
    if (maximum && Number.isFinite(percentage)) setSettingsTokens(String(tokensFromPercentage(percentage, maximum)))
  }

  function openProviderForm(provider?: ProviderRecord) {
    const editorGeneration = ++providerEditorGenerationRef.current
    setSettingsRegistry('providers')
    providerFormReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    const focusOwner = document.activeElement
    if (provider) {
      refreshRegistryProviderStatus(provider.id)
      if (providerSupports(
        providerPlugins.find((plugin) => plugin.type === provider.type),
        'interactiveAuthentication',
      )) setAuthenticationPluginType(provider.type)
    } else {
      selectedSettingsProviderIdRef.current = null
      setSelectedSettingsProviderId(null)
      setRegistryProviderStatus(null)
      setRegistryStatusLoading(false)
    }
    setEditingProviderId(provider?.id ?? null)
    setProviderForm(providerDraft(provider, providerPlugins))
    setProviderFormErrors({})
    setProviderModelCatalog(null)
    setProviderModelCatalogLoading(false)
    setProviderDiscoveryConnectionStatus(null)
    setProviderError(null)
    setProviderNotice(null)
    setProviderFormMode(provider ? 'edit' : 'add')
    window.requestAnimationFrame(() => {
      // Opening owns initial focus only until an actual user focus change or a
      // different editor generation. A delayed frame must not redirect typing.
      if (providerEditorGenerationRef.current === editorGeneration && document.activeElement === focusOwner)
        document.getElementById('provider-name')?.focus()
    })
  }

  function closeProviderForm() {
    const editorGeneration = ++providerEditorGenerationRef.current
    const focusOwner = document.activeElement
    const returnFocus = providerFormReturnFocusRef.current
    providerFormReturnFocusRef.current = null
    selectedSettingsProviderIdRef.current = null
    setSelectedSettingsProviderId(null)
    setRegistryProviderStatus(null)
    setRegistryStatusLoading(false)
    setProviderFormMode('closed')
    setEditingProviderId(null)
    setProviderFormErrors({})
    setProviderModelCatalog(null)
    setProviderModelCatalogLoading(false)
    setProviderDiscoveryConnectionStatus(null)
    window.requestAnimationFrame(() => {
      if (providerEditorGenerationRef.current === editorGeneration && returnFocus?.isConnected
          && (document.activeElement === focusOwner || !focusOwner?.isConnected && document.activeElement === document.body))
        returnFocus.focus()
    })
  }

  async function saveProvider(event: FormEvent) {
    event.preventDefault()
    if (providerMutation !== null || providerMutationPendingRef.current || providerFormMode === 'closed') return
    const validation = validateProviderDraft(providerForm, providerPlugins)
    setProviderFormErrors(validation)
    if (Object.keys(validation).length > 0) {
      const configurationKey = Object.keys(validation.configuration ?? {})[0]
      const targetId = validation.name
        ? 'provider-name'
        : configurationKey
          ? `provider-configuration-${configurationKey}`
          : validation.model
            ? 'provider-model'
            : validation.requestTimeoutSeconds
              ? 'provider-timeout'
              : null
      window.requestAnimationFrame(() => {
        if (targetId) document.getElementById(targetId)?.focus()
      })
      return
    }
    const editing = providers.find((provider) => provider.id === editingProviderId)
    if (editingProviderId !== null && !editing) {
      setProviderError('The provider being edited is no longer in the current registry. Refresh the list before saving; no new provider was created.')
      return
    }
    const editorGeneration = providerEditorGenerationRef.current
    const operation = editing ? `edit:${editing.id}` : 'add'
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(operation)
    setProviderError(null)
    setProviderNotice(null)
    try {
      if (editing) {
        await api<void>(`/api/providers/${encodeURIComponent(editing.id)}`, jsonRequest(
          providerRequest(providerForm, editing.displayOrder, providerPlugins), 'PUT',
        ))
      } else {
        await api<unknown>('/api/providers', jsonRequest(
          providerRequest(providerForm, providers.length, providerPlugins),
        ))
      }
      // Acknowledgement belongs to this write; the list read is ancillary.
      acknowledgeContextControlChange()
      // Navigation may have opened another form while the request was pending.
      if (providerEditorGenerationRef.current === editorGeneration) closeProviderForm()
      setProviderNotice(editing ? 'Provider saved.' : 'Provider added.')
      const refreshed = await Promise.allSettled([loadProviders(), refreshGoalLedgerDeployment()])
      if (refreshed.some((result) => result.status === 'rejected'))
        setProviderError('The provider was saved, but its status could not be refreshed. Refresh the registry; do not repeat the creation.')
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Provider could not be saved.'
      setProviderError(providerEditorGenerationRef.current === editorGeneration
        ? message
        : `Earlier save for “${providerForm.name.trim()}” failed: ${message}`)
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  function discoverProviderModels() {
    if (providerMutation !== null || providerModelCatalogLoading || providerForm.type === 'automatic1111') return
    const draft = { ...providerForm, model: 'model-discovery' }
    const validation = validateProviderDraft(draft, providerPlugins)
    delete validation.model
    setProviderFormErrors(validation)
    if (Object.keys(validation).length > 0) return
    providerDiscoveryAbortRef.current?.abort()
    const controller = new AbortController()
    const request = { generation: providerEditorGenerationRef.current, source: captureProviderDiscoverySource(providerForm) }
    providerDiscoveryAbortRef.current = controller
    providerDiscoveryRequestRef.current = request
    const isCurrent = () => providerDiscoveryRequestIsCurrent(request, providerDiscoveryRequestRef.current,
      providerEditorGenerationRef.current, providerFormRef.current, controller.signal)
    setProviderModelCatalogLoading(true)
    setProviderDiscoveryConnectionStatus(null)
    setProviderError(null)
    void api<unknown>('/api/providers/model-catalog', { ...jsonRequest(providerRequest(draft, 0, providerPlugins)), signal: controller.signal })
      .then((value) => {
        if (!isCurrent()) return
        const catalog = decodeProviderModelCatalog(value)
        if (catalog.providerType !== providerForm.type) throw new Error('Provider model catalog returned for an unexpected plugin.')
        setProviderModelCatalog(catalog)
        const status = value && typeof value === 'object'
          ? (value as { connectionStatus?: unknown }).connectionStatus : null
        setProviderDiscoveryConnectionStatus(status === 'reachable' || status === 'unavailable' ? status : null)
        const model = catalog.models.find((item) => item.isDefault === true) ?? catalog.models[0]
        if (model) setProviderForm((current) => providerDiscoverySourceMatches(request.source, current) ? { ...current, model: model.id } : current)
        else setProviderError(catalog.error ?? 'Provider returned no selectable models.')
      })
      .catch((error: unknown) => {
        if (!isCurrent()) return
        setProviderModelCatalog(null)
        setProviderDiscoveryConnectionStatus(null)
        setProviderError(error instanceof Error ? error.message : 'Provider model catalog could not be loaded.')
      })
      .finally(() => {
        if (!isCurrent()) return
        providerDiscoveryRequestRef.current = null
        providerDiscoveryAbortRef.current = null
        setProviderModelCatalogLoading(false)
      })
  }

  async function mutateProvider(path: string, method: 'PUT' | 'DELETE', operation: string, success: string) {
    if (providerMutation !== null || providerMutationPendingRef.current) return false
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(operation)
    setProviderError(null)
    setProviderNotice(null)
    try {
      await api<void>(path, { method })
      acknowledgeContextControlChange()
      await Promise.all([loadProviders(), refreshGoalLedgerDeployment()])
      if (method === 'PUT' && operation.startsWith('default-chat:')) {
        try {
          setProviderStatus(await api<ProviderStatus>('/api/provider/status'))
        } catch {
          // The registry change succeeded; the global status summary is informational.
        }
      }
      setProviderNotice(success)
      return true
    } catch (error) {
      setProviderError(error instanceof Error ? error.message : 'Provider change failed.')
      return false
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  async function refreshGoalLedgerDeployment() {
    try {
      setGoalLedgerDeployment(await api<GoalLedgerDeploymentStatus>('/api/goal-ledger/status'))
    } catch {
      setGoalLedgerDeployment(null)
    }
  }

  async function deleteProvider(provider: ProviderRecord) {
    if (providerMutation !== null || providerMutationPendingRef.current) return
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(`delete:${provider.id}`)
    setProviderError(null)
    setProviderNotice(null)
    let removed = false
    try {
      const path = `/api/providers/${encodeURIComponent(provider.id)}`
      const preview = await api<ProviderDeletionPreview>(`${path}/deletion-preview`)
      if (selectedSettingsProviderIdRef.current !== provider.id) return
      if (preview.providerId !== provider.id) throw new Error('Provider removal preview did not match the selected provider.')
      const blocker = providerDeletionBlocker(preview)
      if (blocker) {
        setProviderError(blocker)
        return
      }
      if (!window.confirm(providerDeletionConfirmation(preview))) return
      await api<void>(providerDeletionPath(preview), { method: 'DELETE' })
      acknowledgeContextControlChange()
      removed = true
      if (selectedSettingsProviderIdRef.current === provider.id) closeProviderForm()
      await Promise.all([loadProviders(), refreshGoalLedgerDeployment()])
      const agentId = selectedAgentIdRef.current
      if (agentId) {
        const updated = await api<Conversation[]>(`/api/agents/${encodeURIComponent(agentId)}/conversations`)
        if (selectedAgentIdRef.current === agentId) {
          const byId = new Map(updated.map((conversation) => [conversation.id, conversation]))
          setConversations((current) => current.map((conversation) => conversation.providerId === provider.id
            ? byId.get(conversation.id) ?? conversation
            : conversation))
          setContextEstimate(null)
        }
      }
      setProviderNotice('Provider removed. Conversations and historical attribution were preserved.')
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Provider removal failed.'
      setProviderError(removed ? `Provider was removed, but refreshing the updated conversations failed: ${message}` : message)
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  async function reorderProvider(providerId: string, direction: -1 | 1) {
    if (providerMutation !== null || providerMutationPendingRef.current) return
    const providerIds = reorderedProviderIds(providers, providerId, direction)
    if (!providerIds) return
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(`reorder:${providerId}`)
    setProviderError(null)
    setProviderNotice(null)
    try {
      await api<void>('/api/providers/reorder', jsonRequest({ providerIds }, 'PUT'))
      await loadProviders()
      setProviderNotice('Provider order saved.')
    } catch (error) {
      setProviderError(error instanceof Error ? error.message : 'Provider order could not be saved.')
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  function applyConversationProviderSelection(conversationId: string, updated: Conversation) {
    setConversations((current) => current.map((conversation) => conversation.id === conversationId
      ? updated
      : conversation))
    setContextEstimate(null)
  }

  async function persistConversationProviderSelection(selection: ConversationProviderSelection) {
    if (!selectedConversation || conversationSelectionLocked) return
    const conversationId = selectedConversation.id
    const request = {
      generation: ++conversationSelectionGenerationRef.current,
      conversationId,
      providerId: selection.providerId,
    }
    conversationSelectionAbortRef.current?.abort()
    const controller = new AbortController()
    conversationSelectionRequestRef.current = request
    conversationSelectionAbortRef.current = controller
    setSwitchingProvider(true)
    setConversationProviderError(null)
    try {
      const updated = await api<Conversation>(
        `/api/conversations/${encodeURIComponent(conversationId)}/provider-selection`,
        { ...jsonRequest(providerSelectionRequest(selection), 'PUT'), signal: controller.signal },
      )
      if (!providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) return
      applyConversationProviderSelection(conversationId, updated)
    } catch (error) {
      if (!controller.signal.aborted && providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        setConversationProviderError(error instanceof Error ? error.message : 'Conversation selection could not be saved.')
      }
    } finally {
      if (providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) setSwitchingProvider(false)
    }
  }

  async function switchConversationProvider(providerId: string) {
    if (!selectedConversation || providerId === selectedConversation.providerId || conversationSelectionLocked) return
    const provider = enabledProviders.find((item) => item.id === providerId)
    if (!provider) return
    const conversationId = selectedConversation.id
    const request = {
      generation: ++conversationSelectionGenerationRef.current,
      conversationId,
      providerId,
    }
    conversationCatalogAbortRef.current?.abort()
    conversationCatalogAbortRef.current = null
    conversationCatalogRequestRef.current = null
    conversationSelectionAbortRef.current?.abort()
    const controller = new AbortController()
    conversationSelectionRequestRef.current = request
    conversationSelectionAbortRef.current = controller
    setSwitchingProvider(true)
    setConversationModelCatalogLoading(true)
    setConversationProviderError(null)
    try {
      const catalog = decodeProviderModelCatalog(await api<unknown>(
        `/api/providers/${encodeURIComponent(providerId)}/models`,
        { signal: controller.signal },
      ))
      if (catalog.providerId !== providerId) {
        throw new Error('Provider model catalog returned for an unexpected provider.')
      }
      const selection = deriveProviderSelection(catalog, {
        providerId: selectedConversation.providerId,
        model: selectedConversation.selectedModel,
        reasoningEffort: selectedConversation.reasoningEffort,
      })
      if (!selection) {
        throw new Error(catalog.error ?? (catalog.availability === 'unavailable'
          ? 'Provider model catalog is unavailable.'
          : 'Provider returned no selectable models.'))
      }
      const updated = await api<Conversation>(
        `/api/conversations/${encodeURIComponent(conversationId)}/provider-selection`,
        { ...jsonRequest(providerSelectionRequest(selection), 'PUT'), signal: controller.signal },
      )
      if (!providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) return
      setConversationModelCatalog(catalog)
      applyConversationProviderSelection(conversationId, updated)
    } catch (error) {
      if (!controller.signal.aborted && providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        setConversationProviderError(error instanceof Error ? error.message : 'Provider could not be switched.')
      }
    } finally {
      if (providerSelectionRequestIsCurrent(
        request,
        conversationSelectionRequestRef.current,
        selectedConversationIdRef.current,
      )) {
        setSwitchingProvider(false)
        setConversationModelCatalogLoading(false)
      }
    }
  }

  function switchConversationModel(modelId: string) {
    if (!selectedConversation || !conversationModelCatalog || conversationSelectionLocked) return
    const selection = selectionForModel(conversationModelCatalog, modelId)
    if (selection) void persistConversationProviderSelection(selection)
  }

  function switchConversationReasoning(reasoningEffort: string) {
    if (!selectedConversation || !selectedConversationModel || conversationSelectionLocked) return
    const selection = {
      providerId: selectedConversation.providerId,
      model: selectedConversationModel.id,
      reasoningEffort: reasoningEffort || null,
    }
    if (selection.reasoningEffort !== null
        && !selectedConversationModel.supportedReasoningEfforts?.includes(selection.reasoningEffort)) return
    void persistConversationProviderSelection(selection)
  }

  function refreshRegistryProviderStatus(providerId: string) {
    registryStatusAbortRef.current?.abort()
    registryStatusAbortRef.current = null
    registryStatusRequestRef.current = null
    selectedSettingsProviderIdRef.current = providerId
    setSelectedSettingsProviderId(providerId)
    setRegistryStatusLoading(true)
    setRegistryProviderStatus(null)
    setProviderError(null)
    setRegistryStatusRefreshRevision((current) => current + 1)
  }

  function openSettingsSection(section: SettingsSection) {
    providerEditorGenerationRef.current += 1
    providerFormReturnFocusRef.current = null
    registryStatusAbortRef.current?.abort()
    registryStatusAbortRef.current = null
    registryStatusRequestRef.current = null
    selectedSettingsProviderIdRef.current = null
    setSelectedSettingsProviderId(null)
    setRegistryProviderStatus(null)
    setRegistryStatusLoading(false)
    setProviderFormMode('closed')
    setEditingProviderId(null)
    setProviderFormErrors({})
    setProviderError(null)
    setProviderNotice(null)
    setSettingsSection(section)
  }

  function openSettingsRegistry(registry: SettingsRegistry) {
    setSettingsRegistry(registry)
    if (registry === 'channels') {
      openSettingsSection('channels')
    } else if (settingsSection === 'channels') {
      openSettingsSection('connections')
    }
  }

  function selectView(view: WorkspaceViewId) {
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    setActiveView(view)
    if (view === 'settings') {
      void loadRuntimeSettings()
      void loadHttpsAutomation()
      void loadStorageStatus()
      void loadProviders()
    }
  }

  function openUnsentWork(conversationId: string, agentId: string | null) {
    if (!agentId || !agents.some((agent) => agent.id === agentId)) return
    const route = safeUnsentRoute(
      { agentId, conversationId },
      agents,
      conversations,
      reconciledConversationAgentId,
    )
    if (route) {
      explicitNavigationGenerationRef.current += 1
      pendingUnsentNavigationRef.current = null
      setActiveView('chat')
      setSelectedConversationId(route.conversationId)
      return
    }
    if (agentId === reconciledConversationAgentId) return
    explicitNavigationGenerationRef.current += 1
    const request = { generation: ++unsentNavigationGenerationRef.current, agentId, conversationId }
    pendingUnsentNavigationRef.current = request
    setActiveView('chat')
    if (agentId === selectedAgentId) setConversationListRevision((current) => current + 1)
    else setSelectedAgentId(agentId)
  }

  function openChannelConversation(agentId: string, conversationId: string) {
    if (!agentsRef.current.some((agent) => agent.id === agentId)) {
      if (agentsRef.current.length === 0) {
        initialNotificationRouteRef.current = { agentId, conversationId }
        setActiveView('chat')
      }
      return
    }
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = {
      generation: ++unsentNavigationGenerationRef.current,
      agentId,
      conversationId,
    }
    setActiveView('chat')
    if (agentId === selectedAgentIdRef.current)
      setConversationListRevision((current) => current + 1)
    else setSelectedAgentId(agentId)
  }

  function removeOrphanedUnsentWork(conversationId: string) {
    const summary = summarizeConversationUnsentWork(composerSessionRef.current, conversationId)
    if (!window.confirm(`Remove this orphaned local unsent work? ${describeLocalUnsentWork(summary)} Deletion is permanent for this tab and cannot be undone.`)) return
    setComposerDrafts((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, drafts: current }, [conversationId],
    ).drafts)
    setQueuedTurnsByConversation((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, queues: current }, [conversationId],
    ).queues)
    setComposerConversations((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, conversations: current }, [conversationId],
    ).conversations)
  }

  async function cancelRun() {
    if (!activeRun || cancellingRunId) return
    const runId = activeRun.id
    const conversationId = activeRun.conversationId
    setCancellingRunId(runId)
    setChannelError('mutation', null)
    try {
      const cancelled = await api<unknown>(`/api/runs/${encodeURIComponent(runId)}/cancel`, { method: 'POST' })
        .then(decodeRunProviderMetrics)
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setPartialReasoning(null)
        setToolCallStarts((current) => current.filter((item) => item.runId !== runId))
        setRuns((current) => reconcileRuns(current, [cancelled]))
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        setChannelError(
          'mutation',
          reason instanceof RunProviderMetricsDecodeError
            ? 'Cancellation accepted, but returned provider metrics are invalid; awaiting refreshed run state.'
            : reason instanceof Error ? reason.message : 'Could not cancel assistant run.',
          { conversationId },
        )
      }
    } finally {
      setCancellingRunId(null)
    }
  }

  async function cancelExecJob(job: ExecJob) {
    if (!selectedConversationId || cancellingExecJobId) return
    const conversationId = selectedConversationId
    setCancellingExecJobId(job.id)
    setExecJobError(null)
    setExecJobNotice(null)
    try {
      const cancelled = await requestExecJobCancellation<ExecJob>(api, conversationId, job.id)
      if (selectedConversationIdRef.current === conversationId) {
        try {
          const receipt = decodeExecJobScheduling(cancelled)
          setExecJobs((current) => reconcileExecJobs(current, [receipt]))
        } catch (reason) {
          if (!(reason instanceof ExecJobSchedulingDecodeError)) throw reason
          if (reason.receipt?.id === job.id && reason.receipt.status === 'cancelled')
            setExecJobs((current) => reconcileExecJobs(current, [reason.receipt!]))
          setExecJobError('Cancellation was acknowledged, but scheduling metadata was invalid. Waiting for canonical state; do not repeat the cancellation.')
          setExecJobNotice({ conversationId, jobId: job.id, text: 'Cancellation was acknowledged; invalid returned scheduling metadata was discarded. The command was not replayed.' })
        }
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        const conflict = reason instanceof ApiError && reason.status === 409
        if (conflict) {
          setExecJobError('This job is already terminal. Refreshing its durable state…')
          try {
            const durable = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, job.id)))
            if (selectedConversationIdRef.current === conversationId) {
              setExecJobs((current) => reconcileExecJobs(current, [durable]))
            }
          } catch {
            // SSE remains the durable reconciliation path if the one-shot refresh fails.
          }
        } else {
          setExecJobError(reason instanceof Error ? reason.message : 'Could not cancel background job.')
        }
      }
    } finally {
      if (selectedConversationIdRef.current === conversationId) setCancellingExecJobId(null)
    }
  }

  async function settleExecJob(job: ExecJob) {
    if (!selectedConversationId || cancellingExecJobId) return
    const conversationId = selectedConversationId
    setCancellingExecJobId(job.id)
    setExecJobError(null)
    setExecJobNotice(null)
    try {
      const result = await requestExecJobSettlement<unknown>(api, conversationId, job.id)
      if (selectedConversationIdRef.current !== conversationId) return
      setExecJobNotice({ conversationId, jobId: job.id, text: 'Settlement request acknowledged; refreshing canonical process state. The command was not replayed.' })
      if (!isRecord(result) || result.jobId !== job.id || result.settlementConfirmed !== true)
        throw new Error('Settlement request was acknowledged, but its confirmation metadata is invalid. Refresh canonical state; do not repeat automatically.')
      setExecJobNotice({ conversationId, jobId: job.id, text: 'Process settlement confirmed. The command was not replayed.' })
      try {
        const receipt = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, job.id)))
        if (selectedConversationIdRef.current !== conversationId) return
        if (receipt.id !== job.id) throw new ExecJobSchedulingDecodeError()
        setExecJobs((current) => reconcileExecJobs(current, [receipt]))
      } catch (reason) {
        if (selectedConversationIdRef.current === conversationId)
          setExecJobError(`Process settlement was confirmed, but canonical state refresh failed: ${reason instanceof Error ? reason.message : 'unavailable'}. The command was not replayed.`)
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId)
        setExecJobError(reason instanceof Error ? reason.message : 'Process settlement could not be confirmed; its capacity lease remains held.')
    } finally {
      if (selectedConversationIdRef.current === conversationId) setCancellingExecJobId(null)
    }
  }

  return (
    <div className="app-shell">
      <a className="skip-link" href="#workspace">Skip to workspace</a>
      <header className="topbar">
        <div className="brand">
          <h1>Harness</h1>
          <span>Local command center</span>
        </div>
        <nav className="primary-navigation" aria-label="Primary navigation">
          {workspaceViewIds.map((viewId) => (
            <button
              aria-current={activeView === viewId ? 'page' : undefined}
              key={viewId}
              onClick={() => selectView(viewId)}
              type="button"
            >
              {workspaceViews[viewId].label}
              {viewId === 'chat' && pendingQuestions.length > 0 &&
                <span className="nav-attention-count" aria-label={`${pendingQuestions.length} ${pendingQuestions.length === 1 ? 'conversation needs' : 'conversations need'} input`}>{pendingQuestions.length}</span>}
            </button>
          ))}
        </nav>
        <details className="system-status">
          <summary>
            <span className={`health-dot ${apiStatus === 'unavailable' || databaseStatus === 'unavailable' ? 'unavailable' : apiStatus === 'checking' || databaseStatus === 'checking' ? 'checking' : 'ready'}`} aria-hidden="true" />
            <span>{shellHealthLabel(apiStatus, databaseStatus)}</span>
            <span className="status-provider">{providerStatus?.provider ?? 'Provider checking'}</span>
            <strong title={providerStatus?.model}>{compactModelName(providerStatus?.model)}</strong>
          </summary>
          <dl className="status-list" aria-label="System status">
            <div><dt>API</dt><dd className={apiStatus}>{apiStatus}</dd></div>
            <div><dt>Database</dt><dd className={databaseStatus}>{databaseStatus}</dd></div>
            <div><dt>Provider</dt><dd className={providerStatus?.status ?? 'checking'}>{providerStatus ? `${providerStatus.provider} · ${providerStatus.status}` : 'checking'}</dd></div>
            <div><dt>Model</dt><dd>{providerStatus?.model ?? 'checking'}</dd></div>
            <div><dt>Context</dt><dd>{providerStatus
              ? providerStatus.contextMaximum === null
                ? providerStatus.contextCapabilityStatus
                : `${providerStatus.contextMaximum.toLocaleString()} · ${providerStatus.contextCapabilityStatus}`
              : 'checking'}</dd></div>
            <div><dt>Compatibility</dt><dd>{providerStatus?.compatibilityStatus ?? 'checking'}</dd></div>
            <div><dt>Context headroom</dt><dd>{providerStatus ? providerStatus.reservedCompletionTokens.toLocaleString() : 'checking'}</dd></div>
            <div><dt>Exact count</dt><dd>{providerStatus?.exactPromptCountingStatus ?? 'checking'}</dd></div>
            <div><dt>User</dt><dd>{currentUser?.displayName ?? 'checking'}</dd></div>
          </dl>
        </details>
      </header>
      <div aria-atomic="true" aria-live="polite" className="visually-hidden">
        {latestToastCopy ? `${latestToastCopy.title}. ${latestToastCopy.body}` : ''}
      </div>

      <main id="workspace" tabIndex={-1}>

      {toasts.length > 0 && <aside aria-label="Notifications" className="notification-toasts">
        {toasts.map((notification) => {
          const copy = notificationText(notification)
          return <button key={notification.id} onClick={() => {
            openChannelConversation(notification.agentId, notification.conversationId)
            setToasts((current) => current.filter((item) => item.id !== notification.id))
          }} type="button">
            <strong>{copy.title}</strong><span>{copy.body}</span>
          </button>
        })}
      </aside>}

      <div className="error-list">
        {bootstrapError && <p className="error" role="alert">{bootstrapError}</p>}
        {conversationError && (
          <div className="error" role="alert">
            <span>{conversationError}</span>
            {selectedConversationId && errors.conversation?.scope?.conversationId === selectedConversationId && (
              <button type="button" onClick={reloadConversation}>Reload conversation</button>
            )}
          </div>
        )}
        {mutationError && <p className="error" role="alert">{mutationError}</p>}
        {composerStorageWarning && <p className="storage-warning" role="status">{composerStorageWarning}</p>}
      </div>

      {unsentWork.length > 0 && (
        <nav className="unsent-work" aria-label="Unsent work in other conversations">
          <strong>Unsent work</strong>
          <div>
            {unsentWork.map((item) => {
              const agentAvailable = item.agentId !== null && agents.some((agent) => agent.id === item.agentId)
              const loadingTarget = agentAvailable && item.agentId !== reconciledConversationAgentId
              const navigable = item.routeStatus === 'routable' || loadingTarget
              const removable = item.routeStatus !== 'routable'
              return <span className={item.headStatus !== 'ready' ? 'attention' : ''} key={item.conversationId}>
                <button disabled={!navigable} onClick={() => openUnsentWork(item.conversationId, item.agentId)} type="button">
                  {item.title} · {item.draft ? 'draft' : 'no draft'} · {item.queuedCount} queued
                  {item.headStatus === 'failed' ? ' · failed head' : item.headStatus === 'ambiguous' ? ' · delivery unknown' : ''}
                  {loadingTarget ? ' · verify target' : item.routeStatus === 'missing' ? ' · target missing' : ''}
                </button>
                {removable && <button aria-label={`Remove orphaned unsent work for ${item.title}`} onClick={() => removeOrphanedUnsentWork(item.conversationId)} type="button">Remove</button>}
              </span>
            })}
          </div>
        </nav>
      )}

      {renderWorkspaceView(activeView, {
        'skill-library': () => <SkillLibraryView onContextChange={acknowledgeContextControlChange} />,
        cron: () => (
          <CronJobsView
            agent={selectedAgent}
            onOpenAgents={() => selectView('agents')}
            providerPlugins={providerPlugins}
            providers={providers}
            request={api}
          />
        ),
        'memory-wiki': () => (
          <WorkspaceFrame
            labelledBy="memory-wiki-title"
            view="memory-wiki"
            rail={(
              <WorkspaceRail className="memory-wiki-rail" labelledBy="memory-wiki-title">
                <WorkspaceHeader
                  actions={<>
                    {selectedAgent && <button aria-label="Refresh memory wiki pages" disabled={wikiLoading} onClick={() => setWikiRefresh((value) => value + 1)} type="button">Refresh pages</button>}
                    <span className="count-badge" aria-label={`${wikiPages.length} loaded wiki ${wikiPages.length === 1 ? 'page' : 'pages'}`}>{wikiPages.length}</span>
                  </>}
                  eyebrow={selectedAgent ? `Agent · ${selectedAgent.name}` : 'No agent selected'}
                  title="Memory Wiki"
                  titleId="memory-wiki-title"
                />
                {selectedAgent && <MemoryIndexPanel agentId={selectedAgent.id} key={selectedAgent.id} request={api} />}
                {selectedAgent && <details className="wiki-maintenance" aria-label="Memory maintenance status">
                  <summary><span><strong>Maintenance</strong><small>{wikiMaintenance ? `${wikiMaintenance.pageCount} pages · ${wikiMaintenance.dreamBacklog} awaiting review` : wikiMaintenanceUnavailable ? 'Unavailable' : 'Loading…'}</small></span></summary>
                  <div className="wiki-maintenance-body">
                    <button aria-label="Refresh memory maintenance status" className="wiki-maintenance-refresh" onClick={() => setWikiMaintenanceRefresh((value) => value + 1)} type="button">Refresh status</button>
                    {wikiMaintenance?.curation && <div className="wiki-curation-status">
                      <strong>Curation · {wikiMaintenance.curation.state.replaceAll('_', ' ')}</strong>
                      <small>{wikiMaintenance.curation.readyExplicit} due explicit edits · {wikiMaintenance.curation.readyDream} due Dream candidates · {wikiMaintenance.curation.processing} processing · {wikiMaintenance.curation.delayed} delayed · {wikiMaintenance.curation.failed} failed</small>
                      <small>Due work may still be behind an earlier ordered edit. {wikiMaintenance.curation.oldestReadyAt ? `Oldest due: ${new Date(wikiMaintenance.curation.oldestReadyAt).toLocaleString()}. ` : ''}{wikiMaintenance.curation.nextRetryAt ? `Next retry eligibility: ${new Date(wikiMaintenance.curation.nextRetryAt).toLocaleString()}.` : ''}</small>
                      {wikiMaintenance.curation.state === 'ordered_head_backoff' && wikiMaintenance.curation.headLastError && <small>
                        Ordered head last failed with {wikiMaintenance.curation.headLastError}.{wikiMaintenance.curation.headLastError === 'provider_unavailable' ? ' The curator provider is unavailable: requests stay pending without using their attempt budget and retry at most every 15 minutes until it recovers.' : ''}
                      </small>}
                      <small>{wikiMaintenance.curation.applied} applied · {wikiMaintenance.curation.alreadyRepresented} already represented · {wikiMaintenance.curation.notRetained} explicitly not retained. Legacy completed work may lack these dispositions.</small>
                      {wikiMaintenance.curation.failed > 0 && <small className="error">
                        Failed: {describeCurationFailures(wikiMaintenance.curation.failedErrors) || wikiMaintenance.curation.failed}. Failed requests are not retried automatically; correct the cause, then requeue them explicitly.
                      </small>}
                    </div>}
                    <CurationRecoveryControl agentId={selectedAgent.id} failed={wikiMaintenance?.curation?.failed ?? 0} key={selectedAgent.id}
                      onSettled={() => setWikiMaintenanceRefresh((value) => value + 1)} request={api} />
                    {wikiMaintenance && <>
                    <small>Dreaming · {wikiMaintenance.dream?.status ?? 'not started'}{wikiMaintenance.dream ? ` · ${wikiMaintenance.dream.providerCalls} calls (one source chunk per quantum) · last ${wikiMaintenance.dream.lastSucceededAt ? new Date(wikiMaintenance.dream.lastSucceededAt).toLocaleString() : 'never'} · next ${new Date(wikiMaintenance.dream.nextDueAt).toLocaleString()}` : ''}</small>
                    <small>Consolidation · {wikiMaintenance.consolidation?.status ?? 'not started'}{wikiMaintenance.consolidation ? ` · ${wikiMaintenance.consolidation.providerCalls}/${wikiMaintenance.consolidation.callLimit} calls · ${wikiMaintenance.consolidation.consolidationComplete ? 'snapshot complete' : 'snapshot in progress'} · last ${wikiMaintenance.consolidation.lastSucceededAt ? new Date(wikiMaintenance.consolidation.lastSucceededAt).toLocaleString() : 'never'} · next ${new Date(wikiMaintenance.consolidation.nextDueAt).toLocaleString()}` : ''}</small>
                    {wikiMaintenance.consolidationProgress && <small className={wikiMaintenance.consolidationProgress.throughputWarning ? 'error' : undefined}>
                      Revision {wikiMaintenance.consolidationProgress.lastConsolidatedRevision}/{wikiMaintenance.consolidationProgress.currentRevision} · {wikiMaintenance.consolidationProgress.pendingReviewPages} pages pending · {wikiMaintenance.consolidationProgress.dirtyIndexPages} routing indexes pending · {wikiMaintenance.consolidationProgress.embeddedPages} embedded · minimum budget windows, not an ETA: {wikiMaintenance.consolidationProgress.estimatedCatchUpDays} day{wikiMaintenance.consolidationProgress.estimatedCatchUpDays === 1 ? '' : 's'}
                    </small>}
                    <small>{wikiMaintenance.activeDreamTranscripts} active transcripts · {wikiMaintenance.pendingDreamPages} open pages ({wikiMaintenance.delayedDreamPages} age-gated) · stages {wikiMaintenance.stageOnePages}/{wikiMaintenance.stageTwoPages}/{wikiMaintenance.stageThreePages}</small>
                    <small>Partial tails flush after {wikiMaintenance.idleTailHours} idle hours; later stages wait {wikiMaintenance.stageDelayHours} hours.</small>
                    {wikiMaintenance.transcripts.length > 0 && <details>
                      <summary>{wikiMaintenance.transcripts.length} transcript{wikiMaintenance.transcripts.length === 1 ? '' : 's'} with review work</summary>
                      {wikiMaintenance.transcripts.map((transcript) => <small key={transcript.conversationId}>
                        {transcript.title} · {transcript.backlogMessages} messages · {transcript.openPages} pages · stages {transcript.stageOnePages}/{transcript.stageTwoPages}/{transcript.stageThreePages}{transcript.activeStatus ? ` · ${transcript.activeStatus}` : ''}{transcript.nextEligibleAt ? ` · next ${new Date(transcript.nextEligibleAt).toLocaleString()}` : ''}
                      </small>)}
                    </details>}
                    {wikiMaintenance.dream && <small>{wikiMaintenance.dream.processedCount} stage-message reviews completed · {wikiMaintenance.dream.attempts} consecutive failed attempts</small>}
                    {wikiMaintenance.consolidation && <small>{wikiMaintenance.consolidation.processedCount} pages reviewed · {wikiMaintenance.consolidation.databasePages}/{wikiMaintenance.consolidation.databasePageLimit} database-only pages · {wikiMaintenance.consolidation.candidateCount} candidates · {wikiMaintenance.consolidation.chunkCount} bounded chunks · {wikiMaintenance.consolidation.ambiguousCount} retained conservatively · {wikiMaintenance.consolidation.attempts} failed attempts{wikiMaintenance.consolidation.embeddingUnavailable ? ' · semantic routing unavailable this window' : ''}</small>}
                    {wikiMaintenance.consolidationProgress?.lastFullSweepAt && <small>Last full assurance sweep {new Date(wikiMaintenance.consolidationProgress.lastFullSweepAt).toLocaleString()} · unchanged pages rotate every {wikiMaintenance.consolidationAssuranceDays} days.</small>}
                    {wikiMaintenance.dream?.lastError && <small className="error">Dreaming · {wikiMaintenance.dream.lastError}</small>}
                    {wikiMaintenance.consolidation?.lastError && <small className="error">Consolidation · {wikiMaintenance.consolidation.lastError}</small>}
                    </>}
                  </div>
                </details>}
                <form className="wiki-search" onSubmit={(event) => {
                  event.preventDefault()
                  setWikiQuery(normalizeMemoryWikiQuery(wikiQueryInput))
                }}>
                  <label htmlFor="wiki-search">Search pages</label>
                  <div><input disabled={!selectedAgent} id="wiki-search" maxLength={MEMORY_WIKI_QUERY_MAX_LENGTH} value={wikiQueryInput} onChange={(event) => setWikiQueryInput(event.target.value)} /><button disabled={!selectedAgent || wikiLoading} type="submit">Search</button></div>
                </form>
                <nav aria-busy={wikiLoading} aria-label="Wiki topics" className="wiki-topic-navigator">
                  <div className="wiki-topic-heading"><strong>{wikiQuery ? 'Search results' : 'Topics'}</strong><small>{wikiPages.length} in this window</small></div>
                  <div className={`${workspaceClasses.list} wiki-topic-list`}>
                    {!selectedAgent && <p className="muted">Select an agent to browse its wiki.</p>}
                    {selectedAgent && wikiLoading && <p className="muted" role="status">Loading pages…</p>}
                    <WikiTopicTree pages={wikiPages} selected={selectedWikiPage?.id ?? selectedWikiPageId} select={setSelectedWikiPageId} />
                    {selectedAgent && !wikiLoading && !wikiError && wikiPages.length === 0 && <p className="muted">{wikiAfter ? 'No more matching pages at this cursor.' : 'No matching Wiki pages.'}</p>}
                  </div>
                  <div className="wiki-topic-footer">
                    <div className="wiki-pagination">
                      <button type="button" disabled={!selectedAgent || wikiLoading || wikiCursorHistory.current.length === 0} onClick={() => { if (!wikiPageNavigationPending.current && wikiCursorHistory.current.length) { wikiPageNavigationPending.current = true; setWikiLoading(true); setWikiAfter(wikiCursorHistory.current.pop() ?? null) } }}>Previous topics</button>
                      <button type="button" disabled={!selectedAgent || wikiLoading || !wikiNext} onClick={() => { if (wikiNext && !wikiPageNavigationPending.current) { wikiPageNavigationPending.current = true; setWikiLoading(true); wikiCursorHistory.current.push(wikiAfter); setWikiAfter(wikiNext); setWikiNext(null) } }}>Next topics</button>
                    </div>
                    {selectedAgent && <small>Folders are derived from page paths.</small>}
                  </div>
                </nav>
              </WorkspaceRail>
            )}
          >
            <WorkspaceContent label="Memory wiki page">
              {wikiError && <p className="error wiki-error" role="alert">{wikiError}</p>}
              {wikiPageLoading && <WorkspaceEmptyState><p className="muted" role="status">Loading wiki page…</p></WorkspaceEmptyState>}
              {!wikiPageLoading && wikiLoading && !selectedWikiPage && <WorkspaceEmptyState announce description="Fetching this agent’s durable memory pages." title="Loading wiki pages…" />}
              {!wikiPageLoading && selectedWikiPage && <>
                <WorkspaceHeader eyebrow={selectedWikiPage.path} meta={`Updated ${new Date(selectedWikiPage.updatedAt).toLocaleString()}`} title={selectedWikiPage.title} titleId="wiki-page-title" />
                <WorkspaceBody as="article" className="wiki-page" labelledBy="wiki-page-title"><nav className="wiki-breadcrumbs" aria-label="Wiki topic path">{selectedWikiPage.path.split('/').map((segment, index, parts) => <button key={index} type="button" onClick={() => { const path = parts.slice(0, index + 1).join('/'); wikiCursorHistory.current = []; setWikiQueryInput(path); setWikiQuery(path); setWikiAfter(null) }}>{segment}</button>)}</nav>
                  <MessageBody kind="wiki" content={selectedWikiPage.markdown} onWikiNavigate={path => setSelectedWikiPageId(`wiki:${path}`)} />
                  <aside className="wiki-link-inspection" aria-label="Wiki organization and links">
                    {!wikiLinks ? <small>Link and structure inspection is pending or unavailable; article content remains usable.</small> : <>
                      {wikiLinks.lint.map((issue, index) => <p key={index}><strong>{issue.code}</strong>: {issue.message}</p>)}
                      {wikiLinks.missingTargets.length > 0 && <p>Unresolved references: {wikiLinks.missingTargets.join(', ')}</p>}
                      <strong>Linked from</strong>{wikiLinks.backlinks.map(link => <button type="button" key={link.id} onClick={() => setSelectedWikiPageId(link.id)}>{link.title} ({link.path})</button>)}
                      {wikiLinks.backlinks.length === 0 && <small>No links found in the inspected window.</small>}
                      {wikiLinks.incomplete && <small>Backlink scan reached its bound; this is not an exhaustive list.</small>}
                    </>}
                  </aside></WorkspaceBody>
              </>}
              {!wikiPageLoading && !wikiLoading && !selectedWikiPage && !wikiError && <WorkspaceEmptyState description="Choose a page from the list." title="No wiki page selected" />}
            </WorkspaceContent>
          </WorkspaceFrame>
        ),
        settings: () => (
          <ChannelSettings
            active={settingsRegistry === 'channels'}
            agents={agents}
            onOpenConversation={openChannelConversation}
            onSelectAccount={() => openSettingsSection('channels')}
            providerPlugins={providerPlugins}
            providers={providers}
            request={api}
          >
            {(channelSettings) => <WorkspaceFrame
              labelledBy="settings-title"
              view="settings"
              rail={(
                <WorkspaceRail label="Settings navigation">
              <WorkspaceHeader
                actions={<span className="count-badge" aria-label={settingsRegistry === 'providers'
                  ? `${providers.length} ${providers.length === 1 ? 'provider' : 'providers'}`
                  : `${channelSettings.accountCount} channel ${channelSettings.accountCount === 1 ? 'account' : 'accounts'}`}>{settingsRegistry === 'providers' ? providers.length : channelSettings.accountCount}</span>}
                eyebrow="Configure"
                title="Settings"
                titleId="settings-title"
              />
              <nav aria-label="Settings sections" className="settings-navigation">
                <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'connections' ? 'true' : undefined} onClick={() => openSettingsSection('connections')} type="button">
                  <span><strong>Connections</strong><small>Accounts, HTTPS, and notifications</small></span>
                  <span className="row-arrow" aria-hidden="true">›</span>
                </button>
                <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'runtime' ? 'true' : undefined} onClick={() => openSettingsSection('runtime')} type="button">
                  <span><strong>Runtime</strong><small>Context and command limits</small></span>
                  <span className="row-arrow" aria-hidden="true">›</span>
                </button>
                <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'web-search' ? 'true' : undefined} onClick={() => openSettingsSection('web-search')} type="button">
                  <span><strong>Web Search</strong><small>Brave API key and search defaults</small></span>
                  <span className="row-arrow" aria-hidden="true">›</span>
                </button>
                <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'storage' ? 'true' : undefined} onClick={() => openSettingsSection('storage')} type="button">
                  <span><strong>Storage</strong><small>Durability and housekeeping</small></span>
                  <span className="row-arrow" aria-hidden="true">›</span>
                </button>
              </nav>
              <nav aria-label="Settings registries" className="settings-registry-tabs">
                <button aria-current={settingsRegistry === 'providers' ? 'true' : undefined} onClick={() => openSettingsRegistry('providers')} type="button">Providers</button>
                <button aria-current={settingsRegistry === 'channels' ? 'true' : undefined} onClick={() => openSettingsRegistry('channels')} type="button">Channels</button>
              </nav>
              {settingsRegistry === 'providers' ? <>
                <button className="rail-action" onClick={() => openProviderForm()} type="button">
                  <span className="rail-action-icon" aria-hidden="true">+</span>
                  <span><strong>Add provider</strong><small>Register a new connection</small></span>
                  <span className="row-arrow" aria-hidden="true">›</span>
                </button>
                <div className="provider-rail-list settings-registry-list" aria-busy={providersLoading}>
                {providersLoading && <p className="muted" role="status">Loading providers…</p>}
                {!providersLoading && providers.length === 0 && <p className="muted">No providers registered.</p>}
                {providers.map((provider, index) => (
                  <article className={`provider-rail-card ${selectedSettingsProviderId === provider.id ? 'selected' : ''}`} key={provider.id}>
                    <button aria-current={selectedSettingsProviderId === provider.id ? 'true' : undefined} className="provider-card-select" onClick={() => openProviderForm(provider)} type="button">
                      <span><strong>{provider.name}</strong><small>{provider.type === 'automatic1111' ? 'Last A1111 generation settings' : provider.model}</small></span>
                      <span className={`status-chip ${provider.enabled ? 'reachable' : 'unavailable'}`}>{provider.enabled ? 'enabled' : 'disabled'}</span>
                    </button>
                    <div className="provider-badges">
                      <span>{provider.type}</span>
                      {provider.isDefaultChat && <span>Chat default</span>}
                      {provider.isDefaultCompaction && <span>Compaction default</span>}
                      {provider.isDefaultMemoryCurator && <span>Default memory curator</span>}
                      {provider.isDefaultEmbedding && <span>Embedding default</span>}
                      {provider.isDefaultImageGeneration && <span>Image default</span>}
                      {provider.isDefaultGoalLedger && <span>Goal ledger</span>}
                      {provider.isDefaultSkillLearning && <span>Skill learning</span>}
                    </div>
                    <div className="provider-row-actions">
                      <button aria-label={`Move ${provider.name} up`} disabled={index === 0 || providerMutation !== null} onClick={() => void reorderProvider(provider.id, -1)} type="button">↑</button>
                      <button aria-label={`Move ${provider.name} down`} disabled={index === providers.length - 1 || providerMutation !== null} onClick={() => void reorderProvider(provider.id, 1)} type="button">↓</button>
                    </div>
                  </article>
                ))}
                </div>
              </> : channelSettings.rail}
                </WorkspaceRail>
              )}
            >
          <WorkspaceContent labelledBy="settings-content-title">
            <WorkspaceHeader
              actions={providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'channels'
                ? channelSettings.actions
                : undefined}
              eyebrow={providerFormMode !== 'closed' || selectedSettingsProviderId
                ? 'Provider configuration'
                : settingsSection === 'channels' ? 'Channel configuration' : 'Workspace settings'}
              meta={providerFormMode === 'add'
                ? 'Register one installed provider plugin.'
                : selectedRegistryProvider
                  ? 'Edit this provider, inspect its health, and assign its roles.'
                  : settingsSection === 'channels'
                    ? channelSettings.description
                    : settingsSectionPresentation.description}
              title={providerFormMode === 'add'
                ? 'Add provider'
                : selectedRegistryProvider?.name
                  ?? (settingsSection === 'channels'
                    ? channelSettings.title
                    : settingsSectionPresentation.title)}
              titleId="settings-content-title"
            />
            <WorkspaceBody className="settings-body">
              {(providerFormMode !== 'closed' || selectedRegistryProvider || settingsSection === 'connections') && <section aria-label={providerFormMode !== 'closed' || selectedRegistryProvider ? 'Provider configuration' : 'Connections'} className="settings-group">
              {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'connections' && authenticationPlugin && <section className={`${workspaceClasses.surface} provider-auth-card`} aria-labelledby="provider-auth-title">
                <WorkspaceSurfaceHeader
                  actions={<div className="provider-auth-actions">
                    {authenticationPlugins.length > 1 && <label>Authentication provider<select value={authenticationPlugin.type} onChange={(event) => setAuthenticationPluginType(event.target.value)}>{authenticationPlugins.map((plugin) => <option key={plugin.type} value={plugin.type}>{plugin.displayName}</option>)}</select></label>}
                    <button className="secondary-button" disabled={providerAccountLoading || providerLoginStarting} onClick={() => setProviderAccountRevision((current) => current + 1)} type="button">Refresh</button>
                  </div>}
                  description="Connect this Harness workspace to the provider."
                  title={`${authenticationPlugin.displayName} account`}
                  titleId="provider-auth-title"
                />
                <div aria-live="polite">
                  {providerAccountLoading && <p className="muted" role="status">Checking {authenticationPlugin.displayName} account…</p>}
                  {!providerAccountLoading && providerAccountError && <div className="provider-auth-error" role="alert"><p>{providerAccountError}</p><button onClick={() => setProviderAccountRevision((current) => current + 1)} type="button">Retry</button></div>}
                  {!providerAccountLoading && !providerAccountError && providerAccount?.authenticated && <>
                    <p className="provider-auth-connected"><strong>Connected</strong><span>{authenticationPlugin.displayName} authentication is active for this workspace.</span></p>
                    {providerAccountDetails(providerAccount).length > 0 && <dl className="provider-detail-grid provider-auth-details">
                      {providerAccountDetails(providerAccount).map((detail) => <div key={detail.label}><dt>{detail.label}</dt><dd>{detail.value}</dd></div>)}
                    </dl>}
                  </>}
                  {!providerAccountLoading && !providerAccountError && providerAccount && !providerAccount.authenticated && <>
                    {!providerLogin && <>
                      <p className="muted">No {authenticationPlugin.displayName} account is connected. Connect it here.</p>
                      {providerLoginError && <p className="provider-auth-login-error" role="alert">{providerLoginError}</p>}
                      <button className="provider-auth-connect-button" disabled={providerLoginStarting} onClick={() => void startProviderLogin()} type="button">{providerLoginStarting ? `Starting ${authenticationPlugin.displayName} sign-in…` : `Connect ${authenticationPlugin.displayName}`}</button>
                    </>}
                    {providerLogin && <div className="provider-auth-login-flow">
                      <p className="provider-auth-login-status" role="status"><strong>Waiting for sign-in</strong><span>Complete the device sign-in before {formatProviderAuthenticationExpiry(providerLogin.expiresAt)}.</span></p>
                      <p className="provider-auth-user-code" aria-label={`${authenticationPlugin.displayName} sign-in code: ${providerLogin.userCode}`}>{providerLogin.userCode}</p>
                      <a className="provider-auth-verification-link" href={providerLogin.verificationUrl} rel="noopener noreferrer" target="_blank">Open {authenticationPlugin.displayName} verification page</a>
                      <ol>
                        <li>Open the verification page in a new tab.</li>
                        <li>Enter the code shown above.</li>
                        <li>Finish sign-in and keep this page open.</li>
                      </ol>
                      <button className="secondary-button" onClick={restartProviderLogin} type="button">Start over</button>
                    </div>}
                  </>}
                </div>
              </section>}
              {providerError && <p className="error" role="alert">{providerError}</p>}
              {providerNotice && <p className="workspace-success" role="status">{providerNotice}</p>}
              {providerFormMode !== 'closed' && (
                <form aria-labelledby="provider-form-title" className={`${workspaceClasses.surface} ${workspaceClasses.form}`} noValidate onSubmit={saveProvider}>
                  <WorkspaceSurfaceHeader
                    actions={<button aria-label="Close provider form" className="icon-button" onClick={closeProviderForm} type="button">×</button>}
                    description="Configure an installed provider plugin."
                    title={providerFormMode === 'edit' ? 'Edit provider' : 'Add provider'}
                    titleId="provider-form-title"
                  />
                  <div className="provider-form-grid">
                    <label htmlFor="provider-name">Name<input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.name ? 'provider-name-error' : undefined} aria-invalid={Boolean(visibleProviderFormErrors.name)} id="provider-name" maxLength={100} required value={providerForm.name} onChange={(event) => setProviderForm({ ...providerForm, name: event.target.value })} />{visibleProviderFormErrors.name && <small className="field-error" id="provider-name-error">{visibleProviderFormErrors.name}</small>}</label>
                    <label>Type<select aria-describedby={providerFormMode === 'edit' ? 'provider-type-help' : undefined} aria-label="Type" disabled={providerFormMode === 'edit' || providerMutation !== null} value={providerForm.type} onChange={(event) => {
                      const type = event.target.value
                      const plugin = providerPlugins.find((item) => item.type === type)
                      setProviderForm({
                        ...providerForm,
                        type,
                        model: providerModelValue(type, providerForm.type === 'automatic1111' ? '' : providerForm.model),
                        configuration: Object.fromEntries((plugin?.configurationFields ?? [])
                          .filter((field) => field.kind === 'boolean')
                          .map((field) => [field.key, false])),
                      })
                      setProviderModelCatalog(null)
                      setProviderDiscoveryConnectionStatus(null)
                    }}>{providerPlugins.map((plugin) => <option key={plugin.type} value={plugin.type}>{plugin.displayName}</option>)}</select>{providerFormMode === 'edit' && <small id="provider-type-help">Create a new provider to use a different plugin type.</small>}</label>
                    {providerFormPlugin?.configurationFields.map((field) => field.kind === 'boolean'
                      ? <label className="provider-checkbox" key={field.key}><input disabled={providerMutation !== null} aria-describedby={field.helpText ? `provider-configuration-${field.key}-help` : undefined} aria-label={field.label} checked={providerForm.configuration[field.key] === true} onChange={(event) => { setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: event.target.checked } }); setProviderModelCatalog(null); setProviderDiscoveryConnectionStatus(null) }} type="checkbox" /> {field.label}{field.helpText && <small id={`provider-configuration-${field.key}-help`}>{field.helpText}</small>}</label>
                      : <label className={field.projectionName === 'baseUrl' ? 'provider-wide-field' : undefined} key={field.key}>{field.label}<input disabled={providerMutation !== null} aria-describedby={[field.helpText ? `provider-configuration-${field.key}-help` : null, visibleProviderFormErrors.configuration?.[field.key] ? `provider-configuration-${field.key}-error` : null].filter(Boolean).join(' ') || undefined} aria-invalid={Boolean(visibleProviderFormErrors.configuration?.[field.key])} aria-label={field.label} id={`provider-configuration-${field.key}`} inputMode={field.kind === 'httpUrl' ? 'url' : undefined} max={field.kind === 'integer' ? field.maximum ?? undefined : undefined} maxLength={field.kind === 'integer' ? undefined : field.maximumLength ?? undefined} min={field.kind === 'integer' ? field.minimum ?? undefined : undefined} required={field.required} type={field.kind === 'integer' ? 'number' : 'text'} value={typeof providerForm.configuration[field.key] === 'string' ? providerForm.configuration[field.key] as string : ''} onChange={(event) => { setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: event.target.value } }); setProviderModelCatalog(null); setProviderDiscoveryConnectionStatus(null) }} />{field.helpText && <small id={`provider-configuration-${field.key}-help`}>{field.helpText}</small>}{visibleProviderFormErrors.configuration?.[field.key] && <small className="field-error" id={`provider-configuration-${field.key}-error`}>{visibleProviderFormErrors.configuration[field.key]}</small>}</label>)}
                    {providerFormPlugin && providerFormPlugin.configurationFields.length === 0 && <div className="provider-wide-field"><strong>Provider-managed configuration</strong><small>This plugin does not require additional configuration.</small></div>}
                    {providerForm.type === 'automatic1111'
                      ? <div className="provider-wide-field"><strong>Settings from A1111</strong><small>Reuses the last completed replayable text-to-image generation, including its checkpoint. Agents supply both prompts; Harness fixes output to one 1024×1024 image with a random seed.</small></div>
                      : <label>Model<div className="provider-model-control">{providerModelCatalog?.availability === 'available' && providerModelCatalog.models.length > 0 ? <select aria-label="Model" disabled={providerMutation !== null} id="provider-model" required value={providerForm.model} onChange={(event) => setProviderForm({ ...providerForm, model: event.target.value })}>{providerModelCatalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select> : <input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.model ? 'provider-model-error' : undefined} aria-invalid={Boolean(visibleProviderFormErrors.model)} aria-label="Model" id="provider-model" maxLength={500} required value={providerForm.model} onChange={(event) => setProviderForm({ ...providerForm, model: event.target.value })} />}<button className="secondary-button" disabled={providerMutation !== null || providerModelCatalogLoading} onClick={discoverProviderModels} type="button">{providerModelCatalogLoading ? 'Discovering…' : 'Discover models'}</button></div><small id="provider-model-help">Discover models from this provider after entering its connection settings. Manual entry remains available when discovery is unavailable.</small>{providerDiscoveryConnectionStatus && <small className={providerDiscoveryConnectionStatus === 'reachable' ? 'provider-discovery-success' : 'field-error'}>{providerDiscoveryConnectionStatus === 'reachable' ? 'Connection verified.' : 'Model catalog loaded, but the provider health check was unavailable.'}</small>}{selectedProviderFormModel && <small className="provider-model-metadata">{selectedProviderFormModel.contextMaximum ? `Context window: ${selectedProviderFormModel.contextMaximum.toLocaleString()} tokens.` : 'Context window was not advertised.'}{selectedProviderFormModel.supportedReasoningEfforts?.length ? ` Reasoning: ${selectedProviderFormModel.supportedReasoningEfforts.join(', ')}.` : ''}</small>}{visibleProviderFormErrors.model && <small className="field-error" id="provider-model-error">{visibleProviderFormErrors.model}</small>}</label>}
                    <label>Timeout (seconds)<input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.requestTimeoutSeconds ? 'provider-timeout-error' : undefined} aria-invalid={Boolean(visibleProviderFormErrors.requestTimeoutSeconds)} id="provider-timeout" min="1" max="600" required type="number" value={providerForm.requestTimeoutSeconds} onChange={(event) => setProviderForm({ ...providerForm, requestTimeoutSeconds: event.target.value })} />{visibleProviderFormErrors.requestTimeoutSeconds && <small className="field-error" id="provider-timeout-error">{visibleProviderFormErrors.requestTimeoutSeconds}</small>}</label>
                  </div>
                  <label className="provider-checkbox"><input disabled={providerMutation !== null} checked={providerForm.enabled} onChange={(event) => setProviderForm({ ...providerForm, enabled: event.target.checked })} type="checkbox" /> Enabled</label>
                  <div className="form-actions"><button disabled={providerMutation !== null} type="submit">{providerMutation ? 'Saving…' : 'Save provider'}</button><button className="secondary-button" onClick={closeProviderForm} type="button">Cancel</button></div>
                </form>
              )}
              {selectedRegistryProvider && [selectedRegistryProvider].map((provider) => {
                const plugin = providerPlugins.find((item) => item.type === provider.type)
                const hasHealth = providerSupports(plugin, 'health')
                const supportsChat = providerSupportsPurpose(plugin, 'chat')
                const supportsGoalLedger = providerSupportsPurpose(plugin, 'goalLedger')
                const supportsSkillLearning = providerSupportsPurpose(plugin, 'skillLearning')
                const supportsCompaction = providerSupportsPurpose(plugin, 'compaction')
                const supportsMemoryCurator = providerSupportsPurpose(plugin, 'memoryCurator')
                const supportsEmbeddings = providerSupportsPurpose(plugin, 'embedding')
                const supportsSpeechToText = providerSupportsPurpose(plugin, 'speechToText')
                const supportsTextToSpeech = providerSupportsPurpose(plugin, 'textToSpeech')
                const supportsImageGeneration = providerSupportsPurpose(plugin, 'imageGeneration')
                return (
                <article className={`${workspaceClasses.surface} provider-detail-card`} key={provider.id}>
                  <WorkspaceSurfaceHeader
                    actions={<span className={`status-chip ${provider.enabled ? 'reachable' : 'unavailable'}`}>{provider.enabled ? 'enabled' : 'disabled'}</span>}
                    description="Check current reachability and assign this provider to supported workloads."
                    title="Health and roles"
                  />
                  <div className="provider-badges provider-detail-badges">
                    {provider.isDefaultChat && <span>Default chat</span>}
                    {provider.isDefaultCompaction && <span>Default compaction</span>}
                    {provider.isDefaultMemoryCurator && <span>Default memory curator</span>}
                    {provider.isDefaultEmbedding && <span>Default embedding</span>}
                    {provider.isDefaultSpeechToText && <span>Default speech to text</span>}
                    {provider.isDefaultTextToSpeech && <span>Default text to speech</span>}
                    {provider.isDefaultImageGeneration && <span>Default image generation</span>}
                    {provider.isDefaultGoalLedger && <span>Goal ledger observer</span>}
                    {provider.isDefaultSkillLearning && <span>Skill learning</span>}
                  </div>
                  <div className="provider-live-status" aria-live="polite">
                    <strong>Live status</strong>
                    {!hasHealth && <span>This plugin does not expose health information.</span>}
                    {hasHealth && registryStatusLoading && <span>Checking…</span>}
                    {hasHealth && !registryStatusLoading && registryProviderStatus && <span>{registryProviderStatus.status}{registryProviderStatus.metadata && <> · context {registryProviderStatus.metadata.capability.contextMaximum?.toLocaleString() ?? registryProviderStatus.metadata.capability.status} · compatibility {registryProviderStatus.metadata.compatibility.status}</>}</span>}
                  </div>
                  <div className="provider-detail-actions">
                    {hasHealth && <button aria-label={`Refresh status for ${provider.name}`} disabled={providerMutation !== null} onClick={() => void refreshRegistryProviderStatus(provider.id)} type="button">Refresh status</button>}
                    {supportsChat && <button disabled={!provider.enabled || provider.isDefaultChat || providerMutation !== null} onClick={() => void mutateProvider(`/api/providers/default-chat/${encodeURIComponent(provider.id)}`, 'PUT', `default-chat:${provider.id}`, 'Default chat provider saved.')} type="button">Set chat default</button>}
                    {supportsGoalLedger && (provider.isDefaultGoalLedger
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultGoalLedgerProviderPath(), 'DELETE', 'clear-goal-ledger', 'Goal-ledger observer provider cleared.')} type="button">Clear goal ledger</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultGoalLedgerProviderPath(provider.id), 'PUT', `default-goal-ledger:${provider.id}`, 'Goal-ledger observer provider saved.')} type="button">Set goal ledger</button>)}
                    {supportsSkillLearning && (provider.isDefaultSkillLearning
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultSkillLearningProviderPath(), 'DELETE', 'clear-skill-learning', 'Skill-learning provider cleared.')} type="button">Clear skill learning</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultSkillLearningProviderPath(provider.id), 'PUT', `default-skill-learning:${provider.id}`, 'Skill-learning provider saved.')} type="button">Set skill learning</button>)}
                    {supportsCompaction && (provider.isDefaultCompaction
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider('/api/providers/default-compaction', 'DELETE', 'clear-compaction', 'Compaction now follows the chat default.')} type="button">Use chat fallback</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(`/api/providers/default-compaction/${encodeURIComponent(provider.id)}`, 'PUT', `default-compaction:${provider.id}`, 'Explicit compaction provider saved.')} type="button">Set compaction default</button>)}
                    {supportsMemoryCurator && (provider.isDefaultMemoryCurator
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultMemoryCuratorProviderPath(), 'DELETE', 'clear-memory-curator', 'Memory curation now follows its fallback chain.')} type="button">Use curator fallback</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultMemoryCuratorProviderPath(provider.id), 'PUT', `default-memory-curator:${provider.id}`, 'Explicit memory curator provider saved.')} type="button">Set memory curator default</button>)}
                    {supportsEmbeddings && <button disabled={!provider.enabled || (plugin?.configurationFields.some((field) => field.projectionName === 'embeddingDimensions') && provider.embeddingDimensions === null) || provider.isDefaultEmbedding || providerMutation !== null} onClick={() => void mutateProvider(`/api/providers/default-embedding/${encodeURIComponent(provider.id)}`, 'PUT', `default-embedding:${provider.id}`, 'Default embedding provider saved.')} type="button">Set embedding default</button>}
                    {supportsSpeechToText && (provider.isDefaultSpeechToText
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultSpeechToTextProviderPath(), 'DELETE', 'clear-speech-to-text', 'Speech-to-text default cleared.')} type="button">Clear STT default</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultSpeechToTextProviderPath(provider.id), 'PUT', `default-speech-to-text:${provider.id}`, 'Default speech-to-text provider saved.')} type="button">Set STT default</button>)}
                    {supportsTextToSpeech && (provider.isDefaultTextToSpeech
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultTextToSpeechProviderPath(), 'DELETE', 'clear-text-to-speech', 'Text-to-speech default cleared.')} type="button">Clear TTS default</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultTextToSpeechProviderPath(provider.id), 'PUT', `default-text-to-speech:${provider.id}`, 'Default text-to-speech provider saved.')} type="button">Set TTS default</button>)}
                    {supportsImageGeneration && (provider.isDefaultImageGeneration
                      ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultImageGenerationProviderPath(), 'DELETE', 'clear-image-generation', 'Image-generation default cleared.')} type="button">Clear image default</button>
                      : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultImageGenerationProviderPath(provider.id), 'PUT', `default-image-generation:${provider.id}`, 'Default image-generation provider saved.')} type="button">Set image default</button>)}
                  </div>
                  <details className="provider-danger-zone">
                    <summary><span><strong>Remove provider</strong><small>Move conversations to the chat default; preserve history.</small></span><span aria-hidden="true">›</span></summary>
                    <div><p>Review affected conversations before removing <strong>{provider.name}</strong>. Default roles must be reassigned first, and queued or running work must finish.</p><button aria-label={`Remove ${provider.name}`} className="danger-button" disabled={providerMutation !== null} onClick={() => void deleteProvider(provider)} type="button">{providerMutation === `delete:${provider.id}` ? 'Checking removal…' : 'Review removal'}</button></div>
                  </details>
                </article>
                )
              })}
              </section>}
              {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'connections' && <>
              <form aria-labelledby="managed-https-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} https-settings`} onSubmit={configureHttps}>
                  <WorkspaceSurfaceHeader description="Private CA · automatic leaf renewal" meta="Browser trust" title="Managed HTTPS" titleId="managed-https-title" />
                  {httpsLoading && <p className="muted" role="status">Loading HTTPS status…</p>}
                  {httpsError && <p className="error" role="alert">{httpsError}</p>}
                  {httpsNotice && <p className="workspace-success" role="status">{httpsNotice}</p>}
                  {!httpsLoading && httpsError && !httpsAutomation && <button onClick={() => void loadHttpsAutomation()} type="button">Retry HTTPS status</button>}
                  {!httpsLoading && httpsAutomation && <>
                    <div className="https-status-line">
                      <strong>{httpsAutomation.state === 'ready' ? 'HTTPS ready' : httpsAutomation.state === 'provisioning' ? 'Certificate provisioning' : httpsAutomation.supported ? 'HTTPS disabled' : 'Unavailable in this deployment'}</strong>
                      <span className={`status-chip ${httpsAutomation.state === 'ready' ? 'reachable' : httpsAutomation.state === 'provisioning' ? 'checking' : 'unavailable'}`}>{httpsAutomation.state}</span>
                    </div>
                    <p>Set one DNS hostname to create an 825-day server certificate. cert-manager renews it with a new leaf key when 95 days remain; the stable Harness private CA keeps that renewal transparent to trusted clients.</p>
                    {httpsAutomation.externalAddress && <p className="muted">Point the hostname’s DNS record to the ingress address <strong>{httpsAutomation.externalAddress}</strong>.</p>}
                    <label htmlFor="settings-https-hostname">Hostname</label>
                    <input autoCapitalize="none" autoComplete="off" disabled={!httpsAutomation.supported || httpsSaving} id="settings-https-hostname" maxLength={253} placeholder="harness.example.internal" spellCheck={false} type="text" value={httpsHostname} onChange={(event) => { invalidateHttpsRead(); setHttpsHostname(event.target.value); setHttpsNotice(null) }} />
                    {httpsAutomation.configured && <dl className="https-certificate-details">
                      <div><dt>HTTPS address</dt><dd>{httpsAutomation.httpsUrl}</dd></div>
                      <div><dt>Certificate expires</dt><dd>{httpsAutomation.notAfter ? new Date(httpsAutomation.notAfter).toLocaleString() : 'Issuing…'}</dd></div>
                      <div><dt>Automatic renewal</dt><dd>{httpsAutomation.renewAt ? new Date(httpsAutomation.renewAt).toLocaleString() : `At ${httpsAutomation.certificateRenewBeforeDays} days remaining`}</dd></div>
                      <div><dt>CA trust expires</dt><dd>{httpsAutomation.caNotAfter ? new Date(httpsAutomation.caNotAfter).toLocaleString() : 'Issuing…'}</dd></div>
                    </dl>}
                    {httpsAutomation.message && httpsAutomation.state !== 'ready' && <p className="muted">{httpsAutomation.message}</p>}
                    <p className="muted">Browsers must trust the Harness CA before this HTTPS origin—and closed-browser Web Push—will be trusted. Install the downloaded CA as a trusted root; bypassing a browser warning is not equivalent.</p>
                    <div className="form-actions">
                      <button disabled={!httpsAutomation.supported || httpsSaving || httpsHostname.trim().length === 0} type="submit">{httpsSaving ? 'Saving…' : httpsAutomation.configured ? 'Update hostname' : 'Enable HTTPS'}</button>
                      <button disabled={httpsLoading || httpsSaving} onClick={() => void loadHttpsAutomation()} type="button">Refresh status</button>
                      {httpsAutomation.caCertificateAvailable && <a className="button-link" download href="/api/https/ca-certificate">Download Harness CA</a>}
                      {httpsAutomation.configured && <button className="danger-button" disabled={httpsSaving} onClick={() => void disableHttps()} type="button">Disable HTTPS</button>}
                    </div>
                  </>}
              </form>
              <section aria-labelledby="desktop-notifications-title" className={`${workspaceClasses.surface} desktop-notification-settings`}>
                  <WorkspaceSurfaceHeader description="No provider call is made by reminders." meta="Attention" title="Desktop notifications" titleId="desktop-notifications-title" />
                  <div>
                    <strong>{pushState === 'enabled' ? 'Enabled in this browser' : 'Optional browser notifications'}</strong>
                    <p>Harness always shows in-app attention badges and toasts. Web Push can also notify you when this page is closed; unanswered questions receive one reminder after 15 minutes.</p>
                    {pushState === 'unavailable' && <p className="muted">Closed-browser notifications require the configured HTTPS Harness address and a browser with Web Push support.</p>}
                    {pushState === 'denied' && <p className="error">Notifications are blocked in this browser’s site permissions.</p>}
                    {pushStatus && <p className={pushState === 'error' ? 'error' : 'workspace-success'} role="status">{pushStatus}</p>}
                  </div>
                  <fieldset disabled={pushBusy || pushState === 'unavailable' || pushState === 'denied'}>
                    <legend>Notify me when</legend>
                    <label><input checked={pushPreferences.notifyNeedsInput} onChange={(event) => void saveDesktopNotificationPreferences({ ...pushPreferences, notifyNeedsInput: event.target.checked })} type="checkbox" /> An agent needs input, including the one-time reminder</label>
                    <label><input checked={pushPreferences.notifyTurnCompleted} onChange={(event) => void saveDesktopNotificationPreferences({ ...pushPreferences, notifyTurnCompleted: event.target.checked })} type="checkbox" /> A turn completes</label>
                    <label><input checked={pushPreferences.notifyTurnFailed} onChange={(event) => void saveDesktopNotificationPreferences({ ...pushPreferences, notifyTurnFailed: event.target.checked })} type="checkbox" /> A turn fails or is cancelled</label>
                  </fieldset>
                  {pushState === 'enabled'
                    ? <button disabled={pushBusy} onClick={() => void disableDesktopNotifications()} type="button">{pushBusy ? 'Saving…' : 'Disable desktop notifications'}</button>
                    : <button className="primary-button" disabled={pushBusy || pushState === 'checking' || pushState === 'unavailable' || pushState === 'denied'} onClick={() => void enableDesktopNotifications()} type="button">{pushBusy ? 'Enabling…' : 'Enable desktop notifications'}</button>}
              </section>
              </>}
              {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'channels' && channelSettings.detail}
              {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'web-search' && <WebSearchSettings />}
              {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'runtime' && <form aria-labelledby="completion-headroom-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} settings-form`} noValidate onSubmit={saveRuntimeSettings}>
                <WorkspaceSurfaceHeader description="Reserved in the context window for each new assistant response." meta="Generation capacity" title="Context headroom" titleId="completion-headroom-title" />
              {goalLedgerDeployment && <section className="goal-ledger-deployment" aria-labelledby="goal-ledger-deployment-title">
                <div>
                  <strong id="goal-ledger-deployment-title">Goal ledger</strong>
                  <span className={`status-chip ${goalLedgerDeployment.providerEligible ? 'reachable' : 'unavailable'}`}>{goalLedgerDeployment.mode === 'activeCanary' ? 'active canary' : goalLedgerDeployment.mode}</span>
                </div>
                <p>{goalLedgerDeployment.mode === 'disabled'
                  ? 'Observer calls and prompt projection are disabled.'
                  : goalLedgerDeployment.mode === 'shadow'
                    ? 'The observer records goals without adding new goal guidance. Observation still runs at the normal conversation boundaries.'
                    : goalLedgerDeployment.mode === 'activeCanary'
                      ? `Shadow for ordinary conversations; active for ${goalLedgerDeployment.canaryConversationCount} selected conversation${goalLedgerDeployment.canaryConversationCount === 1 ? '' : 's'} and ${goalLedgerDeployment.canaryOwnerCount} selected owner${goalLedgerDeployment.canaryOwnerCount === 1 ? '' : 's'}.`
                      : 'The observer tracks goals and supplies current goal guidance to new model calls. Observation failures remain visible and preserve accepted goals.'}</p>
                <small>{goalLedgerDeployment.providerConfigured
                  ? `${goalLedgerDeployment.providerName} · ${goalLedgerDeployment.providerModel}${goalLedgerDeployment.providerEligible ? ' · eligible' : ' · not eligible for goal observation'}`
                  : 'No explicit observer provider is configured. Select one from the Providers registry.'}</small>
              </section>}
              {settingsLoading && <p className="muted" role="status">Loading settings…</p>}
              {settingsError && <p className="error" role="alert">{settingsError}</p>}
              {!settingsLoading && runtimeSettings && <>
                <label htmlFor="settings-reserve-percentage">Headroom percentage</label>
                <div className="settings-input-suffix"><input disabled={!providerStatus?.contextMaximum} id="settings-reserve-percentage" min="0.01" max="99.99" step="0.01" type="number" value={settingsPercentage} onChange={(event) => updateSettingsPercentage(event.target.value)} /><span>%</span></div>
                {!providerStatus?.contextMaximum && <small>Percentage editing requires a live context maximum. Exact tokens remain editable.</small>}
                <label htmlFor="settings-reserve-tokens">Exact token headroom</label>
                <input aria-describedby={settingsTokenError ? 'settings-reserve-tokens-error' : undefined} aria-invalid={Boolean(settingsTokenError)} id="settings-reserve-tokens" min="1" max="131072" step="1" type="number" value={settingsTokens} onChange={(event) => { setSettingsTokens(event.target.value); setSettingsError(null); setSettingsStatus(null); const percentage = reservePercentage(Number(event.target.value), providerStatus?.contextMaximum ?? null); setSettingsPercentage(percentage === null ? '' : percentage.toFixed(2).replace(/\.?0+$/, '')) }} />
                {settingsTokenError && <small className="field-error" id="settings-reserve-tokens-error">{settingsTokenError}</small>}
                <p className="settings-conversion"><strong>{Number(settingsTokens || 0).toLocaleString()} tokens</strong>{providerStatus?.contextMaximum ? ` of ${providerStatus.contextMaximum.toLocaleString()} (${reservePercentage(Number(settingsTokens), providerStatus.contextMaximum)?.toFixed(2)}%)` : ' · live percentage unavailable'}</p>
                <fieldset className="settings-timeouts">
                  <legend>Conversation summary slots</legend>
                  <label><input checked={settingsCompactionEnableThinking} disabled={settingsSaving} onChange={(event) => { setSettingsCompactionEnableThinking(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Request thinking for summarization and compaction</label>
                  <small>Also applies to goal-progress summaries. Used when the selected provider supports thinking; it can increase latency and consume response capacity.</small>
                  <label htmlFor="settings-archive-summary-characters">Archive summary target</label>
                  <div className="settings-input-suffix"><input aria-describedby={settingsArchiveError ? 'settings-archive-summary-characters-error' : undefined} aria-invalid={Boolean(settingsArchiveError)} id="settings-archive-summary-characters" min="512" max="32768" step="1" type="number" value={settingsArchiveSummaryCharacters} onChange={(event) => { setSettingsArchiveSummaryCharacters(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>chars</span></div>
                  {settingsArchiveError && <small className="field-error" id="settings-archive-summary-characters-error">{settingsArchiveError}</small>}
                  <small>Older summaries roll into this bounded slot. Default: 4,096 characters.</small>
                  <label htmlFor="settings-recent-summary-characters">Recent summary target</label>
                  <div className="settings-input-suffix"><input aria-describedby={settingsRecentError ? 'settings-recent-summary-characters-error' : undefined} aria-invalid={Boolean(settingsRecentError)} id="settings-recent-summary-characters" min="512" max="32768" step="1" type="number" value={settingsRecentSummaryCharacters} onChange={(event) => { setSettingsRecentSummaryCharacters(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>chars</span></div>
                  {settingsRecentError && <small className="field-error" id="settings-recent-summary-characters-error">{settingsRecentError}</small>}
                  <small>Newly compacted verbatim context enters this slot. Default: 8,192 characters. Each target permits up to 15% model spill before trimming.</small>
                </fieldset>
                <fieldset className="settings-timeouts">
                  <legend>Native exec runtime limits</legend>
                  <label htmlFor="settings-foreground-exec-seconds">Foreground command limit</label>
                  <div className="settings-input-suffix"><input aria-describedby={settingsForegroundError ? 'settings-foreground-exec-seconds-error' : undefined} aria-invalid={Boolean(settingsForegroundError)} id="settings-foreground-exec-seconds" min="1" max="86400" step="1" type="number" value={settingsForegroundExecSeconds} onChange={(event) => { setSettingsForegroundExecSeconds(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>sec</span></div>
                  {settingsForegroundError && <small className="field-error" id="settings-foreground-exec-seconds-error">{settingsForegroundError}</small>}
                  <small>Applies to an exec call that waits for completion. Default: 900 seconds (15 minutes).</small>
                  <label htmlFor="settings-background-exec-seconds">Background job limit</label>
                  <div className="settings-input-suffix"><input aria-describedby={settingsBackgroundError ? 'settings-background-exec-seconds-error' : undefined} aria-invalid={Boolean(settingsBackgroundError)} id="settings-background-exec-seconds" min="1" max="604800" step="1" type="number" value={settingsBackgroundExecSeconds} onChange={(event) => { setSettingsBackgroundExecSeconds(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>sec</span></div>
                  {settingsBackgroundError && <small className="field-error" id="settings-background-exec-seconds-error">{settingsBackgroundError}</small>}
                  <small>Applies when exec queues a durable background job. Default: 3,600 seconds (1 hour).</small>
                  <label htmlFor="settings-interactive-session-limit">Concurrent interactive terminals</label>
                  <input aria-describedby={settingsInteractiveError ? 'settings-interactive-session-limit-error' : undefined} aria-invalid={Boolean(settingsInteractiveError)} id="settings-interactive-session-limit" min="1" max="8" step="1" type="number" value={settingsInteractiveSessionLimit} onChange={(event) => { setSettingsInteractiveSessionLimit(event.target.value); setSettingsError(null); setSettingsStatus(null) }} />
                  {settingsInteractiveError && <small className="field-error" id="settings-interactive-session-limit-error">{settingsInteractiveError}</small>}
                  <small>Maximum active interactive terminals in one run. Default: 3. Lower values affect new starts without stopping existing terminals.</small>
                </fieldset>
                <fieldset className="settings-timeouts">
                  <legend>Goal ledger</legend>
                  <label htmlFor="settings-goal-ledger-mode">Goal-ledger mode</label>
                  <select id="settings-goal-ledger-mode" disabled={settingsSaving} value={settingsGoalLedgerMode} onChange={(event) => { setSettingsGoalLedgerMode(event.target.value as GoalLedgerDeploymentStatus['mode']); setSettingsError(null); setSettingsStatus(null) }}>
                    <option value="disabled">Disabled</option>
                    <option value="shadow">Shadow: observe without new guidance</option>
                    <option value="active">Active: observe and guide</option>
                    {runtimeSettings.goalLedgerMode === 'activeCanary' && <option value="activeCanary">Active for configured canaries</option>}
                  </select>
                  <small>Applies across this Harness installation after saving. Disabling or returning to Shadow stops new guidance; it does not erase guidance already present in conversation history.</small>
                  <label><input checked={settingsGoalLedgerEnableThinking} disabled={settingsSaving} onChange={(event) => { setSettingsGoalLedgerEnableThinking(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Request thinking for goal-ledger analysis</label>
                  <small>Used when the goal provider supports thinking. It can increase latency and consume response capacity.</small>
                  <label htmlFor="settings-goal-ledger-max-tokens">Goal ledger token target</label>
                  <div className="settings-input-suffix"><input aria-describedby={settingsGoalLedgerError ? 'settings-goal-ledger-max-tokens-help settings-goal-ledger-max-tokens-error' : 'settings-goal-ledger-max-tokens-help'} aria-invalid={Boolean(settingsGoalLedgerError)} id="settings-goal-ledger-max-tokens" min="1" max="131072" step="1" type="number" value={settingsGoalLedgerMaxTokens} onChange={(event) => { setSettingsGoalLedgerMaxTokens(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>tokens</span></div>
                  <small id="settings-goal-ledger-max-tokens-help">Target for the rendered ledger, with 25% spillover. Supported main providers count the actual guidance carrier; native providers without exact counting use the same numeric bound as explicitly labeled UTF-8 safety bytes. Corrections preserve evidence if they fail. Delivery and retained context have separate limits.</small>
                  {settingsGoalLedgerError && <small className="field-error" id="settings-goal-ledger-max-tokens-error">{settingsGoalLedgerError}</small>}
                </fieldset>
                <fieldset className="settings-timeouts">
                  <legend>Background prompt-prefix reuse</legend>
                  <p className="muted">Main conversation requests always request prefix reuse. On a llama.cpp server with at least two advertised slots, Harness pins main conversations to slot 0 and background generation to slot 1. These controls affect reuse within the background lane; disabling one does not reserve or protect a server slot. Providers with engine-wide automatic prefix caching, such as vLLM and TensorFold, may not support a per-request opt-out.</p>
                  <label><input checked={settingsCompactionPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsCompactionPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse summarization and compaction prefixes</label>
                  <small>Includes conversation, tool-pair, and goal-progress summaries.</small>
                  <label><input checked={settingsGoalLedgerPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsGoalLedgerPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse goal-ledger prefixes</label>
                  <small>Enabled by default; llama.cpp background work remains on its dedicated lane.</small>
                  <label><input checked={settingsMemoryPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsMemoryPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse Memory Wiki prefixes</label>
                  <small>Includes curation, durable-memory extraction, and wiki maintenance.</small>
                  <label><input checked={settingsSkillLearningPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsSkillLearningPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse skill-learning prefixes</label>
                  <small>Enabled by default for repeated skill-learning work.</small>
                </fieldset>
                <SkillModeSettings onContextChange={acknowledgeContextControlChange} />
                {settingsStatus && <p className="workspace-success" role="status">{settingsStatus}</p>}
                <button disabled={settingsSaving} type="submit">{settingsSaving ? 'Saving…' : 'Save runtime settings'}</button>
              </>}
              </form>}
              {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'storage' && <section aria-labelledby="storage-governance-title" className={`${workspaceClasses.surface} storage-governance`}>
                  <WorkspaceSurfaceHeader description="Bounded cleanup without age-only memory loss." meta="Durability" title="Storage governance" titleId="storage-governance-title" />
                  {storageLoading && <p className="muted" role="status">Inspecting durable storage…</p>}
                  {storageError && <p className="error" role="alert">{storageError}</p>}
                  {!storageLoading && storageStatus && <>
                    <p>Age-based housekeeping does not retire anything newer than <strong>{storageStatus.minimumAgeDays} days</strong>. Canonical conversations and attached files are never deleted automatically. Cleanup of an already-retired managed copy can retry sooner.</p>
                    <dl className="storage-metrics">
                      <div><dt>Database (all owners)</dt><dd>{compactByteCount(storageStatus.databaseBytes)}</dd></div>
                      <div><dt>Transcript</dt><dd>{storageStatus.messageCount.toLocaleString()} messages · {compactByteCount(storageStatus.messageBytes)}</dd></div>
                      <div><dt>Attached files</dt><dd>{storageStatus.attachedFileCount.toLocaleString()} · {compactByteCount(storageStatus.attachedFileBytes)}</dd></div>
                      <div><dt>Staged uploads</dt><dd>{storageStatus.stagedFileCount.toLocaleString()} · {compactByteCount(storageStatus.stagedFileBytes)}</dd></div>
                      {storageStatus.pendingManagedCopyRetirements !== undefined && storageStatus.blockedManagedCopyRetirements !== undefined &&
                        <div><dt>Retired managed copies</dt><dd>{storageStatus.pendingManagedCopyRetirements.toLocaleString()} pending cleanup · {storageStatus.blockedManagedCopyRetirements.toLocaleString()} blocked; canonical retirement is already committed</dd></div>}
                      <div><dt>Memory wiki</dt><dd>{storageStatus.wikiPageCount.toLocaleString()} pages · {compactByteCount(storageStatus.wikiBytes)}</dd></div>
                      <div><dt>Semantic index</dt><dd>{storageStatus.semanticIndexCount.toLocaleString()} hot ({compactByteCount(storageStatus.semanticIndexBytes)}) · {storageStatus.retiredSemanticIndexCount.toLocaleString()} retired</dd></div>
                      <div><dt>Dream backlog</dt><dd>{storageStatus.dreamBacklog.toLocaleString()} messages</dd></div>
                      <div><dt>Channel ingress cache</dt><dd>{storageStatus.channelPayloadCount.toLocaleString()} payloads · {compactByteCount(storageStatus.channelPayloadBytes)}</dd></div>
                    </dl>
                    <p className="storage-policy-note"><strong>Currently eligible:</strong> {storageStatus.eligibleSemanticIndexCount.toLocaleString()} fully dreamed and consolidated semantic indexes; {storageStatus.eligibleStagedFileCount.toLocaleString()} abandoned staged files ({compactByteCount(storageStatus.eligibleStagedFileBytes)}); {storageStatus.eligibleChannelPayloadCount.toLocaleString()} duplicate channel payloads. Eligibility requires both age and lifecycle proof.</p>
                  </>}
              </section>}
            </WorkspaceBody>
          </WorkspaceContent>
            </WorkspaceFrame>}
          </ChannelSettings>
        ),
        help: () => <HelpView />,
        agents: () => (
          <WorkspaceFrame
          labelledBy="agents-title"
          view="agents"
          rail={(
          <WorkspaceRail label="Agent directory">
            <WorkspaceHeader
              actions={<span className="count-badge" aria-label={`${agents.length} ${agents.length === 1 ? 'agent' : 'agents'}`}>{agents.length}</span>}
              eyebrow="Workspace"
              title="Agents"
              titleId="agents-title"
            />
            <button
              aria-controls="agent-create-panel"
              aria-expanded={createAgentOpen}
              className="rail-action"
              id="agent-create-toggle"
              onClick={() => {
                const opening = !createAgentOpen
                setCreateAgentOpen(opening)
                window.requestAnimationFrame(() => document.getElementById(opening ? 'new-agent-name' : 'agent-create-toggle')?.focus())
              }}
              type="button"
            >
              <span className="rail-action-icon" aria-hidden="true">+</span>
              <span><strong>Create agent</strong><small>Define a new assistant</small></span>
              <span className="row-arrow" aria-hidden="true">{createAgentOpen ? '−' : '›'}</span>
            </button>
            <div className="rail-form" hidden={!createAgentOpen} id="agent-create-panel">
              <WorkspaceSurfaceHeader
                actions={<button className="icon-button" aria-label="Close new agent form" onClick={() => {
                  setCreateAgentOpen(false)
                  window.requestAnimationFrame(() => document.getElementById('agent-create-toggle')?.focus())
                }} type="button">×</button>}
                description="Start with a name; instructions are optional."
                title="New agent"
              />
              <form aria-label="Create agent" className={workspaceClasses.form} onSubmit={createAgent}>
                <label htmlFor="new-agent-name">Name <span className="agent-required">required</span></label>
                <input autoComplete="off" id="new-agent-name" maxLength={100} required value={agentName} onChange={(e) => setAgentName(e.target.value)} />
                <label htmlFor="new-agent-prompt">System prompt <span className="agent-field-hint">optional</span></label>
                <textarea id="new-agent-prompt" aria-invalid={systemPromptTooLarge} aria-describedby="new-agent-prompt-size" rows={4} value={systemPrompt} onChange={(e) => setSystemPrompt(e.target.value)} />
                <div className={workspaceClasses.toolbar}>
                  <small id="new-agent-prompt-size">{systemPromptBytes.toLocaleString()} / {AGENT_SYSTEM_PROMPT_MAX_BYTES.toLocaleString()} UTF-8 bytes (32 KiB){systemPromptTooLarge ? ' — shorten the prompt to save.' : ''}</small>
                  <button disabled={creatingAgent || deletingAgentId !== null || systemPromptTooLarge} type="submit">
                    {creatingAgent ? 'Creating…' : 'Create agent'}
                  </button>
                </div>
              </form>
            </div>
            <div className={workspaceClasses.list} aria-busy={loadingAgents}>
              {loadingAgents && <p className="muted" role="status">Loading agents…</p>}
              {!loadingAgents && agents.length === 0 && <p className="agent-list-empty">No agents yet. Use the create form above to add your first.</p>}
              {agents.map((agent) => (
                <button
                  aria-current={agent.id === selectedAgentId ? 'true' : undefined}
                  className={workspaceClasses.row}
                  key={agent.id}
                  onClick={() => selectAgent(agent.id)}
                  type="button"
                >
                  <span className="agent-avatar" aria-hidden="true">{agent.name.trim().charAt(0).toUpperCase() || 'A'}</span>
                  <span className="agent-list-copy"><strong>{agent.name}</strong><small>{agentPromptPreview(agent.systemPrompt)}</small></span>
                  <span className="row-arrow" aria-hidden="true">›</span>
                </button>
              ))}
            </div>
          </WorkspaceRail>
          )}
        >
          <WorkspaceContent label="Agent editor">
            {selectedAgent ? (
              <>
                <form aria-labelledby="agent-editor-title" className="content-form" onSubmit={updateAgent}>
                  <WorkspaceHeader
                    titleId="agent-editor-title"
                    title={selectedAgent.name}
                    eyebrow="Agent configuration"
                    actions={<>
                      <span className={selectedAgentDirty ? 'agent-dirty' : 'agent-saved'} aria-live="polite">
                        {savingAgentId === selectedAgent.id ? 'Saving…' : agentEditStatus ?? (selectedAgentDirty ? 'Unsaved changes' : 'Up to date')}
                      </span>
                      <button disabled={selectedAgentMutating || !selectedAgentDirty || editSystemPromptTooLarge} type="submit">
                        {savingAgentId === selectedAgent.id ? 'Saving…' : 'Save changes'}
                      </button>
                    </>}
                  />
                  <WorkspaceBody className="agent-editor-body">
                    <section className={`${workspaceClasses.surface} agent-identity-surface`} aria-labelledby="agent-identity-title">
                      <WorkspaceSurfaceHeader description="The display name used throughout Harness." title="Identity" titleId="agent-identity-title" />
                      <label htmlFor="edit-agent-name">Agent name <span className="agent-required">required</span></label>
                      <input autoComplete="off" id="edit-agent-name" maxLength={100} required value={editAgentName} onChange={(e) => { setEditAgentName(e.target.value); setAgentEditStatus(null) }} />
                    </section>
                    <section className={`${workspaceClasses.surface} agent-prompt-surface`} aria-labelledby="agent-prompt-title">
                      <WorkspaceSurfaceHeader description="Core instructions applied to every conversation with this agent." meta={`${editSystemPromptBytes.toLocaleString()} / ${AGENT_SYSTEM_PROMPT_MAX_BYTES.toLocaleString()} UTF-8 bytes (32 KiB)`} title="System prompt" titleId="agent-prompt-title" />
                      <label className="agent-visually-hidden" htmlFor="edit-agent-prompt">System prompt instructions</label>
                      <textarea id="edit-agent-prompt" aria-invalid={editSystemPromptTooLarge} aria-describedby={editSystemPromptTooLarge ? 'edit-agent-prompt-error' : undefined} placeholder="Describe the agent’s role, priorities, tone, and boundaries…" value={editSystemPrompt} onChange={(e) => { setEditSystemPrompt(e.target.value); setAgentEditStatus(null) }} />
                      {editSystemPromptTooLarge && <small id="edit-agent-prompt-error" role="alert">System prompt exceeds 32 KiB of UTF-8 text; shorten it to save.</small>}
                    </section>
                  </WorkspaceBody>
                </form>
                <details className="agent-danger-zone">
                  <summary><span><strong>Danger zone</strong><small>Permanent agent removal</small></span><span aria-hidden="true">›</span></summary>
                  <div>
                    <div><strong>Delete this agent</strong><p>Deletes this agent and its conversations and history. Shared skills remain in the Skill Library; delete a skill there to withdraw it from every agent. You will be asked to confirm before anything is removed.</p></div>
                    <button className="danger-button" disabled={selectedAgentMutating} onClick={deleteAgent} type="button">
                      {deletingAgentId === selectedAgent.id ? 'Deleting…' : `Delete ${selectedAgent.name}`}
                    </button>
                  </div>
                </details>
              </>
            ) : (
              <WorkspaceEmptyState
                description={loadingAgents ? 'The editor will be ready shortly.' : 'Select an agent or create a new one.'}
                title={loadingAgents ? 'Loading agents…' : 'No agent selected'}
              />
            )}
          </WorkspaceContent>
        </WorkspaceFrame>
        ),
        chat: () => (
          <WorkspaceFrame
        labelledBy="conversations-title"
        view="chat"
        rail={(
        <WorkspaceRail labelledBy="conversations-title">
          <WorkspaceHeader
            actions={<span className="count-badge" aria-label={`${conversations.length} ${conversations.length === 1 ? 'conversation' : 'conversations'}`}>{conversations.length}</span>}
            title="Conversations"
            titleId="conversations-title"
          />
          {pendingQuestions.length > 0 && <>
            <p className="context-label">Needs input</p>
            <div aria-label="Conversations needing input" className={workspaceClasses.list}>
              {pendingQuestions.map((question) => (
                <button
                  aria-current={question.conversationId === selectedConversationId
                    ? 'true' : undefined}
                  className={`${workspaceClasses.row} conversation-needs-input`}
                  key={question.executionId}
                  onClick={() => openChannelConversation(
                    question.agentId, question.conversationId)}
                  type="button"
                >
                  <span className="agent-list-copy">
                    <strong>{question.conversationTitle}</strong>
                    <small>{question.agentName}</small>
                  </span>
                  <span className="needs-input-label">Needs input</span>
                </button>
              ))}
            </div>
          </>}
          {!selectedAgent && (
            <WorkspaceEmptyState description="Create an agent before starting a conversation." headingLevel="h3" title="No agent available">
              <button onClick={() => selectView('agents')} type="button">Go to Agents</button>
            </WorkspaceEmptyState>
          )}
          {selectedAgent && (
            <>
              <p className="context-label">For {selectedAgent.name}</p>
              <div className={workspaceClasses.list}>
                {loadingConversations && <p className="muted" role="status">Loading conversations…</p>}
                {!loadingConversations && conversations.length === 0 && <p className="muted">No conversations yet.</p>}
                {conversations.map((conversation) => (
                  <button
                    aria-current={conversation.id === selectedConversationId ? 'true' : undefined}
                    className={`${workspaceClasses.row}${pendingQuestions.some((question) =>
                      question.conversationId === conversation.id) ? ' conversation-needs-input' : ''}`}
                    key={conversation.id}
                    onClick={() => selectConversation(conversation.id)}
                    type="button"
                  >
                    <strong>{conversation.title}</strong>
                    {pendingQuestions.some((question) => question.conversationId === conversation.id) &&
                      <span className="needs-input-label">Needs input</span>}
                  </button>
                ))}
              </div>
              {selectedConversation && (
                <details className="conversation-controls">
                  <summary>Manage selected</summary>
                  <form className="edit-form" onSubmit={updateConversation}>
                    <label>Title<input maxLength={200} required value={editConversationTitle} onChange={(e) => setEditConversationTitle(e.target.value)} /></label>
                    <div className="form-actions">
                      <button disabled={selectedConversationMutating || selectedAgentMutating} type="submit">
                        {savingConversationId === selectedConversation.id ? 'Saving…' : 'Save title'}
                      </button>
                      {conversationEditStatus && <span role="status">{conversationEditStatus}</span>}
                    </div>
                    <button
                      aria-label={conversationDeletionAriaLabel}
                      className="danger-button"
                      disabled={!conversationDeletionAllowed}
                      onClick={confirmConversationDeletion}
                      type="button"
                    >
                      {deletingConversationId === selectedConversation.id
                        ? 'Deleting…'
                        : conversationDeletionArmed ? 'Confirm' : 'Delete conversation'}
                    </button>
                  </form>
                </details>
              )}
              <details className="conversation-controls">
                <summary>New conversation</summary>
                <form className="create-form" onSubmit={createConversation}>
                  <label>
                    Agent
                    <select disabled={creatingConversation} required value={newConversationAgentId} onChange={(event) => setNewConversationAgentId(event.target.value)}>
                      {agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
                    </select>
                  </label>
                  <label>Title<input disabled={creatingConversation} maxLength={200} required value={conversationTitle} onChange={(e) => setConversationTitle(e.target.value)} /></label>
                  <button disabled={creatingConversation || newConversationAgentMutating} type="submit">
                    {creatingConversation ? 'Creating…' : 'Create conversation'}
                  </button>
                </form>
              </details>
            </>
          )}
        </WorkspaceRail>
        )}
      >
        <WorkspaceContent labelledBy="messages-title">
          <WorkspaceHeader
            eyebrow="Messages"
            title={<span className="conversation-title-with-timer">
              <span>{selectedConversation?.title ?? 'No conversation selected'}</span>
              {selectedConversation && timerRun?.conversationId === selectedConversation.id
                && <TurnTimer key={timerRun.id} run={timerRun} />}
            </span>}
            titleId="messages-title"
            actions={selectedConversation ? (<>
              <label className="conversation-selection-field" htmlFor="conversation-provider">
                <span>Provider</span>
                <select
                  aria-describedby={conversationProviderError ? 'conversation-provider-error' : undefined}
                  aria-label={`Provider: ${selectedConversation.providerName}`}
                  disabled={conversationSelectionLocked || enabledProviders.length === 0}
                  id="conversation-provider"
                  onChange={(event) => void switchConversationProvider(event.target.value)}
                  value={selectedConversation.providerId}
                >
                  {!enabledProviders.some((provider) => provider.id === selectedConversation.providerId) && <option value={selectedConversation.providerId}>{selectedConversation.providerName} (disabled)</option>}
                  {enabledProviders.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}
                </select>
              </label>
              <label className="conversation-selection-field" htmlFor="conversation-model">
                <span>Model</span>
                <select
                  aria-describedby={conversationProviderError ? 'conversation-provider-error' : undefined}
                  aria-label={`Model: ${selectedConversation.selectedModel}`}
                  disabled={conversationSelectionLocked
                    || conversationModelCatalogLoading
                    || conversationModelCatalog?.availability !== 'available'
                    || conversationModelCatalog.models.length === 0}
                  id="conversation-model"
                  onChange={(event) => switchConversationModel(event.target.value)}
                  value={selectedConversation.selectedModel}
                >
                  {!selectedConversationModel && (
                    <option value={selectedConversation.selectedModel}>
                      {selectedConversation.selectedModel}{conversationModelCatalogLoading ? ' (loading…)' : ' (unavailable)'}
                    </option>
                  )}
                  {conversationModelCatalog?.availability === 'available'
                    && conversationModelCatalog.models.map((model) => (
                      <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>
                    ))}
                </select>
              </label>
              <label className="conversation-selection-field" htmlFor="conversation-thinking">
                <span>Thinking</span>
                <select
                  aria-describedby={conversationProviderError ? 'conversation-provider-error' : undefined}
                  aria-label={`Thinking: ${selectedConversation.reasoningEffort ?? 'provider default'}`}
                  disabled={conversationSelectionLocked
                    || conversationModelCatalogLoading
                    || !selectedConversationModel
                    || selectedReasoningEfforts === null
                    || selectedReasoningEfforts.length === 0}
                  id="conversation-thinking"
                  onChange={(event) => switchConversationReasoning(event.target.value)}
                  value={selectedConversation.reasoningEffort ?? ''}
                >
                  {selectedReasoningEfforts === null
                    ? <option value="">Effort selection unavailable</option>
                    : <option value="">Provider default</option>}
                  {selectedConversation.reasoningEffort !== null
                    && !selectedReasoningEfforts?.includes(selectedConversation.reasoningEffort)
                    && <option value={selectedConversation.reasoningEffort}>{selectedConversation.reasoningEffort} (unavailable)</option>}
                  {selectedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}
                </select>
              </label>
              {activeRun && <button className="run-button" disabled={cancellingRunId === activeRun.id} onClick={cancelRun} type="button">
                {cancellingRunId === activeRun.id ? 'Cancelling…' : 'Cancel run'}
              </button>}
            </>) : undefined}
          />
          {conversationProviderError && <p className="provider-switch-error" id="conversation-provider-error" role="alert">{conversationProviderError}</p>}
          {selectedConversation && !conversationProviderError && conversationModelCatalogLoading && <p className="provider-switch-note" role="status">Loading model catalog…</p>}
          {selectedConversation && !conversationProviderError && conversationModelCatalog?.availability === 'available' && !selectedConversationModel && <p className="provider-switch-note" role="status">The saved model is not in the current provider catalog.</p>}
          {selectedConversation && (activeRun || queuedTurns.length > 0) && <p className="provider-switch-note">Conversation selection is locked while queued or running work exists.</p>}
          {selectedConversation && goalLedger && <details className={`goal-ledger-inspector ${goalLedger.status}`}>
            <summary>
              <span><strong>Goal ledger</strong><small>{goalLedger.ledger?.focus ?? 'No successful ledger yet'}</small></span>
              <span>{goalLedgerStatusLabel(goalLedger)}</span>
            </summary>
            <div className="goal-ledger-inspector-body">
              <div className="goal-ledger-meta">
                <span>{goalLedger.isolated ? 'Occurrence-local' : 'Conversation ledger'}</span>
                {goalLedger.revision !== null && <span>Saved revision {goalLedger.revision}</span>}
                {goalLedger.processedThroughCreatedAt && <span>Source message through {new Date(goalLedger.processedThroughCreatedAt).toLocaleString()}</span>}
                {goalLedger.providerName && <span>{goalLedger.providerName} · {goalLedger.providerModel}</span>}
              </div>
              {goalLedger.error && <p className="error" role="status">{goalLedger.error} {goalLedgerFailureConsequence(goalLedger)}</p>}
              {goalLedger.catchUpPending && !goalLedger.failureHeld && <p role="status">Accepted goal state is available while remaining evidence is processed at safe boundaries and during idle catch-up.</p>}
              {goalLedger.failureHeld && <p role="status">Pending evidence is preserved. A relevant provider, runtime, prompt, or schema change will release it for another observation.</p>}
              {goalLedger.status === 'succeeded' && goalLedger.revision !== goalLedger.attemptRevision && <p role="status">The saved observation needs refresh before it can guide a new response.</p>}
              {goalLedger.delivery && <p className="goal-ledger-meta" role="status">
                {goalDeliveryLabel(goalLedger.delivery)}{' '}
                Retained guidance: {goalLedger.delivery.retainedBytes.toLocaleString()} bytes.{' '}
                Routine allowance used: {goalLedger.delivery.routineUsed.toLocaleString()} {goalLedger.delivery.unit === 'tokens' ? 'measured marginal tokens' : 'UTF-8 safety bytes (not exact tokens)'}.
              </p>}
              {goalLedger.ledger && <GoalLedgerTree ledger={goalLedger.ledger} />}
              {goalLedger.ledger?.scopeId && <GoalHistory key={goalLedger.ledger.scopeId}
                conversationId={selectedConversation.id} scopeId={goalLedger.ledger.scopeId} runId={latestRun?.id} />}
            </div>
          </details>}
          {selectedConversation && conciseLatestRunStatus && (
            <p
              className={`run-status ${latestRun?.status ?? ''}`}
              role={latestRun?.status === 'failed' ? 'alert' : 'status'}
            >
              {conciseLatestRunStatus}
            </p>
          )}
          <div
            className="messages"
            onScroll={chatHistory.onScroll}
            onWheel={chatHistory.onWheel}
            onTouchMove={chatHistory.onTouchMove}
            ref={chatHistory.messagesRef}
          >
            <div ref={chatHistory.contentRef}>
              {selectedConversation && chatHistory.hasOlder && (
                <div className="history-loader">
                  <button type="button" disabled={chatHistory.loadingOlder} onClick={chatHistory.loadOlder}>
                    {chatHistory.loadingOlder ? 'Loading older history…' : 'Load older history'}
                  </button>
                  {chatHistory.olderError && <p role="alert">{chatHistory.olderError}</p>}
                  {compactionAttemptPage?.hasMore && compactionAttemptPage.beforeId && <small>
                    Older compaction-attempt metadata is outside the loaded window; this control loads successful context boundaries and preserves the raw transcript.
                  </small>}
                </div>
              )}
              {!selectedConversation && <p className="muted">Choose a conversation to view its messages.</p>}
              {selectedConversation && loadingMessages && <p className="muted" role="status">Loading messages…</p>}
              {selectedConversation && !loadingMessages && messages.length === 0
                && reasoningMessages.length === 0 && toolExecutions.length === 0
                && visibleToolCallStarts.length === 0
                && <p className="muted">No messages yet.</p>}
              {renderTranscript(
                chatHistory.rows,
                (message) => {
                  const usage = messageUsageLabel(message, runs)
                  const questionTool = questionByTerminalMessageId.get(message.id)
                  return questionTool ? (
                    <UserQuestionCard
                      contextLabel={usage}
                      interaction={questionTool.id === activeQuestionId
                        ? 'active'
                        : queuedQuestionIds.has(questionTool.id) ? 'queued' : 'closed'}
                      onAnswer={answerQuestion}
                      onDismiss={(executionId) => void dismissQuestion(executionId)}
                      timestamp={message.createdAt}
                      tool={questionTool}
                    />
                  ) : (
                      <article>
                        <div className="message-header">
                          <span className="message-label"><strong>{message.role}</strong>{usage && <span>{usage}</span>}</span>
                          <time dateTime={message.createdAt}>{new Date(message.createdAt).toLocaleString()}</time>
                        </div>
                        <MessageBody content={message.content} kind={message.role === 'assistant' ? 'assistant' : 'plain'} />
                        {(message.attachments?.length ?? 0) > 0 && (
                          <ul className="message-attachments" aria-label="Message files">
                            {message.attachments!.map((attachment) => (
                              <li key={attachment.id}>
                                <div className="attachment-item-main">
                                  <AttachmentInlineMedia attachment={attachment} />
                                  <span>
                                    <strong>{attachment.fileName}</strong>
                                    <small>{attachmentKindLabel(attachment.kind)} · {attachment.mediaType ?? 'type unknown'} · {compactByteCount(attachment.byteLength)} · {attachment.workspacePath}</small>
                                  </span>
                                </div>
                                <a
                                  aria-label={`Download ${attachment.fileName}`}
                                  download={attachment.fileName}
                                  href={`/api/attachments/${encodeURIComponent(attachment.id)}/content`}
                                >
                                  Download
                                </a>
                              </li>
                            ))}
                          </ul>
                        )}
                      </article>
                  )
                },
                (tools) => (
                  <ToolGroupBubble
                    activeQuestionId={activeQuestionId}
                    deferredQuestionIds={deferredQuestionIds}
                    onQuestionAnswer={answerQuestion}
                    presentedQuestionIds={presentedQuestionIds}
                    queuedQuestionIds={queuedQuestionIds}
                    tools={tools}
                  />
                ),
                (reasoning) => (
                  <article className="reasoning-bubble">
                    <details open={expandReasoningBlocks ? true : undefined}>
                      <summary>Reasoning</summary>
                      <MessageBody content={reasoning.content} kind="plain" />
                    </details>
                  </article>
                ),
                (run) => (
                  <article className="run-failure" role="alert">
                    {hasTerminalRunError(run) && <>
                    <div className="message-header">
                      <strong>{run.status === 'failed' ? 'Run failed' : 'Run cleanup issue'}</strong>
                      {run.completedAt && <time dateTime={run.completedAt}>{new Date(run.completedAt).toLocaleString()}</time>}
                    </div>
                    <p className="plain-message-body">{run.error ?? 'The run failed before it completed.'}</p>
                    </>}
                    {run.goalLedgerError && <>
                      <strong>Goal analysis unavailable</strong>
                      <p className="plain-message-body">{run.goalLedgerError}</p>
                      <p className="plain-message-body">Goal guidance was unavailable at this boundary; conversation work can continue.</p>
                    </>}
                  </article>
                ),
                (compaction) => (
                  <ConversationCompactionBubble compaction={compaction} boundary />
                ),
              )}
              {hasVisiblePartialReasoning && visiblePartialReasoning && (
                <article className="reasoning-bubble partial-reasoning" aria-label="Reasoning in progress">
                  <details open={expandReasoningBlocks ? true : undefined}>
                    <summary>Reasoning <span>thinking…</span></summary>
                    <MessageBody content={visiblePartialReasoning.content} kind="plain" />
                  </details>
                </article>
              )}
              {hasVisiblePartialAssistant && visiblePartialAssistant && (
                <article className="partial-assistant" aria-label="Assistant response in progress">
                  <div className="message-header"><strong>assistant</strong><span>responding…</span></div>
                  <MessageBody content={visiblePartialAssistant.content} kind="assistant" />
                </article>
              )}
              {visibleToolCallStarts.length > 0 && (
                <ToolCallStartedGroupBubble toolCalls={visibleToolCallStarts} />
              )}
              {pendingCompaction && (
                <ConversationCompactionBubble compaction={pendingCompaction} />
              )}
              {!pendingCompaction && completedCompactionForActiveRun && (
                <ConversationCompactionBubble compaction={completedCompactionForActiveRun} />
              )}
              {!pendingCompaction && latestFailedCompaction && (
                <ConversationCompactionBubble compaction={latestFailedCompaction} />
              )}
              <MaintenanceFailureNotices failures={maintenanceFailures} />
              {providerActivityVisible && activeRun && (
                <article className="provider-activity" aria-label="Assistant working" role="status">
                  <div className="message-header"><strong>Assistant working…</strong></div>
                  <p>{activeRun.status === 'queued'
                    ? 'Waiting to start…'
                    : goalAnalysisActive
                      ? 'Processing goal ledger…'
                      : visibleProviderProgress
                        ? providerProgressLabel(visibleProviderProgress)
                        : 'Waiting for provider output…'}</p>
                </article>
              )}
            </div>
          </div>
          {selectedConversation && (
            <form className="message-form" onSubmit={postMessage}>
              <label htmlFor="message">{messageLabel}</label>
              {executionScopes?.conversationId === selectedConversationId && executionScopes.scopes.some((scope) => scope.kind === 'isolated') && (
                <label>
                  Context to continue
                  <select value={resumeRuns[selectedConversationId!] ?? (executionScopes.selectionRequired ? '' : executionScopes.scopes.find((scope) => scope.kind === 'ordinary')?.resumeRunId ?? '')}
                    onChange={(event) => setResumeRuns((current) => ({ ...current, [selectedConversationId!]: event.target.value }))}>
                    {executionScopes.selectionRequired && <option value="">Choose a context</option>}
                    {executionScopes.scopes.map((scope) => <option key={scope.resumeRunId} value={scope.resumeRunId}>
                      {scope.kind === 'ordinary' ? 'Ordinary conversation' : `${new Date(scope.createdAt).toLocaleString()} · ${scope.resumeRunId.slice(0, 8)}`}
                    </option>)}
                  </select>
                </label>
              )}
              {editedQueuedTurn && (
                <div className="queue-edit-banner" role="status">
                  Editing queued message {queuedTurns.findIndex((turn) =>
                    turn.id === editedQueuedTurn.id) + 1}; saving keeps its queue position.
                  <button onClick={cancelQueuedTurnEdit} type="button">Cancel edit</button>
                </div>
              )}
              <textarea
                aria-describedby="message-queue-status"
                aria-keyshortcuts="Enter"
                id="message"
                maxLength={20000}
                rows={2}
                value={messageContent}
                onChange={(event) => {
                  const conversationId = selectedConversationId
                  if (!conversationId) return
                  setComposerDrafts((current) => setComposerDraft(current, conversationId, event.target.value))
                }}
                onPaste={(event: ClipboardEvent<HTMLTextAreaElement>) => {
                  const files = Array.from(event.clipboardData.files)
                  if (files.length === 0) return
                  event.preventDefault()
                  void uploadAttachments(files)
                }}
                onKeyDown={(event: KeyboardEvent<HTMLTextAreaElement>) => {
                  if (!shouldSubmitComposerKey(
                    event.key,
                    event.shiftKey,
                    event.nativeEvent.isComposing,
                    event.nativeEvent.keyCode,
                  )) return
                  event.preventDefault()
                  event.currentTarget.form?.requestSubmit()
                }}
              />
              <div className="attachment-controls">
                <input
                  disabled={Boolean(editedQueuedTurn)}
                  hidden
                  multiple
                  onChange={(event) => void uploadAttachments(event.target.files)}
                  ref={attachmentInputRef}
                  type="file"
                />
                <button
                  disabled={Boolean(editedQueuedTurn) || uploadingAttachments || stagedAttachments.length >= 6}
                  onClick={() => attachmentInputRef.current?.click()}
                  type="button"
                >
                  {uploadingAttachments ? 'Uploading…' : 'Attach files'}
                </button>
                <span>Up to 6 files, 25 MiB each, 150 MiB total. Paste files into the message box to attach them.</span>
              </div>
              {stagedAttachments.length > 0 && (
                <ul className="staged-attachments" aria-label="Files ready to send">
                  {stagedAttachments.map((attachment) => (
                    <li key={attachment.id}>
                      <div className="attachment-item-main">
                        <AttachmentInlineMedia attachment={attachment} />
                        <span>
                          <strong>{attachment.fileName}</strong>
                          <small>{attachmentKindLabel(attachment.kind)} · {attachment.mediaType ?? 'type unknown'} · {compactByteCount(attachment.byteLength)}</small>
                        </span>
                      </div>
                      <button
                        aria-label={`Remove ${attachment.fileName}`}
                        onClick={() => void removeStagedAttachment(attachment.id)}
                        type="button"
                      >Remove</button>
                    </li>
                  ))}
                </ul>
              )}
              {attachmentError && <p className="attachment-error" role="alert">{attachmentError}</p>}
              <div className="queue-status" id="message-queue-status">
                <span aria-atomic="true" aria-live="polite" className="composer-status-text" role="status"
                  title="Exact measurement of a stored-context server snapshot; excludes the draft and transient runtime metadata. Observed changes invalidate it. Private skill delivery, other-tab changes and provider runtime changes may require a new snapshot. Output space is not reserved; not live usage or a compaction countdown.">
                  {contextStatus}
                </span>
                {latestRun?.cachedPromptTokens !== null && latestRun?.cachedPromptTokens !== undefined && (
                  <span className="cache-status" role="status">
                    Prompt cache · {latestRun.cachedPromptTokens.toLocaleString()} cached token{latestRun.cachedPromptTokens === 1 ? '' : 's'}
                  </span>
                )}
                {latestRun?.cacheWritePromptTokens !== null && latestRun?.cacheWritePromptTokens !== undefined && (
                  <span className="cache-status">
                    Prompt cache · {latestRun.cacheWritePromptTokens.toLocaleString()} written token{latestRun.cacheWritePromptTokens === 1 ? '' : 's'}
                  </span>
                )}
                {latestRun?.providerMetrics && (
                  <span className="provider-metrics-status" role="status"
                    title="Counts and native timings describe the latest provider call. Client-observed TTFT runs from request dispatch to the first meaningful text, reasoning, or tool-call output. Derived rates are backend-computed phase averages for that same call; derived input excludes cached tokens.">
                    {providerMetricsLabel(latestRun.providerMetrics)}
                  </span>
                )}
                {failedQueuedTurn && (
                  <span className="queue-actions">
                    <button className="queue-retry" onClick={retryFailedQueuedTurn} type="button">
                      Retry
                    </button>
                  </span>
                )}
              </div>
              {queuedTurns.length > 0 && (
                <ol aria-label="Queued turns" className="queued-turn-list">
                  {queuedTurns.map((turn, index) => (
                    <li className={turn.phase === 'editing' ? 'editing' : undefined} key={turn.id}>
                      <span className="queued-turn-preview">
                        {index + 1}. {queuedTurnPreview(turn.content)}{(turn.attachmentIds?.length ?? 0) > 0
                          ? ` · ${turn.attachmentIds!.length} file${turn.attachmentIds!.length === 1 ? '' : 's'}`
                          : ''}
                      </span>
                      <span className="queued-turn-phase">
                        {steeringQueuedTurnId === turn.id
                          ? 'Steering'
                          : turn.phase === 'dispatching'
                            ? 'Sending'
                            : turn.phase === 'editing'
                              ? 'Editing'
                              : turn.phase === 'failed' ? 'Failed' : 'Waiting'}
                      </span>
                      {turn.phase !== 'dispatching' && (
                        <span className="queued-turn-actions">
                          {index === 0 && activeRun?.status === 'running'
                            && turn.phase !== 'editing' && !turn.steerRunId && !turn.answerToQuestionId && !turn.resumeRunId && (
                              <button
                                aria-label="Steer active run with first queued turn"
                                className="queue-steer"
                                disabled={Boolean(steeringQueuedTurnId)
                                  || (turn.attachmentIds?.length ?? 0) > 0}
                                onClick={() => void steerQueuedHead()}
                                title={(turn.attachmentIds?.length ?? 0) > 0
                                  ? 'Queued messages with files run as normal turns so attachments are preserved.'
                                  : 'Send this queued message into the active run now.'}
                                type="button"
                              >Steer</button>
                            )}
                          {turn.phase !== 'editing' && !turn.steerRunId && (
                            <button
                              aria-label={`Edit queued turn ${index + 1}`}
                              className="queue-edit"
                              onClick={() => beginQueuedTurnEdit(turn)}
                              type="button"
                            >Edit</button>
                          )}
                          <button
                            aria-label={`Delete queued turn ${index + 1}`}
                            className="queue-discard"
                            onClick={() => discardQueuedTurn(turn.id)}
                            type="button"
                          >Delete</button>
                        </span>
                      )}
                    </li>
                  ))}
                </ol>
              )}
              <div className="composer-actions">
                <label className="reasoning-expand-toggle">
                  <input
                    checked={expandReasoningBlocks}
                    onChange={(event) => setExpandReasoningBlocks(event.target.checked)}
                    type="checkbox"
                  />
                  Expand Reasoning Blocks
                </label>
                <button
                  className="manual-compaction"
                  disabled={clearingContext || manualCompacting || Boolean(activeRun) || Boolean(pendingCompaction) || queuedTurns.length > 0}
                  onClick={clearConversationContext}
                  title="Keep the transcript but remove all earlier context from the next model turn."
                  type="button"
                >{clearingContext ? 'Clearing…' : 'Clear Ctx'}</button>
                <button
                  className="manual-compaction"
                  disabled={clearingContext || manualCompacting || Boolean(activeRun) || Boolean(pendingCompaction) || queuedTurns.length > 0}
                  onClick={compactConversation}
                  title="Summarize older conversation history using the current provider settings."
                  type="button"
                >{manualCompacting ? 'Compacting…' : 'Compact'}</button>
                <button className="message-submit" disabled={clearingContext || manualCompacting || Boolean(pendingCompaction) || uploadingAttachments || (!messageContent.trim() && stagedAttachments.length === 0 && (editedQueuedTurn?.attachmentIds?.length ?? 0) === 0)} type="submit">
                  {editedQueuedTurn ? 'Update' : composerActionLabel(Boolean(activeRun), queuedTurns.length)}
                </button>
              </div>
            </form>
          )}
        </WorkspaceContent>
        <RuntimeInspector
          cancellingJobId={cancellingExecJobId}
          conversationId={selectedConversationId}
          detail={execJobDetail}
          detailLoading={execJobDetailLoading}
          error={execJobError}
          jobs={visibleExecJobs}
          interactiveSessions={interactiveSessions}
          onCancel={(job) => void cancelExecJob(job)}
          onSettle={(job) => void settleExecJob(job)}
          notice={execJobNotice?.conversationId === selectedConversationId && execJobNotice.jobId === selectedExecJobId ? execJobNotice.text : null}
          onSelect={setSelectedExecJobId}
          onToggle={() => setExecJobsOpen((open) => !open)}
          open={execJobsOpen}
          selectedJobId={selectedExecJobId}
        />
      </WorkspaceFrame>
        ),
      })}
      </main>
    </div>
  )
}
