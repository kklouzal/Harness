import { FormEvent, KeyboardEvent, useEffect, useLayoutEffect, useRef, useState } from 'react'
import {
  applyAssistantDelta,
  reconcilePartialAssistant,
  type AssistantDelta,
  type PartialAssistant,
} from './assistantDelta.ts'
import {
  applyChatScrollLayout,
  createChatScrollState,
  layoutChatScroll,
  updateChatScrollFromUser,
} from './chatScroll.ts'
import {
  appendQueuedTurn,
  composerActionLabel,
  dispatchableHead,
  removeDispatchedHead,
  removeLocalQueuedTurn,
  queuedTurnPreview,
  shouldWaitForTerminalAfterConflict,
  updateQueuedTurn,
  type QueuedTurn,
} from './composerQueue.ts'
import { composerDraft, removeComposerDraft, setComposerDraft } from './composerDrafts.ts'
import {
  COMPOSER_SESSION_KEY,
  createQueueItemId,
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
  contextEstimateDurableSubjectMatches,
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  contextEstimateText,
  normalizeCandidateMessage,
  type ContextEstimate,
  type ContextEstimateIdentity,
} from './contextEstimate.ts'
import { createdConversationNavigation } from './conversationCreation.ts'
import { MessageBody } from './messageBody.ts'
import {
  conversationUsageRefreshKey,
  formatConversationUsage,
  usageDisplayIdentityMatches,
  usageRequestIdentityMatches,
  type ConversationUsage,
  type UsageRequestIdentity,
} from './runUsage.ts'
import { conciseTerminalRunStatus } from './runStatus.ts'
import {
  acquireRequest,
  conversationSelectionMatches,
  emptyErrors,
  initialConversationLoad,
  isConversationState,
  reconcileConversationResource,
  releaseRequest,
  relevantError,
  setErrorChannel,
  shouldSubmitComposerKey,
  transitionConversationLoad,
  type ErrorChannel,
  type ErrorChannels,
  type ErrorScope,
  type RequestGuard,
} from './appState.ts'

type Health = 'checking' | 'ready' | 'unavailable'
type ProviderStatus = {
  provider: string
  model: string
  status: 'reachable' | 'unavailable'
  contextMaximum: number | null
  contextCapabilityStatus: string
  exactPromptCountingStatus: string
}
type CurrentUser = { id: string; displayName: string }
type Agent = { id: string; ownerUserId: string; name: string; systemPrompt: string }
type Conversation = { id: string; ownerUserId: string; agentId: string; title: string }
type Message = { id: string; conversationId: string; runId: string | null; role: 'user' | 'assistant'; content: string; createdAt: string }
type Run = {
  id: string
  ownerUserId: string
  conversationId: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
  promptTokens: number | null
  completionTokens: number | null
  totalTokens: number | null
}
type Turn = { message: Message; run: Run }
type ToolExecution = {
  id: string
  runId: string
  sequence: number
  providerCallId: string
  command: string | null
  status: 'running' | 'succeeded' | 'failed' | 'timed_out' | 'malformed_arguments' | 'execution_failed'
  stdout: string
  stderr: string
  error: string | null
  exitCode: number | null
  startedAt: string
  completedAt: string | null
}
type ConversationState = {
  conversationId: string
  messages: Message[]
  runs: Run[]
  toolExecutions: ToolExecution[]
}

class ApiError extends Error {
  constructor(message: string, readonly status: number) {
    super(message)
  }
}

async function api<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(path, init)
  if (!response.ok) {
    let detail = `${response.status} ${response.statusText}`
    try {
      const body = (await response.json()) as { error?: unknown }
      if (typeof body.error === 'string') detail = body.error
    } catch {
      // Keep the HTTP status when the response has no JSON body.
    }
    throw new ApiError(detail, response.status)
  }
  if (response.status === 204) return undefined as T
  return response.json() as Promise<T>
}

const jsonRequest = (body: unknown, method = 'POST'): RequestInit => ({
  method,
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body),
})

function mergeOrdered<T extends { id: string; createdAt: string }>(current: T[], updates: T[]): T[] {
  const merged = new Map(current.map((item) => [item.id, item]))
  for (const item of updates) merged.set(item.id, item)
  return [...merged.values()].sort(
    (left, right) => left.createdAt.localeCompare(right.createdAt) || left.id.localeCompare(right.id),
  )
}

export function App() {
  const recoveredComposerSession = useRef<ReturnType<typeof decodeComposerSession> | null>(null)
  const composerRecoveryFailedRef = useRef(false)
  if (recoveredComposerSession.current === null) {
    try {
      recoveredComposerSession.current = recoverComposerSession(sessionStorage)
    } catch {
      composerRecoveryFailedRef.current = true
      recoveredComposerSession.current = decodeComposerSession(null)
    }
  }
  const [apiStatus, setApiStatus] = useState<Health>('checking')
  const [databaseStatus, setDatabaseStatus] = useState<Health>('checking')
  const [providerStatus, setProviderStatus] = useState<ProviderStatus | null>(null)
  const [currentUser, setCurrentUser] = useState<CurrentUser | null>(null)
  const [agents, setAgents] = useState<Agent[]>([])
  const [activeView, setActiveView] = useState<'chat' | 'agents'>('chat')
  const [selectedAgentId, setSelectedAgentId] = useState<string | null>(null)
  const [conversations, setConversations] = useState<Conversation[]>([])
  const [selectedConversationId, setSelectedConversationId] = useState<string | null>(null)
  const [messages, setMessages] = useState<Message[]>([])
  const [runs, setRuns] = useState<Run[]>([])
  const [toolExecutions, setToolExecutions] = useState<ToolExecution[]>([])
  const [conversationUsage, setConversationUsage] = useState<ConversationUsage | null>(null)
  const [conversationUsageStatus, setConversationUsageStatus] = useState<'idle' | 'loading' | 'ready' | 'error'>('idle')
  const [acceptedUsageIdentity, setAcceptedUsageIdentity] = useState<UsageRequestIdentity | null>(null)
  const usageRequestSequenceRef = useRef(0)
  const usageRequestIdentityRef = useRef<UsageRequestIdentity | null>(null)
  const [partialAssistant, setPartialAssistant] = useState<PartialAssistant | null>(null)
  const [startingRun, setStartingRun] = useState(false)
  const [queuedTurnsByConversation, setQueuedTurnsByConversation] = useState<Record<string, QueuedTurn[]>>(
    () => recoveredComposerSession.current!.queues,
  )
  const [composerConversations, setComposerConversations] = useState(
    () => recoveredComposerSession.current!.conversations,
  )
  const [composerStorageWarning, setComposerStorageWarning] = useState<string | null>(
    () => composerRecoveryFailedRef.current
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
  const [agentName, setAgentName] = useState('')
  const [systemPrompt, setSystemPrompt] = useState('')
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
  const [conversationEditStatus, setConversationEditStatus] = useState<string | null>(null)
  const [composerDrafts, setComposerDrafts] = useState<Record<string, string>>(
    () => recoveredComposerSession.current!.drafts,
  )
  const [contextEstimate, setContextEstimate] = useState<ContextEstimate | null>(null)
  const [contextEstimateStatus, setContextEstimateStatus] = useState<'idle' | 'loading' | 'ready' | 'unavailable'>('idle')
  const [contextEstimateStatusIdentity, setContextEstimateStatusIdentity] = useState<ContextEstimateIdentity | null>(null)
  const contextEstimateSequenceRef = useRef(0)
  const contextEstimateIdentityRef = useRef<ContextEstimateIdentity | null>(null)
  const [loadingAgents, setLoadingAgents] = useState(true)
  const [loadingConversations, setLoadingConversations] = useState(false)
  const [loadingMessages, setLoadingMessages] = useState(false)
  const [conversationReload, setConversationReload] = useState(0)
  const [errors, setErrors] = useState<ErrorChannels>(emptyErrors)
  const conversationReloadingRef = useRef(false)
  const conversationLifecycleRef = useRef(0)
  const selectedConversationIdRef = useRef(selectedConversationId)
  selectedConversationIdRef.current = selectedConversationId
  const selectedAgentIdRef = useRef(selectedAgentId)
  selectedAgentIdRef.current = selectedAgentId
  const explicitNavigationGenerationRef = useRef(0)
  const conversationSelectionVersionRef = useRef(0)
  const messagesRef = useRef<HTMLDivElement>(null)
  const messagesContentRef = useRef<HTMLDivElement>(null)
  const chatScrollStateRef = useRef(createChatScrollState())
  const chatScrollKeyRef = useRef('')
  chatScrollKeyRef.current = `${selectedConversationId ?? 'none'}:${conversationReload}`
  const composerSession = normalizeComposerSession({
    drafts: composerDrafts,
    queues: queuedTurnsByConversation,
    conversations: composerConversations,
  }, conversations)
  const composerSessionFingerprint = encodeComposerSession(composerSession)
  const composerSessionRef = useRef<ComposerSessionState>(composerSession)
  composerSessionRef.current = composerSession

  const selectedAgent = agents.find((agent) => agent.id === selectedAgentId) ?? null
  const newConversationAgent = agents.find((agent) => agent.id === newConversationAgentId) ?? null
  const selectedConversation =
    conversations.find((conversation) => conversation.id === selectedConversationId) ?? null
  const activeRun = runs.find((run) => run.status === 'queued' || run.status === 'running') ?? null
  const latestRun = runs.length > 0 ? runs[runs.length - 1] : null
  const visiblePartialAssistant = reconcilePartialAssistant(partialAssistant, messages, runs)
  const queuedTurns = selectedConversationId
    ? queuedTurnsByConversation[selectedConversationId] ?? []
    : []
  const messageContent = composerDraft(composerDrafts, selectedConversationId)
  const durableContextRevision = `${messages.map((message) => message.id).join(',')}|${runs.map((run) => `${run.id}:${run.status}`).join(',')}`
  const usageRefreshKey = conversationUsageRefreshKey(runs)
  const usageDisplayIsCurrent = usageDisplayIdentityMatches(acceptedUsageIdentity,
    selectedAgentId && selectedConversationId
      ? { agentId: selectedAgentId, conversationId: selectedConversationId, reload: conversationReload, refreshKey: usageRefreshKey }
      : null)
  const normalizedCandidateMessage = normalizeCandidateMessage(messageContent)
  const contextEstimateStatusIsCurrent = contextEstimateSubjectMatches(
    contextEstimateStatusIdentity,
    selectedConversationId,
    normalizedCandidateMessage,
    durableContextRevision,
  )
  const contextEstimateDurableIsCurrent = contextEstimateDurableSubjectMatches(
    contextEstimateStatusIdentity,
    selectedConversationId,
    durableContextRevision,
  )
  const exactEstimateReadyForCurrentDraft = queuedTurns.length === 0 &&
    contextEstimateStatusIsCurrent && contextEstimateStatus === 'ready'
  const messageLabel = candidateMessageLabel(
    normalizedCandidateMessage !== null,
    exactEstimateReadyForCurrentDraft,
    contextEstimate,
  )
  const conciseLatestRunStatus = latestRun
    ? conciseTerminalRunStatus(latestRun.status, latestRun.error)
    : null
  const failedQueuedTurn = queuedTurns[0]?.phase === 'failed' ? queuedTurns[0] : null
  const selectedAgentMutating = selectedAgent ? agentMutations.has(selectedAgent.id) : false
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
    error === null ? null : { message: error, scope },
  ))

  useEffect(() => {
    try {
      sessionStorage.setItem(COMPOSER_SESSION_KEY, composerSessionFingerprint)
      setComposerStorageWarning(null)
    } catch {
      setComposerStorageWarning('Same-tab reload recovery is unavailable because browser session storage could not be updated. Keep this tab open; composing and sending still work.')
    }
  }, [composerSessionFingerprint])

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

  const syncMessagesScroll = () => {
    const element = messagesRef.current
    if (!element) return
    const layout = layoutChatScroll(chatScrollStateRef.current, chatScrollKeyRef.current, element)
    chatScrollStateRef.current = applyChatScrollLayout(layout, element)
  }

  useLayoutEffect(syncMessagesScroll)

  useLayoutEffect(() => {
    if (activeView !== 'chat') return
    const content = messagesContentRef.current
    if (!content) return
    const observer = new ResizeObserver(syncMessagesScroll)
    observer.observe(content)
    return () => observer.disconnect()
  }, [activeView])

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
    setNewConversationAgentId((current) => {
      if (selectedAgentId && agents.some((agent) => agent.id === selectedAgentId)) return selectedAgentId
      if (current && agents.some((agent) => agent.id === current)) return current
      return agents[0]?.id ?? ''
    })
  }, [agents, selectedAgentId])

  useEffect(() => {
    conversationSelectionVersionRef.current += 1
    const conversation = conversations.find((item) => item.id === selectedConversationId)
    setEditConversationTitle(conversation?.title ?? '')
    setConversationEditStatus(null)
  }, [selectedAgentId, selectedConversationId])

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
          provider: 'llama.cpp',
          model: 'unavailable',
          status: 'unavailable',
          contextMaximum: null,
          contextCapabilityStatus: 'unavailable',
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
        if (items.length > 0) setSelectedAgentId(items[0].id)
      })
      .catch((reason: Error) => !controller.signal.aborted &&
        setChannelError('bootstrap', reason.message))
      .finally(() => !controller.signal.aborted && setLoadingAgents(false))

    return () => controller.abort()
  }, [])

  useEffect(() => {
    const loadGeneration = ++conversationListGenerationRef.current
    const pending = pendingUnsentNavigationRef.current
    const navigationGeneration = pending?.agentId === selectedAgentId ? pending.generation : null
    setReconciledConversationAgentId(null)
    setConversations([])
    setSelectedConversationId(null)
    setMessages([])
    setRuns([])
    setToolExecutions([])
    setPartialAssistant(null)
    if (!selectedAgentId) return

    const controller = new AbortController()
    setLoadingConversations(true)
    setChannelError('conversation', null)
    api<Conversation[]>(`/api/agents/${selectedAgentId}/conversations`, {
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
        if (target) setSelectedConversationId(target.conversationId)
        else if (!matchingPendingLoad && items.length > 0) setSelectedConversationId(items[0].id)
      })
      .catch((reason: Error) => !controller.signal.aborted &&
        setChannelError('conversation', reason.message))
      .finally(() => !controller.signal.aborted && setLoadingConversations(false))

    return () => controller.abort()
  }, [selectedAgentId, conversationListRevision])

  useEffect(() => {
    conversationReloadingRef.current = false
    setMessages([])
    setRuns([])
    setToolExecutions([])
    setPartialAssistant(null)
    if (!selectedConversationId) return

    const conversationId = selectedConversationId
    const lifecycle = ++conversationLifecycleRef.current
    const isCurrentLifecycle = () =>
      conversationLifecycleRef.current === lifecycle &&
      selectedConversationIdRef.current === conversationId
    const controller = new AbortController()
    const events = new EventSource(`/api/conversations/${conversationId}/events`)
    let receivedSnapshot = false
    let loadState = initialConversationLoad<ConversationState>()
    let reportedSetupFailure = false
    const applySnapshot = (snapshot: ConversationState, merge: boolean) => {
      setMessages((current) => merge ? mergeOrdered(current, snapshot.messages) : snapshot.messages)
      setRuns((current) => merge ? mergeOrdered(current, snapshot.runs) : snapshot.runs)
      setToolExecutions(snapshot.toolExecutions)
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

    events.addEventListener('conversation-state', (event) => {
      let parsed: unknown
      try {
        parsed = JSON.parse(event.data)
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
        events.close()
        return
      }
      const snapshot = parsed as ConversationState

      if (!isCurrentLifecycle()) return

      receivedSnapshot = true
      const transition = transitionConversationLoad(loadState, { type: 'snapshot', snapshot })
      loadState = transition.state
      window.clearTimeout(setupFailureTimer)
      if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply, true)
      if (!loadState.restFailed && reportedSetupFailure) setChannelError('conversation', null)
    })

    const resetPartial = () => {
      if (isCurrentLifecycle()) setPartialAssistant(null)
    }
    const consumeDelta = (event: MessageEvent, reset: boolean) => {
      let delta: AssistantDelta
      try {
        delta = JSON.parse(event.data) as AssistantDelta
      } catch {
        resetPartial()
        return
      }
      if (delta.conversationId !== conversationId || !isCurrentLifecycle()
          || !Number.isSafeInteger(delta.sequence) || delta.sequence < 0) return
      setPartialAssistant((partial) => applyAssistantDelta(partial, delta, reset))
    }
    events.addEventListener('assistant-delta', (event) => consumeDelta(event as MessageEvent, false))
    events.addEventListener('assistant-reset', (event) => consumeDelta(event as MessageEvent, true))

    events.onopen = () => resetPartial()
    events.onerror = () => {
      // EventSource reconnects natively. Clear non-durable text and report only persistent setup failure.
      resetPartial()
    }

    const loadInitialState = async () => {
      try {
        const [loadedMessages, loadedRuns] = await Promise.all([
          api<Message[]>(`/api/conversations/${conversationId}/messages`, {
            signal: controller.signal,
          }),
          api<Run[]>(`/api/conversations/${conversationId}/runs`, {
            signal: controller.signal,
          }),
        ])
        const loadedTools = loadedRuns.length === 0
          ? []
          : await api<ToolExecution[]>(
              `/api/runs/${loadedRuns[loadedRuns.length - 1].id}/tool-executions`,
              { signal: controller.signal },
            )
        if (isCurrentLifecycle()) {
          const transition = transitionConversationLoad(loadState, { type: 'rest-succeeded' })
          loadState = transition.state
          setMessages(loadedMessages)
          setRuns(loadedRuns)
          setToolExecutions(loadedTools)
          if (transition.snapshotToApply) applySnapshot(transition.snapshotToApply, true)
          if (!reportedSetupFailure) setChannelError('conversation', null)
        }
      } catch (reason) {
        if (!controller.signal.aborted && isCurrentLifecycle()) {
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
      events.close()
      if (conversationLifecycleRef.current === lifecycle) conversationLifecycleRef.current += 1
    }
  }, [selectedConversationId, conversationReload])

  useEffect(() => {
    const sequence = ++usageRequestSequenceRef.current
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    const identity = agentId && conversationId
      ? { sequence, agentId, conversationId, reload: conversationReload, refreshKey: usageRefreshKey }
      : null
    usageRequestIdentityRef.current = identity
    if (!identity) {
      setConversationUsage(null)
      setConversationUsageStatus('idle')
      return
    }
    const controller = new AbortController()
    setConversationUsageStatus('loading')
    void api<ConversationUsage>(`/api/conversations/${conversationId}/usage`, { signal: controller.signal })
      .then((usage) => {
        if (!usageRequestIdentityMatches(identity, usageRequestIdentityRef.current)) return
        setConversationUsage(usage)
        setAcceptedUsageIdentity(identity)
        setConversationUsageStatus('ready')
      })
      .catch(() => {
        if (controller.signal.aborted || !usageRequestIdentityMatches(identity, usageRequestIdentityRef.current)) return
        setConversationUsage(null)
        setAcceptedUsageIdentity(identity)
        setConversationUsageStatus('error')
      })
    return () => controller.abort()
  }, [selectedAgentId, selectedConversationId, conversationReload, usageRefreshKey])

  useEffect(() => {
    const sequence = ++contextEstimateSequenceRef.current
    const candidateMessage = normalizeCandidateMessage(messageContent)
    const conversationId = selectedConversationId
    const identity = conversationId ? {
      sequence,
      conversationId,
      candidateMessage,
      durableRevision: durableContextRevision,
    } : null
    contextEstimateIdentityRef.current = identity

    if (!identity) {
      setContextEstimate(null)
      setContextEstimateStatus('idle')
      setContextEstimateStatusIdentity(null)
      return
    }
    if (queuedTurns.length > 0) {
      setContextEstimate(null)
      setContextEstimateStatus('idle')
      setContextEstimateStatusIdentity(null)
      return
    }

    const controller = new AbortController()
    const timer = window.setTimeout(() => {
      setContextEstimateStatus('loading')
      setContextEstimateStatusIdentity(identity)
      api<ContextEstimate>(
        `/api/conversations/${conversationId}/context-estimate`,
        { ...jsonRequest({ candidateMessage }), signal: controller.signal },
      ).then((estimate) => {
        const current = contextEstimateIdentityRef.current
        if (current && contextEstimateIdentityMatches(identity, current)) {
          setContextEstimate(estimate)
          setContextEstimateStatus('ready')
          setContextEstimateStatusIdentity(identity)
        }
      }).catch(() => {
        const current = contextEstimateIdentityRef.current
        if (!controller.signal.aborted && current && contextEstimateIdentityMatches(identity, current)) {
          setContextEstimate(null)
          setContextEstimateStatus('unavailable')
          setContextEstimateStatusIdentity(identity)
        }
      })
    }, 500)

    return () => {
      window.clearTimeout(timer)
      controller.abort()
    }
  }, [selectedConversationId, messageContent, durableContextRevision, queuedTurns.length])

  const reloadConversation = () => {
    if (!selectedConversationId || conversationReloadingRef.current) return
    conversationReloadingRef.current = true
    setPartialAssistant(null)
    setConversationReload((current) => current + 1)
  }

  async function createAgent(event: FormEvent) {
    event.preventDefault()
    if (creatingAgentRef.current) return
    creatingAgentRef.current = true
    setCreatingAgent(true)
    setChannelError('mutation', null)
    try {
      const created = await api<Agent>('/api/agents', jsonRequest({ name: agentName, systemPrompt }))
      setAgents((current) => [...current, created]
        .sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id)))
      setAgentName('')
      setSystemPrompt('')
      setSelectedAgentId(created.id)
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
        `/api/agents/${agentId}/conversations`,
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
    if (!selectedAgentId || !tryAcquireAgentMutation(selectedAgentId)) return
    const agentId = selectedAgentId
    setSavingAgentId(agentId)
    setAgentEditStatus(null)
    setChannelError('mutation', null)
    try {
      const updated = await api<Agent>(
        `/api/agents/${agentId}`,
        jsonRequest({ name: editAgentName, systemPrompt: editSystemPrompt }, 'PUT'),
      )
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
        `/api/conversations/${conversationId}`,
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
      await api<void>(`/api/agents/${agentId}`, { method: 'DELETE' })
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
        setConversations([]); setSelectedConversationId(null); setMessages([]); setRuns([])
        setToolExecutions([]); setPartialAssistant(null)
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
    const localSummary = summarizeConversationUnsentWork(composerSessionRef.current, conversationId)
    const localDescription = localSummary.conversationCount === 0
      ? ''
      : ` Local unsent work will also be deleted from this tab: ${describeLocalUnsentWork(localSummary)}`
    if (!window.confirm(`Delete this conversation and all of its history?${localDescription} This cannot be undone.`)) return
    if (!tryAcquireConversationMutation(conversationId)) return
    setDeletingConversationId(conversationId)
    setChannelError('mutation', null)
    try {
      await api<void>(`/api/conversations/${conversationId}`, { method: 'DELETE' })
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
        setSelectedConversationId(null)
        setMessages([]); setRuns([]); setToolExecutions([]); setPartialAssistant(null)
      }
    } catch (reason) {
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId)
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not delete conversation.',
          { agentId, conversationId },
        )
    } finally {
      releaseConversationMutation(conversationId)
      setDeletingConversationId((current) => current === conversationId ? null : current)
    }
  }

  function postMessage(event: FormEvent) {
    event.preventDefault()
    const content = messageContent
    if (!selectedConversationId || !content.trim()) return
    const conversationId = selectedConversationId
    const turn: QueuedTurn = {
      id: `queued-turn-${createQueueItemId()}`,
      content,
      phase: 'pending',
    }
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: appendQueuedTurn(current[conversationId] ?? [], turn),
    }))
    setComposerDrafts((current) => setComposerDraft(current, conversationId, ''))
    setChannelError('mutation', null)
  }

  useEffect(() => {
    const conversationId = selectedConversationId
    if (!conversationId || loadingMessages || dispatchingConversationIdsRef.current.has(conversationId)) return
    const observation = {
      activeRun: Boolean(activeRun),
      startingRun,
      latestRun,
    }
    const turn = dispatchableHead(queuedTurns, observation)
    if (!turn) return

    dispatchingConversationIdsRef.current.add(conversationId)
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(current[conversationId] ?? [], turn.id, (item) => ({
        ...item,
        phase: 'dispatching',
        error: undefined,
      })),
    }))

    void api<Turn>(
      `/api/conversations/${conversationId}/turns`,
      jsonRequest({ content: turn.content }),
    ).then((created) => {
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: removeDispatchedHead(current[conversationId] ?? [], turn.id),
      }))
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setMessages((current) => mergeOrdered(current, [created.message]))
        setRuns((current) => mergeOrdered(current, [created.run]))
        setChannelError('mutation', null)
      }
    }).catch((reason: unknown) => {
      const conflict = reason instanceof ApiError && reason.status === 409
      if (conflict) {
        const conflictedRunId = latestRun?.id ?? null
        void api<Run[]>(`/api/conversations/${conversationId}/runs`).then((observedRuns) => {
          const observedLatest = observedRuns.at(-1) ?? null
          const disposition = shouldWaitForTerminalAfterConflict(observedRuns, observedLatest)
          if (selectedConversationIdRef.current === conversationId) {
            setRuns((current) => mergeOrdered(current, observedRuns))
          }
          setQueuedTurnsByConversation((current) => ({
            ...current,
            [conversationId]: updateQueuedTurn(
              current[conversationId] ?? [],
              turn.id,
              (item) => ({
                ...item,
                phase: disposition.wait
                  ? 'waiting-for-terminal'
                  : observedLatest?.id !== conflictedRunId
                    ? 'pending'
                    : 'failed',
                retryAfterRunId: disposition.wait ? disposition.retryAfterRunId : undefined,
                error: disposition.wait || observedLatest?.id !== conflictedRunId
                  ? undefined
                  : 'The server rejected this turn because an active run was not visible yet. Retry after the run state updates.',
              }),
            ),
          }))
        }).catch((refreshReason: unknown) => {
          setQueuedTurnsByConversation((current) => ({
            ...current,
            [conversationId]: updateQueuedTurn(
              current[conversationId] ?? [],
              turn.id,
              (item) => ({
                ...item,
                phase: 'failed',
                error: refreshReason instanceof Error
                  ? `Could not refresh active run state: ${refreshReason.message}`
                  : 'Could not refresh active run state.',
              }),
            ),
          }))
        }).finally(() => {
          dispatchingConversationIdsRef.current.delete(conversationId)
        })
        return
      }
      setQueuedTurnsByConversation((current) => ({
        ...current,
        [conversationId]: updateQueuedTurn(current[conversationId] ?? [], turn.id, (item) => ({
          ...item,
          phase: 'failed',
          retryAfterRunId: undefined,
          error: reason instanceof Error
            ? reason.message
            : 'Could not send message and start assistant.',
        })),
      }))
      if (selectedConversationIdRef.current === conversationId) {
        setChannelError('mutation', null)
      }
    }).finally(() => {
      if (!dispatchingConversationIdsRef.current.has(conversationId)) return
      dispatchingConversationIdsRef.current.delete(conversationId)
    })
  }, [activeRun, latestRun, loadingMessages, queuedTurns, selectedConversationId, startingRun])

  function retryFailedQueuedTurn() {
    if (!selectedConversationId || !failedQueuedTurn) return
    const conversationId = selectedConversationId
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(
        current[conversationId] ?? [],
        failedQueuedTurn.id,
        (turn) => ({ ...turn, phase: 'pending', error: undefined }),
      ),
    }))
    setChannelError('mutation', null)
  }

  function discardQueuedTurn(turnId: string) {
    if (!selectedConversationId) return
    const conversationId = selectedConversationId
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

  function selectView(view: 'chat' | 'agents') {
    explicitNavigationGenerationRef.current += 1
    pendingUnsentNavigationRef.current = null
    setActiveView(view)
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

  async function runAssistant() {
    if (!selectedConversationId || activeRun || queuedTurns.length > 0) return
    const conversationId = selectedConversationId
    setStartingRun(true)
    setChannelError('mutation', null)
    try {
      const created = await api<Run>(
        `/api/conversations/${conversationId}/runs`,
        jsonRequest({}),
      )
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setRuns((current) => mergeOrdered(current, [created]))
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not start assistant run.',
          { conversationId },
        )
      }
    } finally {
      setStartingRun(false)
    }
  }

  async function cancelRun() {
    if (!activeRun || cancellingRunId) return
    const runId = activeRun.id
    const conversationId = activeRun.conversationId
    setCancellingRunId(runId)
    setChannelError('mutation', null)
    try {
      const cancelled = await api<Run>(`/api/runs/${runId}/cancel`, { method: 'POST' })
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setRuns((current) => mergeOrdered(current, [cancelled]))
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        setChannelError(
          'mutation',
          reason instanceof Error ? reason.message : 'Could not cancel assistant run.',
          { conversationId },
        )
      }
    } finally {
      setCancellingRunId(null)
    }
  }

  return (
    <main>
      <header className="topbar">
        <div>
          <p className="eyebrow">Local command center</p>
          <h1>Harness</h1>
        </div>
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
          <div><dt>Exact count</dt><dd>{providerStatus?.exactPromptCountingStatus ?? 'checking'}</dd></div>
          <div><dt>User</dt><dd>{currentUser?.displayName ?? 'checking'}</dd></div>
        </dl>
      </header>

      <nav className="primary-navigation" aria-label="Primary navigation">
        <button
          aria-current={activeView === 'chat' ? 'page' : undefined}
          onClick={() => selectView('chat')}
          type="button"
        >
          Chat
        </button>
        <button
          aria-current={activeView === 'agents' ? 'page' : undefined}
          onClick={() => selectView('agents')}
          type="button"
        >
          Agents
        </button>
      </nav>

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

      {activeView === 'agents' ? (
        <section className="agents-view" aria-labelledby="agents-title">
          <div className="panel agents-panel">
          <div className="panel-heading">
            <h2 id="agents-title">Agents</h2>
            <span>{agents.length}</span>
          </div>
          <div className="item-list">
            {loadingAgents && <p className="muted">Loading agents…</p>}
            {!loadingAgents && agents.length === 0 && <p className="muted">No agents yet.</p>}
            {agents.map((agent) => (
              <button
                className={agent.id === selectedAgentId ? 'selected' : ''}
                key={agent.id}
                onClick={() => selectAgent(agent.id)}
                type="button"
              >
                <strong>{agent.name}</strong>
                <small>{agent.systemPrompt || 'No system prompt'}</small>
              </button>
            ))}
          </div>
          {selectedAgent && (
            <form className="edit-form" onSubmit={updateAgent}>
              <h3>Edit selected agent</h3>
              <label>Name<input maxLength={100} required value={editAgentName} onChange={(e) => setEditAgentName(e.target.value)} /></label>
              <label>System prompt<textarea maxLength={10000} rows={3} value={editSystemPrompt} onChange={(e) => setEditSystemPrompt(e.target.value)} /></label>
              <div className="form-actions">
                <button disabled={selectedAgentMutating} type="submit">
                  {savingAgentId === selectedAgent.id ? 'Saving…' : 'Save changes'}
                </button>
                {agentEditStatus && <span role="status">{agentEditStatus}</span>}
              </div>
              <button disabled={selectedAgentMutating} onClick={deleteAgent} type="button">
                {deletingAgentId === selectedAgent.id ? 'Deleting…' : 'Delete agent'}
              </button>
            </form>
          )}
          <form className="create-form" onSubmit={createAgent}>
            <h3>New agent</h3>
            <label>Name<input maxLength={100} required value={agentName} onChange={(e) => setAgentName(e.target.value)} /></label>
            <label>System prompt<textarea maxLength={10000} rows={3} value={systemPrompt} onChange={(e) => setSystemPrompt(e.target.value)} /></label>
            <button disabled={creatingAgent || deletingAgentId !== null} type="submit">
              {creatingAgent ? 'Creating…' : 'Create agent'}
            </button>
          </form>
          </div>
        </section>
      ) : (
      <section className="command-center">
        <aside className="panel conversations-panel" aria-labelledby="conversations-title">
          <div className="panel-heading">
            <h2 id="conversations-title">Conversations</h2>
            <span>{conversations.length}</span>
          </div>
          {!selectedAgent && (
            <div className="empty-state padded">
              <p className="muted">No agent is available for chat.</p>
              <button onClick={() => selectView('agents')} type="button">Go to Agents</button>
            </div>
          )}
          {selectedAgent && (
            <>
              <p className="context-label">For {selectedAgent.name}</p>
              <div className="item-list">
                {loadingConversations && <p className="muted">Loading conversations…</p>}
                {!loadingConversations && conversations.length === 0 && <p className="muted">No conversations yet.</p>}
                {conversations.map((conversation) => (
                  <button
                    className={conversation.id === selectedConversationId ? 'selected' : ''}
                    key={conversation.id}
                    onClick={() => selectConversation(conversation.id)}
                    type="button"
                  >
                    <strong>{conversation.title}</strong>
                  </button>
                ))}
              </div>
              {selectedConversation && (
                <form className="edit-form" onSubmit={updateConversation}>
                  <h3>Rename selected conversation</h3>
                  <label>Title<input maxLength={200} required value={editConversationTitle} onChange={(e) => setEditConversationTitle(e.target.value)} /></label>
                  <div className="form-actions">
                    <button disabled={selectedConversationMutating || selectedAgentMutating} type="submit">
                      {savingConversationId === selectedConversation.id ? 'Saving…' : 'Save title'}
                    </button>
                    {conversationEditStatus && <span role="status">{conversationEditStatus}</span>}
                  </div>
                  <button disabled={!conversationDeletionAllowed} onClick={deleteConversation} type="button">
                    {deletingConversationId === selectedConversation.id ? 'Deleting…' : 'Delete conversation'}
                  </button>
                </form>
              )}
              <form className="create-form" onSubmit={createConversation}>
                <h3>New conversation</h3>
                <label>
                  Agent
                  <select
                    disabled={creatingConversation}
                    required
                    value={newConversationAgentId}
                    onChange={(event) => setNewConversationAgentId(event.target.value)}
                  >
                    {agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
                  </select>
                </label>
                <label>Title<input disabled={creatingConversation} maxLength={200} required value={conversationTitle} onChange={(e) => setConversationTitle(e.target.value)} /></label>
                <button disabled={creatingConversation || newConversationAgentMutating} type="submit">
                  {creatingConversation ? 'Creating…' : 'Create conversation'}
                </button>
              </form>
            </>
          )}
        </aside>

        <section className="panel messages-panel" aria-labelledby="messages-title">
          <div className="panel-heading">
            <div>
              <p className="eyebrow">Messages</p>
              <h2 id="messages-title">{selectedConversation?.title ?? 'No conversation selected'}</h2>
            </div>
            {selectedConversation && (
              activeRun ? (
                <button className="run-button" disabled={cancellingRunId === activeRun.id} onClick={cancelRun} type="button">
                  {cancellingRunId === activeRun.id ? 'Cancelling…' : 'Cancel run'}
                </button>
              ) : (
                <button className="run-button" disabled={startingRun || queuedTurns.length > 0} onClick={runAssistant} type="button">
                  {startingRun ? 'Starting…' : 'Run assistant'}
                </button>
              )
            )}
          </div>
          {selectedConversation && (
            <p className="muted" role="status">
              {usageDisplayIsCurrent && conversationUsageStatus === 'ready' && conversationUsage
                ? formatConversationUsage(conversationUsage)
                : usageDisplayIsCurrent && conversationUsageStatus === 'error'
                  ? 'Provider usage summary unavailable; messaging and runs remain available.'
                  : 'Loading provider usage summary…'}
            </p>
          )}
          {selectedConversation && conciseLatestRunStatus && (
            <p
              className={`run-status ${latestRun?.status ?? ''}`}
              role={latestRun?.status === 'failed' ? 'alert' : 'status'}
            >
              {conciseLatestRunStatus}
            </p>
          )}
          {selectedConversation && latestRun && (
            <section className="tool-activity" aria-label="Latest run tool activity">
              <h3>Tool activity</h3>
              {toolExecutions.length === 0 && <p className="muted">No tool activity for this run.</p>}
              {toolExecutions.map((tool) => (
                <details key={tool.id} open={tool.status !== 'succeeded'}>
                  <summary>
                    <code>exec</code> · {tool.status}
                    {tool.exitCode !== null ? ` · exit ${tool.exitCode}` : ''}
                    {tool.command ? ` · ${tool.command}` : ''}
                  </summary>
                  {tool.stdout && <pre><strong>stdout</strong>{'\n'}{tool.stdout}</pre>}
                  {tool.stderr && <pre><strong>stderr</strong>{'\n'}{tool.stderr}</pre>}
                  {tool.error && <p className="tool-error">{tool.error}</p>}
                </details>
              ))}
            </section>
          )}
          <div
            className="messages"
            aria-live="polite"
            onScroll={(event) => {
              chatScrollStateRef.current = updateChatScrollFromUser(
                chatScrollStateRef.current,
                event.currentTarget,
              )
            }}
            ref={messagesRef}
          >
            <div ref={messagesContentRef}>
              {!selectedConversation && <p className="muted">Choose a conversation to view its messages.</p>}
              {selectedConversation && loadingMessages && <p className="muted">Loading messages…</p>}
              {selectedConversation && !loadingMessages && messages.length === 0 && <p className="muted">No messages yet.</p>}
              {messages.map((message) => (
                <article key={message.id}>
                  <div className="message-header"><strong>{message.role}</strong><time dateTime={message.createdAt}>{new Date(message.createdAt).toLocaleString()}</time></div>
                  <MessageBody content={message.content} kind={message.role === 'assistant' ? 'assistant' : 'plain'} />
                </article>
              ))}
              {visiblePartialAssistant && !visiblePartialAssistant.suppressed && visiblePartialAssistant.content && (
                <article className="partial-assistant" aria-label="Assistant response in progress">
                  <div className="message-header"><strong>assistant</strong><span>responding…</span></div>
                  <MessageBody content={visiblePartialAssistant.content} kind="plain" />
                </article>
              )}
            </div>
          </div>
          {selectedConversation && (
            <form className="message-form" onSubmit={postMessage}>
              <label htmlFor="message">{messageLabel}</label>
              <textarea
                aria-describedby="message-context-status message-queue-status"
                aria-keyshortcuts="Enter"
                id="message"
                maxLength={20000}
                required
                rows={4}
                value={messageContent}
                onChange={(event) => {
                  const conversationId = selectedConversationId
                  if (!conversationId) return
                  setComposerDrafts((current) => setComposerDraft(current, conversationId, event.target.value))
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
              <div
                aria-atomic="true"
                aria-live="polite"
                className="context-estimate-status"
                id="message-context-status"
                role="status"
              >
                {queuedTurns.length > 0
                  ? contextEstimateText(contextEstimate, queuedTurns.length)
                  : contextEstimateDurableIsCurrent && contextEstimate
                    ? contextEstimateText(contextEstimate, 0)
                    : contextEstimateStatusIsCurrent && contextEstimateStatus === 'loading'
                      ? 'Checking exact context…'
                      : contextEstimateStatusIsCurrent && contextEstimateStatus === 'unavailable'
                        ? 'Exact context unavailable'
                        : 'Exact context pending'}
              </div>
              <div className="queue-status" id="message-queue-status" role="status">
                <span>
                  {failedQueuedTurn
                    ? `${queuedTurns.length} queued · send failed: ${failedQueuedTurn.error}`
                    : queuedTurns.length > 0
                      ? `${queuedTurns.length} queued`
                      : 'Ready'}
                </span>
                {failedQueuedTurn && (
                  <span className="queue-actions">
                    <button className="queue-retry" onClick={retryFailedQueuedTurn} type="button">
                      Retry
                    </button>
                  </span>
                )}
              </div>
              {queuedTurns.length > 0 && (
                <ol aria-label="Locally queued turns" className="queued-turn-list">
                  {queuedTurns.map((turn, index) => (
                    <li key={turn.id}>
                      <span className="queued-turn-preview">
                        {index + 1}. {queuedTurnPreview(turn.content)}
                      </span>
                      <span className="queued-turn-phase">
                        {turn.phase === 'dispatching' ? 'Sending' : turn.phase === 'failed' ? 'Failed' : 'Waiting'}
                      </span>
                      {turn.phase !== 'dispatching' && (
                        <button
                          aria-label={`Discard queued turn ${index + 1}`}
                          className="queue-discard"
                          onClick={() => discardQueuedTurn(turn.id)}
                          type="button"
                        >
                          Discard
                        </button>
                      )}
                    </li>
                  ))}
                </ol>
              )}
              <button className="message-submit" type="submit">
                {composerActionLabel(Boolean(activeRun), startingRun, queuedTurns.length)}
              </button>
            </form>
          )}
        </section>
      </section>
      )}
    </main>
  )
}
