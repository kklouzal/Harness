import { lazy, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type MouseEvent } from 'react'
import {
  COMPOSER_SESSION_KEY,
  decodeComposerSession,
  encodeComposerSession,
  normalizeComposerSession,
  recoverComposerSession,
  recoverQueueEdit,
  type ComposerSessionState,
} from './composerSession.ts'
import type { QueuedTurn } from './composerQueue.ts'
import { TURN_EDIT_KEY, type TurnEdit } from './turnEdit.ts'
import {
  describeLocalUnsentWork,
  removeConversationsFromComposerSession,
  resolveUnsentNavigation,
  safeUnsentRoute,
  summarizeConversationUnsentWork,
  summarizeSessionUnsentWork,
  summarizeUnsentWork,
  unsentNavigationMatchesLoad,
  type UnsentNavigationRequest,
  type PendingAttachmentWork,
  leavingLosesUnsentWork,
} from './unsentWork.ts'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'
import { sessionEventSource } from './sessionEventStream.ts'
import type { AccountSession } from './accountSession.ts'
import { setCronHistoryOpener } from './cronHistoryLink.ts'
import type { CronDrafts } from './CronJobsView.tsx'
import { scopedStorage } from './accountStorage.ts'
import { decodeChannelChatterEvent } from './channelChatter.ts'
import {
  attentionPagePath,
  attentionSummary,
  decodeAttentionPage,
  isAttentionInvalidation,
  isHarnessNotification,
  notificationText,
  type AttentionRequest,
  type HarnessNotification,
  toastRepeatsVisibleChat,
} from './notifications.ts'
import type { AttentionView } from './ConversationRail.tsx'
import { settingsPaletteSections } from './settingsSections.ts'
import { decodeProviderPlugins, decodeProviderStatus, decodeSharedProviderCatalog, decodeVisibleProviders, isEnabledChatProvider, type ProviderRecord, type ProviderPluginDescriptor } from './providerRegistry.ts'
import { chatSetupNeed, type ChatSetupTarget } from './chatSetup.ts'
import { openAccountPanel, visibleAccountPanels } from './accountPanelLink.ts'
import { createProviderListLoader } from './settingsActions.ts'
import { renderWorkspaceView, visibleWorkspaceViewIds, workspaceViews, type WorkspaceViewId } from './viewArchitecture.ts'
import { helpTopics, type HelpTopicId } from './helpTopics.ts'
import { routeFromHash, viewFromRouteHash, viewRouteHash } from './viewRoute.ts'
import {
  readWorkspaceNavigation,
  writeWorkspaceNavigation,
  type SettingsRegistryId,
  type SettingsSectionId,
  type ChatMode,
  type WorkspaceNavigation,
} from './workspaceNavigation.ts'
import { api, ApiError } from './appApi.ts'
import { conversationSearchPath, decodeConversationSearch } from './conversationCreation.ts'
import { healthPollDelay, liveHealth, readyHealth } from './shellStatus.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import {
  acceptsNavigationTarget,
  conversationMode,
  subagentNavigation,
  defaultModeConversationId,
  modeSwitchStep,
  otherChatMode,
  recordShownSelection,
  restoredModeSelections,
  type ChatModeSelections,
} from './chatSelection.ts'
import { decodeAgents, decodeConversations } from './workspaceContracts.ts'
import { conversationDirectoryStep, createDirectoryRefresher, decodeConversationDirectoryChange, mergeConversationDirectory, stampConversationActivity, type DirectoryRefresher } from './conversationDirectory.ts'
import type {
  Agent,
  Conversation,
  Health,
  ProviderOutage,
  ProviderStatus,
  RuntimeSettings,
} from './appTypes.ts'
import { decodeProviderOutages } from './providerWait.ts'
import {
  acquireRequest,
  emptyErrors,
  releaseRequest,
  relevantError,
  setErrorChannel,
  type ErrorChannel,
  type ErrorChannels,
  type ErrorScope,
  type RequestGuard,
} from './appState.ts'
import { AgentsWorkspace } from './AgentsWorkspace.tsx'
import { isRecord } from './jsonValues.ts'
import { ChatWorkspace, type ChatWorkspaceHandle } from './ChatWorkspace.tsx'
import { MemoryWikiWorkspace } from './MemoryWikiWorkspace.tsx'
import { rememberAgentPlace, rememberedConversationId, rememberModeSelections, retainAgentPlaces, type AgentPlaces } from './agentPlaces.ts'
import { SettingsWorkspace, type SettingsWorkspaceHandle } from './SettingsWorkspace.tsx'
import { RootTransitionBanner } from './RootTransitionBanner.tsx'
import { NotificationToasts, ShellErrors, ShellHeader, UnsentWorkNavigation } from './ShellChrome.tsx'
import { FeedbackProvider } from './FeedbackDialog.tsx'
import { MediaViewerProvider } from './MediaViewer.tsx'
import { reconcilePushDelivery } from './DesktopNotifications.tsx'
import { RoleDeniedView } from './RoleDeniedView.tsx'
import { LeaveGuardContext, SessionDraftContext, useDiscardConfirmation } from './DiscardChangesDialog.tsx'
import { LazyView } from './ViewLoading.tsx'
import { Dialog } from './AppPrimitives.tsx'
import { workspaceViewIcons } from './icons.tsx'
import { useStableCallback, type WorkspaceControls } from './workspaceControls.ts'
import type { PaletteDestination } from './CommandPalette.tsx'
import { isApplePlatform, isPaletteShortcut, paletteShortcutLabel } from './commandPalette.ts'

// Views without state that must outlive a view switch load on first use.
const CronJobsView = lazy(() => import('./CronJobsView.tsx').then((module) => ({ default: module.CronJobsView })))
const AccountView = lazy(() => import('./AccountView.tsx').then((module) => ({ default: module.AccountView })))
const HelpView = lazy(() => import('./HelpView.tsx').then((module) => ({ default: module.HelpView })))
const DevicesView = lazy(() => import('./DevicesView.tsx').then((module) => ({ default: module.DevicesView })))
const UsageView = lazy(() => import('./UsageView.tsx').then((module) => ({ default: module.UsageView })))
const SkillLibraryView = lazy(() => import('./SkillLibraryView.tsx').then((module) => ({ default: module.SkillLibraryView })))
// Off the first load; fetched once the shell is idle so that the first Ctrl+K opens at once.
const loadCommandPalette = () => import('./CommandPalette.tsx').then((module) => ({ default: module.CommandPalette }))
const CommandPalette = lazy(loadCommandPalette)

type SettingsSection = SettingsSectionId

const applePlatform = typeof navigator !== 'undefined' && isApplePlatform(navigator.platform)
type SettingsRegistry = SettingsRegistryId

function skipToComposer(event: MouseEvent<HTMLAnchorElement>) {
  const composer = document.getElementById('message')
  if (!composer) return
  event.preventDefault()
  composer.focus()
}

const LAST_AGENT_KEY = 'harness.chat.last-agent.v1'

/** Shown when the default provider status cannot be read. */
const unavailableProviderStatus: ProviderStatus = {
  provider: 'unavailable',
  providerId: null,
  model: 'unavailable',
  status: 'unavailable',
  contextMaximum: null,
  contextCapabilityStatus: 'unavailable',
  compatibilityStatus: 'unavailable',
  reservedCompletionTokens: 4096,
  exactPromptCountingStatus: 'not_probed',
  providerRuntime: null,
}

/** Shown when no provider is chosen for the account's new conversations (the read answered `no_chat_provider`). */
const noChatProviderStatus: ProviderStatus = { ...unavailableProviderStatus, provider: 'none', model: 'none', notConfigured: true }

/**
 * Workspace shell: bootstrap, navigation and the state shared across views
 * (agents, conversation selection, provider registry, composer session, errors
 * and notifications). Each stateful view is an always-mounted owner that
 * renders only while active, so view-local updates never re-render the shell.
 * The session boundary mounts one per signed-in session and unmounts it when the session
 * ends, so everything here starts from authenticated, account-scoped state. Administrative
 * owners mount only for an Administrator: a User never initializes their requests.
 */
export function App({ session }: { session: AccountSession }) {
  const administrator = session.user.role === 'Administrator'
  const currentUser = useMemo(() => ({ id: session.user.id, displayName: session.user.displayName }), [session.user.id, session.user.displayName])
  const views = useMemo(() => visibleWorkspaceViewIds(session.user.role), [session.user.role])
  const initialNotificationRouteRef = useRef<{ agentId: string; conversationId: string } | null>((() => {
    const query = new URLSearchParams(window.location.search)
    const agentId = query.get('agent')
    const conversationId = query.get('conversation')
    return agentId && conversationId ? { agentId, conversationId } : null
  })())
  const initialWorkspaceNavigationRef = useRef<WorkspaceNavigation | null>((() => {
    try { return readWorkspaceNavigation(scopedStorage(sessionStorage, session.scope)) } catch { return null }
  })())
  const [workspaceNavigationReady, setWorkspaceNavigationReady] = useState(false)
  const [composerRecovery] = useState(() => {
    try {
      return { failed: false, session: recoverComposerSession(scopedStorage(sessionStorage, session.scope)) }
    } catch {
      return { failed: true, session: decodeComposerSession(null) }
    }
  })
  const [editingTurn, setEditingTurn] = useState<TurnEdit | null>(() => composerRecovery.session.sentEdit ?? null)
  const cleanLegacyEdit = useRef(!composerRecovery.failed)
  const [apiStatus, setApiStatus] = useState<Health>('checking')
  const [databaseStatus, setDatabaseStatus] = useState<Health>('checking')
  const [providerStatus, setProviderStatus] = useState<ProviderStatus | null>(null)
  const [providerOutages, setProviderOutages] = useState<ProviderOutage[] | 'unavailable' | null>(null)
  const [agents, setAgents] = useState<Agent[]>([])
  const [activeView, setActiveViewNow] = useState<WorkspaceViewId>(() => initialNotificationRouteRef.current
    ? 'chat'
    : viewFromRouteHash(window.location.hash) ?? initialWorkspaceNavigationRef.current?.view ?? 'chat')
  const [helpTarget, setHelpTarget] = useState(() => ({
    topic: activeView === 'help' ? routeFromHash(window.location.hash)?.helpTopic ?? null : null,
    revision: 0,
  }))
  // Leaving a view whose form is unmounted when hidden would drop an unsaved draft. Such a form registers a probe
  // while it is mounted (useLeaveGuard: Devices' SSH host form, Account's profile forms, the Settings section forms);
  // every way of changing the view (navigation, Go to, Back and Forward, a notification) then asks once with the shared
  // "Discard unsaved changes?" dialog. Forms that keep their drafts across a view change (Agents, Channel Bindings,
  // Cron, Chat, Settings' provider and runtime forms) register none.
  //
  // The question gates the whole action, not only the change of view: an action that ends in another view (a palette
  // entry that also creates a conversation, a link that also selects an agent) passes all of its steps to
  // `whenLeaveAllowed`, so nothing of it has happened if the answer is Keep editing.
  const leaveGuards = useRef(new Set<() => boolean>())
  const sessionDrafts = useRef(new Set<() => string | null>())
  const registerSessionDraft = useCallback((probe: () => string | null) => {
    sessionDrafts.current.add(probe)
    return () => { sessionDrafts.current.delete(probe) }
  }, [])
  const registerLeaveGuard = useCallback((probe: () => boolean) => {
    leaveGuards.current.add(probe)
    return () => { leaveGuards.current.delete(probe) }
  }, [])
  const activeViewRef = useRef(activeView)
  const shownRouteRef = useRef(viewRouteHash(activeView))
  useLayoutEffect(() => { activeViewRef.current = activeView })
  const { confirmDiscard: confirmLeave, dialog: leaveDialog } = useDiscardConfirmation()
  // True while an allowed action runs: the view changes inside it were already answered for.
  const leaveAllowedRef = useRef(false)
  /** Back/Forward already moved the address: puts the shown view's address back while a question is open. */
  const restoreShownRoute = () => {
    if (window.location.hash !== shownRouteRef.current)
      window.history.pushState(null, '', window.location.pathname + window.location.search + shownRouteRef.current)
  }
  /** Runs `proceed`, an action that ends in `view`: at once, or after Discard when leaving the shown view would drop a draft. */
  const whenLeaveAllowed = useStableCallback((view: WorkspaceViewId, proceed: () => void) => {
    const atRisk = !leaveAllowedRef.current && view !== activeViewRef.current && [...leaveGuards.current].some((probe) => probe())
    if (atRisk) restoreShownRoute()
    confirmLeave(atRisk, () => {
      const nested = leaveAllowedRef.current
      leaveAllowedRef.current = true
      try { proceed() } finally { leaveAllowedRef.current = nested }
    })
  })
  const setActiveView = useStableCallback((view: WorkspaceViewId) => whenLeaveAllowed(view, () => setActiveViewNow(view)))
  // A view change removes the old view, and the question about leaving returns focus to a control that may be hidden
  // by then (the phone menu's row, a rail row behind the pane): focus that fell to <body> goes to the workspace, where
  // navigation puts it, so the next Tab starts in the view and not at the top of the page. While the next view's code
  // is still loading, the old view is hidden, not removed, and the browser drops focus from its control only some
  // time later: a focused control that is no longer rendered counts as lost too, whichever of the two comes first.
  const leaveQuestionOpen = leaveDialog !== null
  const focusSettledRef = useRef({ view: activeView, asking: false })
  useLayoutEffect(() => {
    const before = focusSettledRef.current
    focusSettledRef.current = { view: activeView, asking: leaveQuestionOpen }
    if (leaveQuestionOpen || (before.view === activeView && !before.asking)) return
    // A frame, then a task: until then the browser may still name a hidden
    // control. Do not override a newer focus request, including an explicit
    // reset to the start of the page before tabbing through the skip links.
    let moved = false
    const noteFocus = () => { moved = true }
    document.addEventListener('focusin', noteFocus, { once: true })
    let task = 0
    const frame = window.requestAnimationFrame(() => {
      task = window.setTimeout(() => {
        document.removeEventListener('focusin', noteFocus)
        if (moved) return
        const focused = document.activeElement
        if (focused === null || focused === document.body || focused.getClientRects().length === 0) document.getElementById('workspace')?.focus()
      }, 0)
    })
    return () => {
      document.removeEventListener('focusin', noteFocus)
      window.cancelAnimationFrame(frame)
      window.clearTimeout(task)
    }
  }, [activeView, leaveQuestionOpen])
  const viewRouteSyncedRef = useRef(false)
  const [accountVisited, setAccountVisited] = useState(false)
  if (activeView === 'account' && !accountVisited) setAccountVisited(true)
  const [wikiAgentId, setWikiAgentId] = useState<string | null>(() => initialWorkspaceNavigationRef.current?.wikiAgentId ?? null)
  const [agentPlaces, setAgentPlaces] = useState<AgentPlaces>(() => initialWorkspaceNavigationRef.current?.agentPlaces ?? {})
  const agentPlacesRef = useRef(agentPlaces)
  const [runtimeSettings, setRuntimeSettings] = useState<RuntimeSettings | null>(null)
  // The settings a context estimate depends on: known from sign-in, and followed by Settings once an
  // Administrator loads or saves them, so opening Settings re-measures context only if they changed.
  const contextSettings = runtimeSettings ?? session.bootstrap.contextSettings
  // One accepted bounded attention page (never the whole retained set), its cursor and a
  // revision bumped by each live invalidation; a failed reread keeps the last page as stale.
  const [attentionPage, setAttentionPage] = useState<AttentionView['page']>(null)
  const [attentionStale, setAttentionStale] = useState(false)
  const [attentionCursor, setAttentionCursor] = useState<string | null>(null)
  const [attentionRevision, setAttentionRevision] = useState(0)
  const [pendingAttachmentWork, setPendingAttachmentWork] = useState<PendingAttachmentWork | null>(null)
  const [toasts, setToasts] = useState<HarnessNotification[]>([])
  const [arrivedToastId, setArrivedToastId] = useState<number | null>(null)
  // The scheduled job whose run history Cron should show (showCronRunHistory).
  const [cronHistory, setCronHistory] = useState<{ jobId: string; token: number } | null>(null)
  const clearCronHistory = useCallback(() => setCronHistory(null), [])
  const [providers, setProviders] = useState<ProviderRecord[]>([])
  const [providersLoaded, setProvidersLoaded] = useState(false)
  // Settings manages the shared catalog in full; every section consumes the visible union above.
  const [sharedProviders, setSharedProviders] = useState<ProviderRecord[]>([])
  const [unavailableDefaultRoles, setUnavailableDefaultRoles] = useState<string[]>([])
  const [providerPlugins, setProviderPlugins] = useState<ProviderPluginDescriptor[]>([])
  // Each list has its own read generation; only Settings shows a loading state, for the shared catalog it manages.
  const providerLoadGenerationRef = useRef(0)
  const [sharedProvidersLoading, setSharedProvidersLoading] = useState(false)
  // The latest read of the shared catalog failed: Settings then does not call the (unknown) list empty.
  const [sharedProvidersReadFailed, setSharedProvidersReadFailed] = useState(false)
  const sharedProviderLoadGenerationRef = useRef(0)
  const [providerError, setProviderError] = useState<string | null>(null)
  const [settingsSection, setSettingsSection] = useState<SettingsSection>(() =>
    routeFromHash(window.location.hash)?.settingsSection ?? initialWorkspaceNavigationRef.current?.settingsSection ?? 'connections')
  const [settingsRegistry, setSettingsRegistry] = useState<SettingsRegistry>(() =>
    settingsSection === 'channels' || settingsSection === 'mcp' ? settingsSection
      : initialWorkspaceNavigationRef.current?.settingsRegistry ?? 'providers')
  const [chatMode, setChatMode] = useState<ChatMode>(() => initialWorkspaceNavigationRef.current?.chatMode ?? 'conversation')
  // Each Chat page mode's last selection; the shown selection is always the shown mode's.
  const [modeSelections, setModeSelections] = useState<ChatModeSelections>(() =>
    restoredModeSelections(initialWorkspaceNavigationRef.current))
  const chatModeRef = useRef(chatMode)
  const [selectedSettingsProviderId, setSelectedSettingsProviderId] = useState<string | null>(null)
  const selectedSettingsProviderIdRef = useRef(selectedSettingsProviderId)
  const chatRef = useRef<ChatWorkspaceHandle>(null)
  const settingsRef = useRef<SettingsWorkspaceHandle>(null)
  const [selectedAgentId, setSelectedAgentId] = useState<string | null>(null)
  const [conversations, setConversations] = useState<Conversation[]>([])
  const [selectedConversationId, setSelectedConversationId] = useState<string | null>(null)
  const [queuedTurnsByConversation, setQueuedTurnsByConversation] = useState<Record<string, QueuedTurn[]>>(
    () => composerRecovery.session.queues,
  )
  const [editingQueuedTurn, setEditingQueuedTurn] = useState(() => recoverQueueEdit(composerRecovery.session))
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
  /** Rereads the shown list in the background, and whether a change was announced since its last full load began. */
  const directoryRefreshRef = useRef<DirectoryRefresher | null>(null)
  const directoryChangedRef = useRef(false)
  const [agentMutations, setAgentMutations] = useState<RequestGuard>(() => new Set())
  const agentMutationsRef = useRef<RequestGuard>(new Set())
  const [composerDrafts, setComposerDrafts] = useState<Record<string, string>>(
    () => composerRecovery.session.drafts,
  )
  const [composerSkills, setComposerSkills] = useState<NonNullable<ComposerSessionState['skills']>>(
    () => composerRecovery.session.skills ?? {},
  )
  const [contextControlRevision, setContextControlRevision] = useState(0)
  const [loadingAgents, setLoadingAgents] = useState(true)
  const [agentsLoadFailed, setAgentsLoadFailed] = useState(false)
  const [loadingConversations, setLoadingConversations] = useState(false)
  // A failed directory read can follow a successful write. Retry only the read, keeping its destination.
  const [directoryFailure, setDirectoryFailure] = useState<{ agentId: string; message: string; missingCreation?: boolean } | null>(null)
  const directoryError = directoryFailure?.agentId === selectedAgentId ? directoryFailure.message : null
  const retryDirectory = useCallback(() => {
    document.getElementById('workspace')?.focus()
    setConversationListRevision(current => current + 1)
  }, [])
  const dismissMissingCreation = useCallback(() => {
    pendingUnsentNavigationRef.current = null
    setDirectoryFailure(null)
    document.getElementById('workspace')?.focus()
  }, [])
  const [errors, setErrors] = useState<ErrorChannels>(emptyErrors)
  const selectedConversationIdRef = useRef(selectedConversationId)
  const selectedAgentIdRef = useRef(selectedAgentId)
  const chatActiveRef = useRef(activeView === 'chat')
  useEffect(() => { chatActiveRef.current = activeView === 'chat' }, [activeView])
  const agentsRef = useRef(agents)
  const explicitNavigationGenerationRef = useRef(0)
  const conversationsRef = useRef(conversations)
  const composerSession = useMemo(() => normalizeComposerSession({
    drafts: composerDrafts,
    queues: queuedTurnsByConversation,
    conversations: composerConversations,
    skills: composerSkills,
    ...(editingTurn ? { sentEdit: editingTurn } : {}),
    ...(editingQueuedTurn?.original.serverEntryId ? { serverEdit: editingQueuedTurn } : {}),
  }, conversations), [
    editingTurn,
    editingQueuedTurn,
    composerConversations,
    composerDrafts,
    composerSkills,
    conversations,
    queuedTurnsByConversation,
  ])
  const composerSessionFingerprint = useMemo(
    () => encodeComposerSession(composerSession),
    [composerSession],
  )
  const composerSessionRef = useRef<ComposerSessionState>(composerSession)

  const selectedAgent = agents.find((agent) => agent.id === selectedAgentId) ?? null
  // The agent last used in this browser by this account (an identifier only), for a tab opened later.
  const lastAgentStorage = useMemo(() => scopedStorage(() => window.localStorage, session.scope), [session.scope])
  useEffect(() => {
    if (!selectedAgentId) return
    try { lastAgentStorage.setItem(LAST_AGENT_KEY, selectedAgentId) } catch { /* Storage is blocked or full: nothing depends on it. */ }
  }, [lastAgentStorage, selectedAgentId])
  // Cron's own agent choice (its rail selector), like the Wiki's: it starts as Chat's agent and never changes it.
  const [cronAgentId, setCronAgentId] = useState<string | null>(null)
  const [keptCronDrafts] = useState<CronDrafts>(() => new Map())
  // Do this only on an explicit sign-out request. No cross-tab draft inspection or copies of editor contents.
  const signOutWarning = useStableCallback(() => {
    const locations = new Set<string>()
    if (keptCronDrafts.size) locations.add('Cron')
    for (const probe of sessionDrafts.current) {
      const location = probe()
      if (location) locations.add(location)
    }
    const summary = summarizeSessionUnsentWork(composerSessionRef.current, pendingAttachmentWork)
    return [
      summary.conversationCount ? `Unsent work in this tab: ${describeLocalUnsentWork(summary)}` : '',
      locations.size ? `Unsaved changes in ${[...locations].join(', ')} will be lost.` : '',
    ].filter(Boolean).join(' ')
  })
  const cronAgent = agents.find((agent) => agent.id === cronAgentId) ?? selectedAgent
  const [cronCreateRequested, setCronCreateRequested] = useState(false)
  const clearCronCreateRequest = useCallback(() => setCronCreateRequested(false), [])
  // Announced once, on arrival: dismissing it must not announce an older one that is still shown.
  const arrivedToast = toasts.find((toast) => toast.id === arrivedToastId)
  const arrivedToastCopy = arrivedToast ? notificationText(arrivedToast) : null
  const unsentWork = summarizeUnsentWork(
    composerSession,
    selectedConversationId,
    conversations,
    reconciledConversationAgentId,
  ).map((item) => item.routeStatus === 'routable' ? { ...item, removalWarning: null } : {
    ...item,
    removalWarning: `Remove this unsent work from this tab? ${describeLocalUnsentWork(
      summarizeConversationUnsentWork(composerSession, item.conversationId, pendingAttachmentWork))} Deletion is permanent for this tab and cannot be undone.`,
  })

  const setChannelError = useCallback((
    channel: ErrorChannel,
    error: string | null,
    scope?: ErrorScope,
  ) => setErrors((current) => setErrorChannel(
    current,
    channel,
    error === null ? null : { message: error, ...(scope ? { scope } : {}) },
    scope,
  )), [])

  useLayoutEffect(() => {
    selectedSettingsProviderIdRef.current = selectedSettingsProviderId
    selectedConversationIdRef.current = selectedConversationId
    selectedAgentIdRef.current = selectedAgentId
    agentPlacesRef.current = agentPlaces
    chatModeRef.current = chatMode
    agentsRef.current = agents
    conversationsRef.current = conversations
    composerSessionRef.current = composerSession
  })

  // The browser's own "leave this page?" prompt while queued messages or unsent files would be lost with the tab.
  const leavingLosesWork = leavingLosesUnsentWork(queuedTurnsByConversation, pendingAttachmentWork)
  useEffect(() => {
    if (!leavingLosesWork) return
    const ask = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = '' }
    window.addEventListener('beforeunload', ask)
    return () => window.removeEventListener('beforeunload', ask)
  }, [leavingLosesWork])

  useEffect(() => {
    try {
      const storage = scopedStorage(sessionStorage, session.scope)
      storage.setItem(COMPOSER_SESSION_KEY, composerSessionFingerprint)
      if (cleanLegacyEdit.current) {
        storage.removeItem(TURN_EDIT_KEY)
        cleanLegacyEdit.current = false
      }
      setComposerStorageWarning(null)
    } catch {
      setComposerStorageWarning('Same-tab reload recovery is unavailable because browser session storage could not be updated. Keep this tab open; composing and sending still work.')
    }
  }, [composerSessionFingerprint])

  useEffect(() => {
    if (!workspaceNavigationReady) return
    try {
      writeWorkspaceNavigation(scopedStorage(sessionStorage, session.scope), {
        view: activeView,
        agentId: selectedAgentId,
        conversationId: selectedConversationId,
        settingsSection,
        settingsRegistry,
        wikiAgentId,
        chatMode,
        otherModeSelection: modeSelections[otherChatMode(chatMode)],
        agentPlaces,
      })
    } catch {
      // Navigation recovery is optional; a blocked storage area must not affect the workspace.
    }
  }, [
    activeView,
    agentPlaces,
    chatMode,
    modeSelections,
    selectedAgentId,
    selectedConversationId,
    settingsRegistry,
    settingsSection,
    wikiAgentId,
    workspaceNavigationReady,
  ])

  useEffect(() => {
    setModeSelections((current) => recordShownSelection(current, {
      mode: chatMode,
      agentId: selectedAgentId,
      conversationId: selectedConversationId,
      reconciledAgentId: reconciledConversationAgentId,
      conversations,
    }))
  }, [chatMode, conversations, reconciledConversationAgentId, selectedAgentId, selectedConversationId])

  useEffect(() => setAgentPlaces((current) => rememberModeSelections(current, modeSelections)), [modeSelections])

  // Also after each change of places: the other mode's selection can still name a deleted agent.
  useEffect(() => {
    if (!loadingAgents) setAgentPlaces((current) => retainAgentPlaces(current, agents.map((agent) => agent.id)))
  }, [agentPlaces, agents, loadingAgents])

  useEffect(() => {
    setComposerConversations((current) => {
      const next = normalizeComposerSession({
        drafts: composerDrafts,
        queues: queuedTurnsByConversation,
        conversations: current,
        skills: composerSkills,
        ...(editingTurn ? { sentEdit: editingTurn } : {}),
        ...(composerSession.serverEdit ? { serverEdit: composerSession.serverEdit } : {}),
      }, conversations).conversations
      return JSON.stringify(next) === JSON.stringify(current) ? current : next
    })
  }, [composerDrafts, queuedTurnsByConversation, composerSkills, conversations, composerSession.serverEdit, editingTurn])

  const bootstrapError = relevantError(errors.bootstrap, selectedAgentId, selectedConversationId)
  const conversationError = relevantError(errors.conversation, selectedAgentId, selectedConversationId)
  const mutationError = relevantError(errors.mutation, selectedAgentId, selectedConversationId)

  // Per-agent write admission shared by agent edits and conversation creation;
  // the ref admits synchronously, the state renders the busy controls.
  const tryAcquireAgentMutation = useCallback((agentId: string) => {
    const next = acquireRequest(agentMutationsRef.current, agentId)
    if (next === agentMutationsRef.current) return false
    agentMutationsRef.current = next
    setAgentMutations(next)
    return true
  }, [])

  const releaseAgentMutation = useCallback((agentId: string) => {
    const next = releaseRequest(agentMutationsRef.current, agentId)
    agentMutationsRef.current = next
    setAgentMutations(next)
  }, [])

  const loadVisibleProviders = createProviderListLoader({
    providerPlugins, providerLoadGenerationRef, providerListPath: '/api/providers', decodeProviderList: decodeVisibleProviders,
    setProviders: (list) => { setProviders(list); setProvidersLoaded(true) },
    setProvidersLoading: () => undefined, setProviderError, setSelectedSettingsProviderId: () => undefined, api,
  })
  const loadSharedProviders = createProviderListLoader({
    providerPlugins, providerLoadGenerationRef: sharedProviderLoadGenerationRef, providerListPath: '/api/admin/providers',
    decodeProviderList: (value, plugins) => decodeSharedProviderCatalog(value, plugins),
    setProviders: (catalog) => { setSharedProviders(catalog.providers); setUnavailableDefaultRoles(catalog.unavailableDefaultRoles) },
    selectableProviders: (catalog) => catalog.providers, setProvidersLoading: setSharedProvidersLoading, setProviderError,
    setProvidersReadFailed: setSharedProvidersReadFailed, setSelectedSettingsProviderId, api,
  })
  const loadProviders = async (signal?: AbortSignal, plugins?: ProviderPluginDescriptor[]): Promise<boolean> => {
    const [visible, shared] = await Promise.all([
      loadVisibleProviders(signal, plugins),
      administrator ? loadSharedProviders(signal, plugins) : Promise.resolve(true),
    ])
    return visible && shared
  }

  async function loadProviderPlugins(signal?: AbortSignal) {
    const loaded = decodeProviderPlugins(await api<unknown>(
      '/api/provider-plugins', signal ? { signal } : undefined))
    setProviderPlugins(loaded)
    return loaded
  }

  // Bootstrap and each opening of the status menu read provider status (its server
  // load is volatile). A newer read supersedes an older one; a failure reports the
  // status unavailable.
  const providerStatusReadRef = useRef<AbortController | null>(null)
  const refreshProviderStatus = useCallback(() => {
    providerStatusReadRef.current?.abort()
    const controller = new AbortController()
    providerStatusReadRef.current = controller
    api<unknown>('/api/provider/status', { signal: controller.signal })
      .then((value) => !controller.signal.aborted && setProviderStatus(decodeProviderStatus(value)))
      .catch((error: unknown) => !controller.signal.aborted && setProviderStatus(
        error instanceof ApiError && error.code === 'no_chat_provider' ? noChatProviderStatus : unavailableProviderStatus))
  }, [])
  useEffect(() => () => providerStatusReadRef.current?.abort(), [])
  // An endpoint or credential edit can leave the public provider list
  // byte-for-byte unchanged. Refresh the affected status and catalog on
  // acknowledgement without waiting for a view switch or reloading history.
  const acknowledgeContextControlChange = useStableCallback((editedProviderId?: string) => {
    setContextControlRevision(current => current + 1)
    if (editedProviderId) {
      chatRef.current?.providerEdited(editedProviderId)
      if (!providerStatus?.providerId || providerStatus.providerId === editedProviderId) refreshProviderStatus()
    }
  })
  // Each opening of the status menu reads the current provider outages the same way.
  const providerOutagesReadRef = useRef<AbortController | null>(null)
  const refreshProviderOutages = useCallback(() => {
    providerOutagesReadRef.current?.abort()
    const controller = new AbortController()
    providerOutagesReadRef.current = controller
    api<unknown>('/api/provider-outages', { signal: controller.signal })
      .then((value) => !controller.signal.aborted && setProviderOutages(decodeProviderOutages(value)))
      .catch(() => !controller.signal.aborted && setProviderOutages('unavailable'))
  }, [])
  useEffect(() => () => providerOutagesReadRef.current?.abort(), [])

  useEffect(() => {
    const controller = new AbortController()

    // Health is polled while visible, so an unavailable reading recovers without a reload.
    let health: { api: Health; database: Health } = { api: 'checking', database: 'checking' }
    pollWhileVisible(async () => {
      const [apiHealth, databaseHealth] = await Promise.all([
        api<unknown>('/api/health/live', { signal: controller.signal }).then(liveHealth, () => 'unavailable' as const),
        api<unknown>('/api/health/ready', { signal: controller.signal }).then(readyHealth, () => 'unavailable' as const),
      ])
      if (controller.signal.aborted) return
      health = { api: apiHealth, database: databaseHealth }
      setApiStatus(apiHealth)
      setDatabaseStatus(databaseHealth)
    }, () => healthPollDelay(health.api, health.database), controller.signal)

    refreshProviderStatus()

    void loadProviderPlugins(controller.signal)
      .then((plugins) => loadProviders(controller.signal, plugins))
      .catch((error) => {
        if (!controller.signal.aborted) {
          setProviderError(error instanceof Error ? error.message : 'Provider plugins could not be loaded.')
        }
      })

    return () => controller.abort()
  }, [])

  // A transient directory failure should not force a reload of other workspaces and their drafts.
  const [agentsAttempt, setAgentsAttempt] = useState(0)
  const retryAgents = useCallback(() => {
    document.getElementById('workspace')?.focus()
    setLoadingAgents(true)
    setChannelError('bootstrap', null)
    setAgentsAttempt(current => current + 1)
  }, [setChannelError])
  useEffect(() => {
    const controller = new AbortController()
    api<unknown>('/api/agents', { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted) return
        const items = decodeAgents(value)
        setAgentsLoadFailed(false)
        setAgents(items)
        const requestedAgent = initialNotificationRouteRef.current?.agentId
        const requestedMatch = items.find((agent) => agent.id === requestedAgent)
        if (requestedAgent && !requestedMatch) {
          initialNotificationRouteRef.current = null
          window.history.replaceState(null, '', window.location.pathname + window.location.hash)
        }
        const restored = initialWorkspaceNavigationRef.current
        if (requestedMatch) initialWorkspaceNavigationRef.current = null
        const restoredMatch = items.find((agent) => agent.id === restored?.agentId)
        if (restored?.agentId && !restoredMatch) {
          restored.agentId = null
          restored.conversationId = null
        }
        // A new tab has no place of its own to restore: it opens on the agent this browser used last, not on
        // whichever is first by name (whose list may be empty while the person's conversations are another agent's).
        let lastUsedAgentId: string | null = null
        try { lastUsedAgentId = lastAgentStorage.getItem(LAST_AGENT_KEY) } catch { /* Storage is blocked: the first agent. */ }
        const firstAgent = requestedMatch ?? restoredMatch ?? items.find((agent) => agent.id === lastUsedAgentId) ?? items[0]
        if (firstAgent) setSelectedAgentId(firstAgent.id)
        setWorkspaceNavigationReady(true)
      })
      .catch((reason: Error) => {
        if (controller.signal.aborted) return
        setAgentsLoadFailed(true)
        setChannelError('bootstrap', reason.message)
      })
      .finally(() => !controller.signal.aborted && setLoadingAgents(false))

    return () => controller.abort()
  }, [agentsAttempt])

  // Each change of cursor, selection or invalidation revision aborts the previous read, so
  // an older response can never replace a newer accepted page.
  useEffect(() => {
    const controller = new AbortController()
    const request: AttentionRequest = {
      cursor: attentionCursor, agentId: selectedAgentId, conversationId: selectedConversationId,
    }
    api<unknown>(attentionPagePath(request), { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted) return
        const page = decodeAttentionPage(value, request)
        if (page) setAttentionPage(page)
        setAttentionStale(page === null)
      })
      .catch(() => { if (!controller.signal.aborted) setAttentionStale(true) })
    return () => controller.abort()
  }, [attentionCursor, attentionRevision, selectedAgentId, selectedConversationId])

  useEffect(() => {
    const controller = new AbortController()
    const consumeAttention = (event: Event) => {
      if (!controller.signal.aborted && isAttentionInvalidation((event as MessageEvent).data))
        setAttentionRevision((current) => current + 1)
    }
    const consumeNotification = (event: Event) => {
      try {
        const parsed: unknown = JSON.parse((event as MessageEvent).data)
        if (!isHarnessNotification(parsed)) return
        if (toastRepeatsVisibleChat(parsed, { chatActive: chatActiveRef.current,
          selectedConversationId: selectedConversationIdRef.current, pageVisible: document.visibilityState === 'visible' })) return
        setToasts((current) => current.some((item) => item.id === parsed.id)
          ? current
          : [...current.slice(-3), parsed])
        setArrivedToastId(parsed.id)
      } catch { /* Ignore an invalid transient event. */ }
    }
    // A conversation created, changed or deleted elsewhere (another tab or device, a command, a channel): the list
    // on screen follows without the reload that would reset the selection and the composer.
    const directory = createDirectoryRefresher(async (authoritative, isCurrent) => {
      const agentId = selectedAgentIdRef.current
      if (!agentId) return
      const listGeneration = conversationListGenerationRef.current
      // A failed background read changes nothing; the next change or reconnect reads again.
      const items = decodeConversations(await api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/conversations`,
        { signal: controller.signal }), agentId)
      if (!isCurrent() || controller.signal.aborted || selectedAgentIdRef.current !== agentId
          || conversationListGenerationRef.current !== listGeneration) return
      const keep = selectedConversationIdRef.current
      const { removed, changedProjects } = mergeConversationDirectory(conversationsRef.current, items, { authoritative, keep })
      setConversations((current) => mergeConversationDirectory(current, items, { authoritative, keep }).conversations)
      if (removed.length > 0) chatRef.current?.conversationsDeletedElsewhere(agentId, removed)
      if (changedProjects.length > 0) chatRef.current?.projectConversationsChangedElsewhere(changedProjects)
    })
    directoryRefreshRef.current = directory
    const consumeConversations = (event: Event) => {
      const change = decodeConversationDirectoryChange((event as MessageEvent).data)
      if (!change || controller.signal.aborted) return
      const step = conversationDirectoryStep(change, selectedAgentIdRef.current)
      if (step.kind === 'reread' || step.kind === 'remove') directoryChangedRef.current = true
      if (step.kind === 'reread') directory.request(step.authoritative)
      // A turn started elsewhere: the row moves up in the rail (ordered by newest turn) without a read.
      else if (step.kind === 'activity') setConversations((current) => stampConversationActivity(current, step.conversationId, step.at))
      else if (step.kind === 'remove') {
        // A read in flight may still list the deleted conversation.
        directory.supersede()
        chatRef.current?.conversationsDeletedElsewhere(selectedAgentIdRef.current!, [step.conversationId])
      }
    }
    // A channel message of a conversation recorded or scored (channelChatter.ts): the transcript showing it reads it.
    const consumeChatter = (event: Event) => {
      const change = decodeChannelChatterEvent((event as MessageEvent).data)
      if (change) chatRef.current?.channelChatterChanged(change)
    }
    let missed = false
    const stop = openReconnectingEventSource(
      sessionEventSource('/api/notifications/events/v2'),
      (events) => {
        events.addEventListener('attention-invalidated', consumeAttention)
        events.addEventListener('notification', consumeNotification)
        events.addEventListener('conversations-changed', consumeConversations)
        events.addEventListener('channel-chatter', consumeChatter)
      },
      () => {
        // Changes made while the stream was down, or before it first opened late, were not announced: reread once it is back.
        if (missed) { directory.request(true); chatRef.current?.channelChatterChanged(null) }
        missed = false
      },
      () => { missed = true },
    )
    return () => {
      controller.abort()
      directoryRefreshRef.current = null
      directory.stop()
      stop()
    }
  }, [])

  // This browser's push subscription is reconciled to the signed-in account at each sign-in.
  useEffect(() => { void reconcilePushDelivery(session.scope).catch(() => undefined) }, [session.scope])

  // Questions waiting for an answer and device calls waiting for an approval, together.
  const attentionNeeded = useMemo(() => attentionSummary(attentionPage), [attentionPage])
  // The tab, the history list and a screen reader's page announcement name the view; never anything private.
  useEffect(() => {
    document.title = `${attentionNeeded.count > 0 ? `(${attentionNeeded.count}) ` : ''}${workspaceViews[activeView].label} · Harness`
    return () => { document.title = 'Harness' }
  }, [attentionNeeded.count, activeView])
  const invalidateAttention = useCallback(() => setAttentionRevision((current) => current + 1), [])
  const attention = useMemo<AttentionView>(() => ({
    page: attentionPage, stale: attentionStale, cursor: attentionCursor,
    showPage: setAttentionCursor, retry: invalidateAttention,
  }), [attentionCursor, attentionPage, attentionStale, invalidateAttention])

  // Back and Forward restore the view, Settings section or Help topic. The first sync labels the existing entry.
  useEffect(() => {
    const hash = viewRouteHash(activeView, administrator ? settingsSection : null, helpTarget.topic)
    shownRouteRef.current = hash
    const synced = viewRouteSyncedRef.current
    viewRouteSyncedRef.current = true
    if (window.location.hash === hash) return
    const url = window.location.pathname + window.location.search + hash
    if (synced) window.history.pushState(null, '', url)
    else window.history.replaceState(window.history.state, '', url)
  }, [activeView, settingsSection, administrator, helpTarget.topic])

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

  // Directory changes can remove the current Chat agent or add the first one.
  // Browsing the independent Agents editor never changes this selection.
  useEffect(() => {
    if (loadingAgents || agents.some((agent) => agent.id === selectedAgentId)) return
    setSelectedAgentId(agents[0]?.id ?? null)
  }, [agents, loadingAgents, selectedAgentId])

  useEffect(() => {
    const loadGeneration = ++conversationListGenerationRef.current
    const pending = pendingUnsentNavigationRef.current
    const navigationGeneration = pending?.agentId === selectedAgentId ? pending.generation : null
    setDirectoryFailure(null)
    setReconciledConversationAgentId(null)
    setConversations([])
    setSelectedConversationId(null)
    chatRef.current?.resetConversationState()
    if (!selectedAgentId) {
      setLoadingConversations(false)
      return
    }

    const controller = new AbortController()
    setLoadingConversations(true)
    setChannelError('conversation', null)
    directoryChangedRef.current = false
    const agentId = selectedAgentId
    api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/conversations`, {
      signal: controller.signal,
    })
      .then((value) => {
        if (conversationListGenerationRef.current !== loadGeneration) return
        const items = decodeConversations(value, agentId)
        // This is a current, successful, complete directory receipt. Empty UI
        // state while navigating or after a failed read proves no deletion.
        chatRef.current?.confirmConversationDirectory(agentId, items)
        setConversations(items)
        // Announced while this read was out: it may have been answered before the change.
        if (directoryChangedRef.current) directoryRefreshRef.current?.request(true)
        setReconciledConversationAgentId(selectedAgentId)
        const pendingRequest = pendingUnsentNavigationRef.current
        const route = resolveUnsentNavigation(
          pendingRequest,
          { generation: loadGeneration, agentId: selectedAgentId, navigationGeneration },
          conversationListGenerationRef.current,
          items,
        )
        const matchingPendingLoad = unsentNavigationMatchesLoad(
          pendingRequest,
          { generation: loadGeneration, agentId: selectedAgentId, navigationGeneration },
          conversationListGenerationRef.current,
        )
        if (matchingPendingLoad && pendingRequest.createdProjectId !== undefined) {
          // Creation cannot be a scheduled job, a subagent or a conversation in
          // another project. Keep this route for a deliberate read-only retry.
          const created = items.find(item => item.id === pendingRequest.conversationId)
          if (!created || created.parentConversationId !== null || created.projectId !== pendingRequest.createdProjectId) {
            setDirectoryFailure({ agentId, missingCreation: true,
              message: 'The new conversation is missing from this list. Retry to look for it again or dismiss to continue.' })
            return
          }
        }
        if (matchingPendingLoad) pendingUnsentNavigationRef.current = null
        // A scheduled job's conversation is never in this list (Cron shows it): a notification or Needs input entry
        // naming one leads to that job's run history.
        const unlisted = [matchingPendingLoad ? pendingRequest?.conversationId : null,
          initialNotificationRouteRef.current?.agentId === agentId ? initialNotificationRouteRef.current.conversationId : null]
          .find((id) => id && !items.some((conversation) => conversation.id === id))
        if (unlisted) showCronRunHistory(agentId, unlisted)
        // A subagent child is shown inside its parent (subagentNavigation), in the parent's mode.
        const shown = (conversation: Conversation | undefined) => conversation ? subagentNavigation(items, conversation) : null
        const routed = route ? shown(items.find((conversation) => conversation.id === route.conversationId)) : null
        const target = routed && matchingPendingLoad && acceptsNavigationTarget(routed.conversation, pendingRequest.mode) ? routed : null
        const initialRoute = initialNotificationRouteRef.current
        const initialTarget = initialRoute?.agentId === selectedAgentId
          ? shown(items.find((conversation) => conversation.id === initialRoute.conversationId))
          : null
        const restored = initialWorkspaceNavigationRef.current
        const restoredConversationId = restored?.agentId === selectedAgentId ? restored.conversationId : null
        if (restored?.agentId === selectedAgentId) restored.conversationId = null
        // A restored conversation reopens only in the mode it was saved under.
        const restoredNavigation = restoredConversationId
          ? shown(items.find((conversation) => conversation.id === restoredConversationId)) : null
        const restoredTarget = restoredNavigation && conversationMode(restoredNavigation.conversation) === chatModeRef.current
          ? restoredNavigation : null
        const showTarget = (navigation: NonNullable<ReturnType<typeof shown>>) => {
          setSelectedConversationId(navigation.conversation.id)
          if (navigation.subagentConversationId)
            chatRef.current?.showSubagent(navigation.conversation.id, navigation.subagentConversationId)
        }
        // A linked or navigated-to conversation carries the UI into its own mode.
        if (initialTarget) {
          initialNotificationRouteRef.current = null
          window.history.replaceState(null, '', window.location.pathname + window.location.hash)
          setChatMode(conversationMode(initialTarget.conversation))
          showTarget(initialTarget)
        } else if (target) {
          setChatMode(conversationMode(target.conversation))
          showTarget(target)
          // A mode switch leaves the phone directory open. A direct destination
          // reveals the conversation only after the matching list has arrived.
          if (matchingPendingLoad && !pendingRequest.mode) chatRef.current?.revealConversation(pendingRequest.createdProjectId !== undefined ? target.conversation.id : undefined)
        } else if (restoredTarget) {
          showTarget(restoredTarget)
        } else if (!matchingPendingLoad || unlisted) {
          // An agent change without a target returns to where this agent last was; so does a target that is not a Chat
          // conversation (a scheduled job's, which Cron shows), instead of leaving Chat empty.
          setSelectedConversationId(rememberedConversationId(agentPlacesRef.current[agentId], items, chatModeRef.current)
            ?? defaultModeConversationId(items, chatModeRef.current))
        }
      })
      .catch((reason: Error) => {
        if (controller.signal.aborted || conversationListGenerationRef.current !== loadGeneration) return
        const received = pending === pendingUnsentNavigationRef.current && pending?.agentId === agentId && pending.createdProjectId !== undefined
        const action = received ? 'Conversation created. Retry to open it.' : 'Could not load conversations.'
        setDirectoryFailure({ agentId, message: `${action} ${reason.message}` })
      })
      .finally(() => !controller.signal.aborted && setLoadingConversations(false))

    return () => controller.abort()
  }, [selectedAgentId, conversationListRevision])

  function selectAgent(agentId: string) {
    if (agentId === selectedAgentId) return
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    setConversations([])
    setSelectedConversationId(null)
    chatRef.current?.resetConversationState()
    setSelectedAgentId(agentId)
  }

  function selectConversation(conversationId: string) {
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    if (directoryFailure?.missingCreation) setDirectoryFailure(null)
    const conversation = conversationsRef.current.find((item) => item.id === conversationId)
    const navigation = conversation ? subagentNavigation(conversationsRef.current, conversation) : null
    if (conversation && !navigation) return
    if (navigation) setChatMode(conversationMode(navigation.conversation))
    setSelectedConversationId(navigation?.conversation.id ?? conversationId)
    chatRef.current?.revealConversation()
    if (navigation?.subagentConversationId) chatRef.current?.showSubagent(navigation.conversation.id, navigation.subagentConversationId)
  }

  /** The Chat page mode switch: the left mode keeps its selection (recorded as it settled) and the
   * entered mode shows its own last selection, or its empty state. */
  function switchChatMode(mode: ChatMode) {
    if (mode === chatMode) return
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    if (directoryFailure?.missingCreation) setDirectoryFailure(null)
    const step = modeSwitchStep(modeSelections[mode], mode, {
      agentIds: agents.map((agent) => agent.id),
      agentId: selectedAgentId,
      reconciledAgentId: reconciledConversationAgentId,
      conversations,
    })
    setChatMode(mode)
    if (!step.navigate) {
      setSelectedConversationId(step.conversationId)
      return
    }
    pendingUnsentNavigationRef.current = {
      generation: ++unsentNavigationGenerationRef.current,
      agentId: step.agentId,
      conversationId: step.conversationId,
      mode,
    }
    setSelectedConversationId(null)
    if (step.agentId === selectedAgentId) {
      setConversationListRevision((current) => current + 1)
      return
    }
    setConversations([])
    chatRef.current?.resetConversationState()
    setSelectedAgentId(step.agentId)
  }

  function selectView(view: WorkspaceViewId, topic: HelpTopicId | null = null) {
    whenLeaveAllowed(view, () => {
      explicitNavigationGenerationRef.current += 1
      pendingUnsentNavigationRef.current = null
      if (directoryFailure?.missingCreation) setDirectoryFailure(null)
      setActiveView(view)
      if (view === 'help') setHelpTarget(current => ({ topic, revision: current.revision + 1 }))
      if (view === 'settings' && administrator) {
        settingsRef.current?.open()
        void loadProviders()
      }
    })
  }

  const openUnsentWork = (conversationId: string, agentId: string | null) => whenLeaveAllowed('chat', () => showUnsentWork(conversationId, agentId))
  function showUnsentWork(conversationId: string, agentId: string | null) {
    if (!agentId || !agents.some((agent) => agent.id === agentId)) return
    const route = safeUnsentRoute(
      { agentId, conversationId },
      agents,
      conversations,
      reconciledConversationAgentId,
    )
    if (route) {
      setActiveView('chat')
      selectConversation(route.conversationId)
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

  function showCronRunHistory(agentId: string, conversationId: string) {
    // The view changes only while this is still the latest navigation: one chosen meanwhile is not taken back.
    const navigation = explicitNavigationGenerationRef.current
    api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/cron-jobs`).then((value) => {
      const job = Array.isArray(value) ? value.find((item) => isRecord(item) && item.conversationId === conversationId) : null
      if (!isRecord(job) || typeof job.id !== 'string' || selectedAgentIdRef.current !== agentId
          || explicitNavigationGenerationRef.current !== navigation) return
      if (initialNotificationRouteRef.current?.conversationId === conversationId) initialNotificationRouteRef.current = null
      // Cron keeps its own choice of agent: the job's agent is the one to show.
      setCronAgentId(agentId)
      setCronHistory({ jobId: job.id, token: Date.now() })
      setActiveView('cron')
    }).catch(() => { /* Not a scheduled job's conversation, or unreadable: Chat stays as it is. */ })
  }

  // "Open run history" under a scheduled job's result in Chat: the job belongs to the agent whose conversation shows it.
  useEffect(() => {
    setCronHistoryOpener(async (jobId, jobAgentId) => {
      const agentId = jobAgentId ?? selectedAgentIdRef.current
      if (!agentId) return false
      const navigation = explicitNavigationGenerationRef.current
      try {
        const value = await api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/cron-jobs`)
        if (!Array.isArray(value) || !value.some((item) => isRecord(item) && item.id === jobId)) return false
        if (!jobAgentId && selectedAgentIdRef.current !== agentId || explicitNavigationGenerationRef.current !== navigation) return true
        setCronAgentId(agentId)
        setCronHistory({ jobId, token: Date.now() })
        setActiveView('cron')
        return true
      } catch {
        return false
      }
    })
    return () => setCronHistoryOpener(null)
  }, [])

  const openChannelConversation = (agentId: string, conversationId: string) => whenLeaveAllowed('chat', () => showChannelConversation(agentId, conversationId))
  function showChannelConversation(agentId: string, conversationId: string) {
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

  /** Settings → Rules, showing only the rules that apply to one project. */
  function openProjectRules(project: { id: string; name: string }) {
    whenLeaveAllowed('settings', () => {
      selectView('settings')
      settingsRef.current?.openProjectRules(project)
    })
  }

  /** Settings → Connections, where Managed HTTPS and the companion hostname live. */
  function openConnections() {
    whenLeaveAllowed('settings', () => {
      selectView('settings')
      settingsRef.current?.openSection('connections')
    })
  }

  /** Where a setup hint (chatSetup.ts) sends the person. */
  const openSetup = useStableCallback((target: ChatSetupTarget) => {
    if (target === 'connections') {
      openConnections()
    } else if (target === 'account') {
      // Providers is where an account chooses its own default or signs in to Codex or Claude Code.
      whenLeaveAllowed('account', () => openAccountPanel('providers'))
    } else selectView(target)
  })
  // Account → Providers changed what this account can chat with (a default, a configuration, a sign-in): the pickers
  // read the visible list again, and the system status is read again too. Not through the list's change (the effect
  // below): that follows the list's content, which a sign-in or Check now does not change although the status does.
  const accountProvidersChanged = useStableCallback(() => {
    void loadVisibleProviders()
    refreshProviderStatus()
  })
  // What a conversation still needs before it can start (no provider, none chosen, no agent); null once it can.
  const chatProviderCount = useMemo(() => providers.filter(provider => isEnabledChatProvider(provider, providerPlugins)).length,
    [providers, providerPlugins])
  const chatSetup = chatSetupNeed({
    noChatProvider: providerStatus === null ? null : providerStatus.notConfigured === true,
    providersLoaded,
    chatProviderCount,
    agentsLoaded: !loadingAgents && !agentsLoadFailed,
    agentCount: agents.length,
  })
  // The provider may have been added, chosen or signed in to in another view (Settings, Account) or by someone else:
  // each return to Chat while a provider hint shows reads again, so the hint leaves without a reload. A change of the
  // provider list rereads the status too, in either direction (the default was removed, or the first one was added).
  // A reread that returns the same list (each entry to Settings reads it) is no change.
  const providerHintShown = chatSetup === 'provider' || chatSetup === 'provider-choice'
  const providerListKey = useMemo(() => JSON.stringify(providers), [providers])
  const providerListReadsRef = useRef(0)
  useEffect(() => {
    if (!providersLoaded) return
    providerListReadsRef.current += 1
    // The first list arrives beside the bootstrap's own status read.
    if (providerListReadsRef.current > 1) refreshProviderStatus()
  }, [providerListKey, providersLoaded, refreshProviderStatus])
  useEffect(() => {
    if (activeView !== 'chat' || !providerHintShown) return
    refreshProviderStatus()
    void loadVisibleProviders().catch(() => undefined)
  }, [activeView])

  function removeOrphanedUnsentWork(conversationId: string) {
    setEditingTurn(current => current?.conversationId === conversationId ? null : current)
    setEditingQueuedTurn(current => current?.conversationId === conversationId ? null : current)
    chatRef.current?.discardPendingAttachments(conversationId)
    setComposerDrafts((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, drafts: current }, [conversationId],
    ).drafts)
    setQueuedTurnsByConversation((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, queues: current }, [conversationId],
    ).queues)
    setComposerConversations((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, conversations: current }, [conversationId],
    ).conversations)
    setComposerSkills((current) => removeConversationsFromComposerSession(
      { ...composerSessionRef.current, skills: current }, [conversationId],
    ).skills ?? {})
  }

  const rememberWikiPage = useCallback((agentId: string, pageId: string) =>
    setAgentPlaces((current) => rememberAgentPlace(current, agentId, 'wikiPage', pageId)), [])
  const stableLoadProviders = useStableCallback((signal?: AbortSignal) => loadProviders(signal))
  const stableSelectView = useStableCallback(selectView)
  useEffect(() => {
    const restoreRoutedView = () => {
      const route = routeFromHash(window.location.hash)
      if (!route) return
      const section = route.settingsSection
      whenLeaveAllowed(route.view, () => {
        stableSelectView(route.view, route.helpTopic)
        // Settings asks about its own unsaved section form; while it does, the address stays on the section shown.
        if (section && settingsRef.current?.openSection(section) === false) restoreShownRoute()
      })
    }
    window.addEventListener('popstate', restoreRoutedView)
    return () => window.removeEventListener('popstate', restoreRoutedView)
  }, [stableSelectView, whenLeaveAllowed])
  const stableSelectAgent = useStableCallback(selectAgent)
  const stableSelectConversation = useStableCallback(selectConversation)
  const stableSwitchChatMode = useStableCallback(switchChatMode)
  const stableOpenChannelConversation = useStableCallback(openChannelConversation)
  const stableOpenUnsentWork = useStableCallback(openUnsentWork)
  const stableOpenProjectRules = useStableCallback(openProjectRules)
  // Each request reopens Memory status, also when the view already shows that agent's Wiki.
  const [wikiStatusRequest, setWikiStatusRequest] = useState(0)
  const stableOpenMemoryStatus = useStableCallback((agentId: string) => whenLeaveAllowed('memory-wiki', () => {
    setWikiAgentId(agentId)
    setWikiStatusRequest((value) => value + 1)
    setActiveView('memory-wiki')
  }))
  const stableOpenHttpsSettings = useStableCallback(openConnections)
  // Devices → Used by: a conversation set to a device opens in Chat, as a notification's does.
  const stableOpenDeviceConversation = useStableCallback(openChannelConversation)
  const stableRemoveOrphanedUnsentWork = useStableCallback(removeOrphanedUnsentWork)
  const reloadConversation = useCallback(() => chatRef.current?.reloadConversation(), [])
  const openAgents = useCallback(() => stableSelectView('agents'), [stableSelectView])

  // "Go to" (CommandPalette): Ctrl+K / ⌘K or the header button. A terminal keeps the key (Ctrl+K is readline's),
  // and it does not open over another dialog.
  const [paletteOpen, setPaletteOpen] = useState(false)
  const openPalette = useCallback(() => setPaletteOpen(true), [])
  const closePalette = useCallback(() => setPaletteOpen(false), [])
  useEffect(() => {
    const preload = window.setTimeout(() => { void loadCommandPalette().catch(() => {}) }, 3000)
    return () => window.clearTimeout(preload)
  }, [])
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.isComposing || !isPaletteShortcut(event, applePlatform) || (event.target instanceof Element && event.target.closest('.xterm'))) return
      const dialog = document.querySelector('dialog[open]')
      if (dialog && !dialog.classList.contains('command-palette')) return
      event.preventDefault()
      if (!event.repeat) setPaletteOpen((open) => !open)
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [])
  const paletteDestinations = useMemo((): PaletteDestination[] => {
    if (!paletteOpen) return []
    // Every entry that ends in a view goes through the one question about leaving, as a whole. Once the dialog has
    // returned focus to its opener, focus follows the navigation to the workspace.
    const to = (view: WorkspaceViewId, run: () => void) => () => whenLeaveAllowed(view, () => {
      run()
      window.requestAnimationFrame(() => document.getElementById('workspace')?.focus())
    })
    return [
      ...views.map((view): PaletteDestination => ({ id: `view:${view}`, group: 'Views', label: workspaceViews[view].label, keywords: workspaceViews[view].keywords, icon: workspaceViewIcons[view],
        run: to(view, () => {
          stableSelectView(view)
          if (view === 'chat') stableSwitchChatMode('conversation')
        }) })),
      { id: 'mode:coding', group: 'Views', label: 'Coding', keywords: 'code projects repository git terminal', icon: 'code',
        run: to('chat', () => { stableSelectView('chat'); stableSwitchChatMode('coding'); chatRef.current?.revealConversation() }) },
      ...(selectedAgent && !chatSetup && !loadingConversations && !directoryError && !agentMutations.has(selectedAgent.id) ? [{ id: 'action:new-conversation', group: 'Actions' as const, label: 'New conversation', detail: selectedAgent.name, keywords: 'chat start create',
        run: to('chat', () => { stableSelectView('chat'); chatRef.current?.newConversation() }) }] : []),
      ...(cronAgent && chatProviderCount > 0 ? [{ id: 'action:add-cron-job', group: 'Actions' as const, label: 'Add cron job', detail: cronAgent.name, keywords: 'schedule create new',
        run: to('cron', () => { setCronCreateRequested(true); stableSelectView('cron') }) }] : []),
      ...(selectedAgent && activeView !== 'memory-wiki' ? [{ id: 'action:memory-status', group: 'Actions' as const, label: 'Memory status', detail: selectedAgent.name,
        icon: workspaceViewIcons['memory-wiki'], keywords: 'dreaming upkeep maintenance pending requests',
        run: to('memory-wiki', () => stableOpenMemoryStatus(selectedAgent.id)) }] : []),
      ...conversations.filter((conversation) => conversation.parentConversationId === null).map((conversation): PaletteDestination => ({
        id: `conversation:${conversation.id}`, group: 'Conversations', label: conversation.title, detail: selectedAgent?.name ?? '',
        keywords: conversation.projectId ? 'coding' : 'chat',
        run: to('chat', () => { stableSelectView('chat'); stableSelectConversation(conversation.id) }),
      })),
      ...agents.map((agent): PaletteDestination => ({ id: `agent:${agent.id}`, group: 'Agents', label: agent.name, detail: agent.id === selectedAgentId ? 'Current agent' : 'Switch Chat to this agent',
        run: to('chat', () => { stableSelectView('chat'); stableSelectAgent(agent.id) }) })),
      ...(administrator ? settingsPaletteSections.map(({ section, label, keywords }): PaletteDestination => ({ id: `settings:${section}`, group: 'Settings', label, detail: 'Settings', keywords,
        run: to('settings', () => { stableSelectView('settings'); settingsRef.current?.openSection(section) }) })) : []),
      ...visibleAccountPanels(administrator).map(({ id, label, keywords }): PaletteDestination => ({
        id: `account:${id}`, group: 'Account', label, keywords, detail: 'Account',
        run: to('account', () => openAccountPanel(id)),
      })),
      ...helpTopics.map((topic): PaletteDestination => ({
        id: `help:${topic.id}`, group: 'Help',
        label: topic.id === 'help-keyboard' ? 'Keyboard shortcuts' : topic.title,
        detail: topic.summary, searchOnly: topic.id !== 'help-keyboard',
        keywords: `help ${'keywords' in topic ? topic.keywords : ''}`,
        run: () => stableSelectView('help', topic.id),
      })),
    ]
  }, [paletteOpen, views, activeView, conversations, agents, selectedAgent, cronAgent, selectedAgentId, administrator, chatProviderCount, chatSetup, loadingConversations, directoryError, agentMutations, stableSelectView, stableSelectConversation, stableSelectAgent, stableOpenMemoryStatus, stableSwitchChatMode, whenLeaveAllowed])
  // Titles of every agent's conversations, from the server; the palette adds what the current agent's list lacks.
  const searchPaletteConversations = useCallback(async (text: string, signal: AbortSignal): Promise<PaletteDestination[]> =>
    decodeConversationSearch(await api<unknown>(conversationSearchPath(text), { signal })).map((hit) => ({
      id: `conversation:${hit.id}`, group: 'Conversations', label: hit.title, detail: hit.agentName, keywords: hit.projectId ? 'coding' : 'chat',
      run: () => whenLeaveAllowed('chat', () => {
        stableOpenChannelConversation(hit.agentId, hit.id)
        window.requestAnimationFrame(() => document.getElementById('workspace')?.focus())
      }),
    })), [stableOpenChannelConversation, whenLeaveAllowed])
  const dismissToast = useCallback((id: number) => setToasts(current => current.filter(item => item.id !== id)), [])
  const openToast = useStableCallback((notification: HarnessNotification) => {
    whenLeaveAllowed('chat', () => {
      showChannelConversation(notification.agentId, notification.conversationId)
      dismissToast(notification.id)
      document.getElementById('workspace')?.focus()
    })
  })
  const controls = useMemo<WorkspaceControls>(() => ({
    selectedAgentIdRef, selectedConversationIdRef, agentsRef, conversationsRef, composerSessionRef,
    explicitNavigationGenerationRef, pendingUnsentNavigationRef, unsentNavigationGenerationRef,
    setAgents, setSelectedAgentId, setConversations, setSelectedConversationId, setConversationListRevision,
    setComposerDrafts, setQueuedTurnsByConversation, setComposerConversations, setComposerSkills, setEditingQueuedTurn, setEditingTurn, invalidateAttention, setPendingAttachmentWork,
    setProviderStatus, setRuntimeSettings, setChannelError, acknowledgeContextControlChange,
    tryAcquireAgentMutation, releaseAgentMutation,
    agentMutationsRef, selectView: stableSelectView, selectAgent: stableSelectAgent,
    selectConversation: stableSelectConversation, openChannelConversation: stableOpenChannelConversation,
    resetConversationState: () => chatRef.current?.resetConversationState(),
    setContextEstimate: (value: null) => chatRef.current?.setContextEstimate(value),
    openProjectRules: administrator ? stableOpenProjectRules : null,
    openMemoryStatus: stableOpenMemoryStatus,
  }), [administrator, acknowledgeContextControlChange, invalidateAttention, releaseAgentMutation, setChannelError, stableOpenChannelConversation,
    stableOpenMemoryStatus, stableOpenProjectRules, stableSelectAgent, stableSelectConversation, stableSelectView, tryAcquireAgentMutation])

  return (
    <SessionDraftContext value={registerSessionDraft}>
    <FeedbackProvider administrator={administrator}>
    <LeaveGuardContext value={registerLeaveGuard}>
    <MediaViewerProvider view={activeView === 'chat' ? `chat/${selectedConversationId}` : activeView}>
    <div className="app-shell">
      <a className="skip-link" href="#workspace">Skip to workspace</a>
      {activeView === 'chat' && conversations.some((conversation) => conversation.id === selectedConversationId) &&
        // The transcript can hold hundreds of controls before the composer.
        <a className="skip-link" href="#message" onClick={skipToComposer}>Skip to message composer</a>}
      <ShellHeader
        activeView={activeView}
        apiStatus={apiStatus}
        currentUser={currentUser}
        databaseStatus={databaseStatus}
        attention={attentionNeeded}
        providerOutages={providerOutages}
        providerStatus={providerStatus}
        providers={providers}
        setup={chatSetup}
        administrator={administrator}
        openSetup={openSetup}
        refreshProviderOutages={refreshProviderOutages}
        refreshProviderStatus={refreshProviderStatus}
        selectView={stableSelectView}
        openPalette={openPalette}
        paletteShortcut={paletteShortcutLabel(applePlatform)}
        views={views}
      />
      {leaveDialog}
      {paletteOpen && <LazyView label="Go to" wrap={(content) => <Dialog onClose={closePalette} size="small" title="Go to">{content}</Dialog>}>
        <CommandPalette destinations={paletteDestinations} onClose={closePalette} searchConversations={searchPaletteConversations} shortcut={paletteShortcutLabel(applePlatform)} />
      </LazyView>}
      <div aria-atomic="true" aria-live="polite" className="visually-hidden">
        {arrivedToastCopy ? `${arrivedToastCopy.title}. ${arrivedToastCopy.body}` : ''}
      </div>

      <main id="workspace" tabIndex={-1}>
      <NotificationToasts dismiss={dismissToast} openToast={openToast} toasts={toasts} />
      <ShellErrors
        bootstrapError={bootstrapError}
        retryAgents={retryAgents}
        directoryError={activeView === 'chat' ? directoryError : null}
        dismissMissingCreation={directoryFailure?.missingCreation ? dismissMissingCreation : null}
        retryDirectory={retryDirectory}
        composerStorageWarning={composerStorageWarning}
        conversationError={conversationError}
        conversationErrorReloadable={Boolean(selectedConversationId && errors.conversation?.scope?.conversationId === selectedConversationId)}
        mutationError={mutationError}
        reloadConversation={reloadConversation}
      />
      <RootTransitionBanner />
      <UnsentWorkNavigation
        agents={agents}
        openUnsentWork={stableOpenUnsentWork}
        reconciledConversationAgentId={reconciledConversationAgentId}
        removeOrphanedUnsentWork={stableRemoveOrphanedUnsentWork}
        unsentWork={unsentWork}
      />

      {renderWorkspaceView(activeView, {
        'skill-library': () => <LazyView label="Skill Library"><SkillLibraryView onContextChange={acknowledgeContextControlChange} /></LazyView>,
        cron: () => (
          <LazyView label="Cron">
            <CronJobsView
              keptCronDrafts={keptCronDrafts}
              administrator={administrator}
              agent={cronAgent}
              agents={agents}
              agentsLoadFailed={agentsLoadFailed}
              loadingAgents={loadingAgents}
              onOpenAgents={openAgents}
              openSetup={openSetup}
              onSelectAgent={setCronAgentId}
              providerPlugins={providerPlugins}
              providers={providers}
              request={api}
              onHistoryShown={clearCronHistory}
              createRequested={cronCreateRequested}
              onCreateHandled={clearCronCreateRequest}
              showHistory={cronHistory}
            />
          </LazyView>
        ),
        help: () => <LazyView label="Help"><HelpView administrator={administrator} topic={helpTarget.topic}
          revision={helpTarget.revision} open={topic => stableSelectView('help', topic)} /></LazyView>,
        usage: () => <LazyView label="Usage"><UsageView administrator={administrator} /></LazyView>,
        devices: () => <LazyView label="Devices"><DevicesView openConversation={stableOpenDeviceConversation} openHttpsSettings={administrator ? stableOpenHttpsSettings : null} /></LazyView>,
        // Rendered by their always-mounted owners below.
        chat: () => null,
        account: () => null,
        agents: () => null,
        'memory-wiki': () => null,
        'channel-bindings': () => administrator ? null : <RoleDeniedView view="channel-bindings" />,
        settings: () => administrator ? null : <RoleDeniedView view="settings" />,
      })}
      <ChatWorkspace
        active={activeView === 'chat'}
        agentMutations={agentMutations}
        agents={agents}
        chatMode={chatMode}
        composerDrafts={composerDrafts}
        composerSession={composerSession}
        contextControlRevision={contextControlRevision}
        controls={controls}
        conversations={conversations}
        editingQueuedTurn={editingQueuedTurn}
        agentsLoadFailed={agentsLoadFailed}
        loadingAgents={loadingAgents}
        loadingConversations={loadingConversations}
        directoryStatus={directoryError === null ? 'ready' : directoryFailure?.missingCreation ? 'missing-creation' : 'unavailable'}
        setup={chatSetup}
        administrator={administrator}
        openSetup={openSetup}
        attention={attention}
        providerPlugins={providerPlugins}
        providers={providers}
        queuedTurnsByConversation={queuedTurnsByConversation}
        ref={chatRef}
        contextSettings={contextSettings}
        selectedAgent={selectedAgent}
        selectedAgentId={selectedAgentId}
        selectedConversationId={selectedConversationId}
        switchChatMode={stableSwitchChatMode}
      />
      <AgentsWorkspace
        active={activeView === 'agents'}
        agentMutations={agentMutations}
        agents={agents}
        composerSession={composerSession}
        controls={controls}
        conversations={conversations}
        agentsLoadFailed={agentsLoadFailed}
        loadingAgents={loadingAgents}
        pendingAttachmentWork={pendingAttachmentWork}
        providerPlugins={providerPlugins}
        providers={providers}
      />
      <MemoryWikiWorkspace
        active={activeView === 'memory-wiki'}
        agentPlacesRef={agentPlacesRef}
        agents={agents}
        chatAgentId={selectedAgentId}
        agentsLoadFailed={agentsLoadFailed}
        loadingAgents={loadingAgents}
        openConversation={stableOpenChannelConversation}
        rememberWikiPage={rememberWikiPage}
        setWikiAgentId={setWikiAgentId}
        statusRequest={wikiStatusRequest}
        wikiAgentId={wikiAgentId}
      />
      {/* Mounted at its first visit, then kept for the session so a native sign-in survives other views. */}
      {accountVisited && <div className="retained-workspace" hidden={activeView !== 'account'}>
        <LazyView label="Account"><AccountView active={activeView === 'account'} onProvidersChanged={accountProvidersChanged} signOutWarning={signOutWarning} /></LazyView>
      </div>}
      {administrator && (
        <SettingsWorkspace
          active={activeView === 'settings'}
          channelBindingsActive={activeView === 'channel-bindings'}
          agents={agents}
          agentListState={loadingAgents ? 'loading' : agentsLoadFailed ? 'failed' : 'ready'}
          controls={controls}
          loadProviders={stableLoadProviders}
          providerError={providerError}
          providerLoadGenerationRef={sharedProviderLoadGenerationRef}
          providerPlugins={providerPlugins}
          providerStatus={providerStatus}
          providers={sharedProviders}
          unavailableDefaultRoles={unavailableDefaultRoles}
          providerOutages={providerOutages}
          refreshProviderOutages={refreshProviderOutages}
          providersLoading={sharedProvidersLoading}
          providersReadFailed={sharedProvidersReadFailed}
          ref={settingsRef}
          runtimeSettings={runtimeSettings}
          selectedSettingsProviderId={selectedSettingsProviderId}
          selectedSettingsProviderIdRef={selectedSettingsProviderIdRef}
          setProviderError={setProviderError}
          setProvidersLoading={setSharedProvidersLoading}
          setSelectedSettingsProviderId={setSelectedSettingsProviderId}
          setSettingsRegistry={setSettingsRegistry}
          setSettingsSection={setSettingsSection}
          settingsRegistry={settingsRegistry}
          settingsSection={settingsSection}
        />
      )}
      </main>
    </div>
    </MediaViewerProvider>
    </LeaveGuardContext>
    </FeedbackProvider>
    </SessionDraftContext>
  )
}
