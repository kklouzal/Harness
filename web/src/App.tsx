import { FormEvent, useEffect, useRef, useState } from 'react'
import { applyAssistantDelta, type AssistantDelta, type PartialAssistant } from './assistantDelta.ts'

type Health = 'checking' | 'ready' | 'unavailable'
type ProviderStatus = { provider: string; model: string; status: 'reachable' | 'unavailable' }
type CurrentUser = { id: string; displayName: string }
type Agent = { id: string; ownerUserId: string; name: string; systemPrompt: string }
type Conversation = { id: string; ownerUserId: string; agentId: string; title: string }
type Message = { id: string; conversationId: string; role: 'user' | 'assistant'; content: string; createdAt: string }
type Run = {
  id: string
  ownerUserId: string
  conversationId: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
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
  latestRunId: string | null
  toolExecutions: ToolExecution[]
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
    throw new Error(detail)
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
  const [apiStatus, setApiStatus] = useState<Health>('checking')
  const [databaseStatus, setDatabaseStatus] = useState<Health>('checking')
  const [providerStatus, setProviderStatus] = useState<ProviderStatus | null>(null)
  const [currentUser, setCurrentUser] = useState<CurrentUser | null>(null)
  const [agents, setAgents] = useState<Agent[]>([])
  const [selectedAgentId, setSelectedAgentId] = useState<string | null>(null)
  const [conversations, setConversations] = useState<Conversation[]>([])
  const [selectedConversationId, setSelectedConversationId] = useState<string | null>(null)
  const [messages, setMessages] = useState<Message[]>([])
  const [runs, setRuns] = useState<Run[]>([])
  const [toolExecutions, setToolExecutions] = useState<ToolExecution[]>([])
  const [partialAssistant, setPartialAssistant] = useState<PartialAssistant | null>(null)
  const [startingRun, setStartingRun] = useState(false)
  const [submittingTurn, setSubmittingTurn] = useState(false)
  const [cancellingRunId, setCancellingRunId] = useState<string | null>(null)
  const [agentName, setAgentName] = useState('')
  const [systemPrompt, setSystemPrompt] = useState('')
  const [editAgentName, setEditAgentName] = useState('')
  const [editSystemPrompt, setEditSystemPrompt] = useState('')
  const [savingAgentId, setSavingAgentId] = useState<string | null>(null)
  const [deletingAgentId, setDeletingAgentId] = useState<string | null>(null)
  const [agentEditStatus, setAgentEditStatus] = useState<string | null>(null)
  const [conversationTitle, setConversationTitle] = useState('')
  const [editConversationTitle, setEditConversationTitle] = useState('')
  const [savingConversationId, setSavingConversationId] = useState<string | null>(null)
  const [deletingConversationId, setDeletingConversationId] = useState<string | null>(null)
  const [conversationEditStatus, setConversationEditStatus] = useState<string | null>(null)
  const [messageContent, setMessageContent] = useState('')
  const [loadingAgents, setLoadingAgents] = useState(true)
  const [loadingConversations, setLoadingConversations] = useState(false)
  const [loadingMessages, setLoadingMessages] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const selectedConversationIdRef = useRef(selectedConversationId)
  selectedConversationIdRef.current = selectedConversationId
  const selectedAgentIdRef = useRef(selectedAgentId)
  selectedAgentIdRef.current = selectedAgentId
  const conversationSelectionVersionRef = useRef(0)

  const selectedAgent = agents.find((agent) => agent.id === selectedAgentId) ?? null
  const selectedConversation =
    conversations.find((conversation) => conversation.id === selectedConversationId) ?? null
  const activeRun = runs.find((run) => run.status === 'queued' || run.status === 'running') ?? null
  const latestRun = runs.length > 0 ? runs[runs.length - 1] : null

  useEffect(() => {
    const agent = agents.find((item) => item.id === selectedAgentId)
    setEditAgentName(agent?.name ?? '')
    setEditSystemPrompt(agent?.systemPrompt ?? '')
    setAgentEditStatus(null)
  }, [selectedAgentId])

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
        setProviderStatus({ provider: 'llama.cpp', model: 'unavailable', status: 'unavailable' }),
      )

    api<CurrentUser>('/api/me', { signal: controller.signal })
      .then(setCurrentUser)
      .catch(() => !controller.signal.aborted && setError('Current user is unavailable.'))

    api<Agent[]>('/api/agents', { signal: controller.signal })
      .then((items) => {
        setAgents(items)
        if (items.length > 0) setSelectedAgentId(items[0].id)
      })
      .catch((reason: Error) => !controller.signal.aborted && setError(reason.message))
      .finally(() => !controller.signal.aborted && setLoadingAgents(false))

    return () => controller.abort()
  }, [])

  useEffect(() => {
    setConversations([])
    setSelectedConversationId(null)
    setMessages([])
    setRuns([])
    setToolExecutions([])
    setPartialAssistant(null)
    if (!selectedAgentId) return

    const controller = new AbortController()
    setLoadingConversations(true)
    setError(null)
    api<Conversation[]>(`/api/agents/${selectedAgentId}/conversations`, {
      signal: controller.signal,
    })
      .then((items) => {
        setConversations(items)
        if (items.length > 0) setSelectedConversationId(items[0].id)
      })
      .catch((reason: Error) => !controller.signal.aborted && setError(reason.message))
      .finally(() => !controller.signal.aborted && setLoadingConversations(false))

    return () => controller.abort()
  }, [selectedAgentId])

  useEffect(() => {
    setMessages([])
    setRuns([])
    setToolExecutions([])
    setPartialAssistant(null)
    if (!selectedConversationId) return

    const conversationId = selectedConversationId
    const controller = new AbortController()
    const events = new EventSource(`/api/conversations/${conversationId}/events`)
    let receivedSnapshot = false
    let initialLoaded = false
    let pendingSnapshot: ConversationState | null = null
    let reportedSetupFailure = false
    const setupFailureTimer = window.setTimeout(() => {
      if (!receivedSnapshot && selectedConversationIdRef.current === conversationId) {
        reportedSetupFailure = true
        setError('Live updates are unavailable; reconnecting in the background.')
      }
    }, 10_000)

    setLoadingMessages(true)
    setError(null)

    events.addEventListener('conversation-state', (event) => {
      let snapshot: ConversationState
      try {
        snapshot = JSON.parse(event.data) as ConversationState
      } catch {
        if (!reportedSetupFailure && selectedConversationIdRef.current === conversationId) {
          reportedSetupFailure = true
          setError('Live updates returned an invalid response.')
        }
        events.close()
        return
      }

      if (
        snapshot.conversationId !== conversationId ||
        selectedConversationIdRef.current !== conversationId
      ) return

      receivedSnapshot = true
      pendingSnapshot = snapshot
      const latest = snapshot.runs.length > 0 ? snapshot.runs[snapshot.runs.length - 1] : null
      setPartialAssistant((partial) => {
        if (!partial) return null
        if (!latest || latest.id !== partial.runId || !['queued', 'running'].includes(latest.status)) return null
        return partial
      })
      window.clearTimeout(setupFailureTimer)
      if (initialLoaded) {
        setMessages((current) => mergeOrdered(current, snapshot.messages))
        setRuns((current) => mergeOrdered(current, snapshot.runs))
        setToolExecutions(snapshot.toolExecutions)
        pendingSnapshot = null
      }
      if (reportedSetupFailure) setError(null)
    })

    const resetPartial = () => setPartialAssistant(null)
    const consumeDelta = (event: MessageEvent, reset: boolean) => {
      let delta: AssistantDelta
      try {
        delta = JSON.parse(event.data) as AssistantDelta
      } catch {
        resetPartial()
        return
      }
      if (delta.conversationId !== conversationId || selectedConversationIdRef.current !== conversationId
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
        if (selectedConversationIdRef.current === conversationId) {
          const snapshot = pendingSnapshot
          setMessages(snapshot ? mergeOrdered(loadedMessages, snapshot.messages) : loadedMessages)
          setRuns(snapshot ? mergeOrdered(loadedRuns, snapshot.runs) : loadedRuns)
          setToolExecutions(snapshot ? snapshot.toolExecutions : loadedTools)
          pendingSnapshot = null
          initialLoaded = true
        }
      } catch (reason) {
        if (!controller.signal.aborted) {
          setError(reason instanceof Error ? reason.message : 'Could not load conversation.')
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
    }
  }, [selectedConversationId])

  async function createAgent(event: FormEvent) {
    event.preventDefault()
    setError(null)
    try {
      const created = await api<Agent>('/api/agents', jsonRequest({ name: agentName, systemPrompt }))
      setAgents((current) => [...current, created].sort((a, b) => a.name.localeCompare(b.name)))
      setAgentName('')
      setSystemPrompt('')
      setSelectedAgentId(created.id)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not create agent.')
    }
  }

  async function createConversation(event: FormEvent) {
    event.preventDefault()
    if (!selectedAgentId) return
    setError(null)
    try {
      const created = await api<Conversation>(
        `/api/agents/${selectedAgentId}/conversations`,
        jsonRequest({ title: conversationTitle }),
      )
      setConversations((current) =>
        [...current, created].sort((a, b) => a.title.localeCompare(b.title)),
      )
      setConversationTitle('')
      setSelectedConversationId(created.id)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not create conversation.')
    }
  }

  async function updateAgent(event: FormEvent) {
    event.preventDefault()
    if (!selectedAgentId || savingAgentId) return
    const agentId = selectedAgentId
    setSavingAgentId(agentId)
    setAgentEditStatus(null)
    setError(null)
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
        setError(reason instanceof Error ? reason.message : 'Could not update agent.')
      }
    } finally {
      setSavingAgentId((current) => current === agentId ? null : current)
    }
  }

  async function updateConversation(event: FormEvent) {
    event.preventDefault()
    if (!selectedAgentId || !selectedConversationId || savingConversationId) return
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    const selectionVersion = conversationSelectionVersionRef.current
    setSavingConversationId(conversationId)
    setConversationEditStatus(null)
    setError(null)
    try {
      const updated = await api<Conversation>(
        `/api/conversations/${conversationId}`,
        jsonRequest({ title: editConversationTitle }, 'PUT'),
      )
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId) {
        setConversations((current) =>
          current.map((conversation) => conversation.id === updated.id ? updated : conversation)
            .sort((a, b) => a.title.localeCompare(b.title) || a.id.localeCompare(b.id)),
        )
      }
      if (conversationSelectionVersionRef.current === selectionVersion &&
          selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId) {
        setEditConversationTitle(updated.title)
        setConversationEditStatus('Saved.')
      }
    } catch (reason) {
      if (conversationSelectionVersionRef.current === selectionVersion &&
          selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId) {
        setError(reason instanceof Error ? reason.message : 'Could not rename conversation.')
      }
    } finally {
      setSavingConversationId((current) => current === conversationId ? null : current)
    }
  }

  async function deleteAgent() {
    if (!selectedAgent || deletingAgentId) return
    const agentId = selectedAgent.id
    if (!window.confirm(`Permanently delete agent “${selectedAgent.name}” and all of its conversations and history? This cannot be undone.`)) return
    setDeletingAgentId(agentId)
    setError(null)
    try {
      await api<void>(`/api/agents/${agentId}`, { method: 'DELETE' })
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
        setError(reason instanceof Error ? reason.message : 'Could not delete agent.')
    } finally {
      setDeletingAgentId((current) => current === agentId ? null : current)
    }
  }

  async function deleteConversation() {
    if (!selectedAgentId || !selectedConversationId || activeRun || deletingConversationId) return
    const agentId = selectedAgentId
    const conversationId = selectedConversationId
    const selectionVersion = conversationSelectionVersionRef.current
    if (!window.confirm('Delete this conversation and all of its history? This cannot be undone.')) return
    setDeletingConversationId(conversationId)
    setError(null)
    try {
      await api<void>(`/api/conversations/${conversationId}`, { method: 'DELETE' })
      if (selectedAgentIdRef.current === agentId)
        setConversations((current) => current.filter((item) => item.id !== conversationId))
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId) {
        setSelectedConversationId(null)
        setMessages([]); setRuns([]); setToolExecutions([]); setPartialAssistant(null)
      }
    } catch (reason) {
      if (conversationSelectionVersionRef.current === selectionVersion && selectedAgentIdRef.current === agentId && selectedConversationIdRef.current === conversationId)
        setError(reason instanceof Error ? reason.message : 'Could not delete conversation.')
    } finally {
      setDeletingConversationId((current) => current === conversationId ? null : current)
    }
  }

  async function postMessage(event: FormEvent) {
    event.preventDefault()
    if (!selectedConversationId || activeRun || startingRun || submittingTurn) return
    const conversationId = selectedConversationId
    setSubmittingTurn(true)
    setError(null)
    try {
      const created = await api<Turn>(
        `/api/conversations/${conversationId}/turns`,
        jsonRequest({ content: messageContent }),
      )
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setMessages((current) => mergeOrdered(current, [created.message]))
        setRuns((current) => mergeOrdered(current, [created.run]))
        setMessageContent('')
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId)
        setError(reason instanceof Error ? reason.message : 'Could not send message and start assistant.')
    } finally {
      setSubmittingTurn(false)
    }
  }

  async function runAssistant() {
    if (!selectedConversationId || activeRun) return
    const conversationId = selectedConversationId
    setStartingRun(true)
    setError(null)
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
      setError(reason instanceof Error ? reason.message : 'Could not start assistant run.')
    } finally {
      setStartingRun(false)
    }
  }

  async function cancelRun() {
    if (!activeRun || cancellingRunId) return
    const runId = activeRun.id
    const conversationId = activeRun.conversationId
    setCancellingRunId(runId)
    setError(null)
    try {
      const cancelled = await api<Run>(`/api/runs/${runId}/cancel`, { method: 'POST' })
      if (selectedConversationIdRef.current === conversationId) {
        setPartialAssistant(null)
        setRuns((current) => mergeOrdered(current, [cancelled]))
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        setError(reason instanceof Error ? reason.message : 'Could not cancel assistant run.')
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
          <div><dt>User</dt><dd>{currentUser?.displayName ?? 'checking'}</dd></div>
        </dl>
      </header>

      {error && <p className="error" role="alert">{error}</p>}

      <section className="command-center">
        <aside className="panel agents-panel" aria-labelledby="agents-title">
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
                onClick={() => setSelectedAgentId(agent.id)}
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
                <button disabled={savingAgentId !== null || deletingAgentId !== null} type="submit">
                  {savingAgentId === selectedAgent.id ? 'Saving…' : 'Save changes'}
                </button>
                {agentEditStatus && <span role="status">{agentEditStatus}</span>}
              </div>
              <button disabled={deletingAgentId !== null} onClick={deleteAgent} type="button">
                {deletingAgentId === selectedAgent.id ? 'Deleting…' : 'Delete agent'}
              </button>
            </form>
          )}
          <form className="create-form" onSubmit={createAgent}>
            <h3>New agent</h3>
            <label>Name<input maxLength={100} required value={agentName} onChange={(e) => setAgentName(e.target.value)} /></label>
            <label>System prompt<textarea maxLength={10000} rows={3} value={systemPrompt} onChange={(e) => setSystemPrompt(e.target.value)} /></label>
            <button disabled={deletingAgentId !== null} type="submit">Create agent</button>
          </form>
        </aside>

        <aside className="panel conversations-panel" aria-labelledby="conversations-title">
          <div className="panel-heading">
            <h2 id="conversations-title">Conversations</h2>
            <span>{conversations.length}</span>
          </div>
          {!selectedAgent && <p className="muted padded">Select or create an agent.</p>}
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
                    onClick={() => setSelectedConversationId(conversation.id)}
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
                    <button disabled={savingConversationId !== null || deletingAgentId !== null} type="submit">
                      {savingConversationId === selectedConversation.id ? 'Saving…' : 'Save title'}
                    </button>
                    {conversationEditStatus && <span role="status">{conversationEditStatus}</span>}
                  </div>
                  <button disabled={Boolean(activeRun) || deletingConversationId !== null || deletingAgentId !== null} onClick={deleteConversation} type="button">
                    {deletingConversationId === selectedConversation.id ? 'Deleting…' : 'Delete conversation'}
                  </button>
                </form>
              )}
              <form className="create-form" onSubmit={createConversation}>
                <h3>New conversation</h3>
                <label>Title<input maxLength={200} required value={conversationTitle} onChange={(e) => setConversationTitle(e.target.value)} /></label>
                <button disabled={deletingAgentId !== null} type="submit">Create conversation</button>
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
                <button className="run-button" disabled={startingRun} onClick={runAssistant} type="button">
                  {startingRun ? 'Starting…' : 'Run assistant'}
                </button>
              )
            )}
          </div>
          {selectedConversation && latestRun && (
            <p className={`run-status ${latestRun.status}`} role="status">
              Run {latestRun.status}{latestRun.error ? `: ${latestRun.error}` : ''}
            </p>
          )}
          {selectedConversation && latestRun && toolExecutions.length > 0 && (
            <section className="tool-activity" aria-label="Latest run tool activity">
              <h3>Tool activity</h3>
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
          <div className="messages" aria-live="polite">
            {!selectedConversation && <p className="muted">Choose a conversation to view its messages.</p>}
            {selectedConversation && loadingMessages && <p className="muted">Loading messages…</p>}
            {selectedConversation && !loadingMessages && messages.length === 0 && <p className="muted">No messages yet.</p>}
            {messages.map((message) => (
              <article key={message.id}>
                <div><strong>{message.role}</strong><time dateTime={message.createdAt}>{new Date(message.createdAt).toLocaleString()}</time></div>
                <p>{message.content}</p>
              </article>
            ))}
            {partialAssistant && !partialAssistant.suppressed && partialAssistant.content && (
              <article className="partial-assistant" aria-label="Assistant response in progress">
                <div><strong>assistant</strong><span>responding…</span></div>
                <p>{partialAssistant.content}</p>
              </article>
            )}
          </div>
          {selectedConversation && (
            <form className="message-form" onSubmit={postMessage}>
              <label htmlFor="message">New user message</label>
              <textarea
                aria-describedby={activeRun ? 'message-active-run' : undefined}
                disabled={Boolean(activeRun) || startingRun || submittingTurn}
                id="message"
                maxLength={20000}
                required
                rows={4}
                value={messageContent}
                onChange={(e) => setMessageContent(e.target.value)}
              />
              {activeRun && (
                <p className="muted" id="message-active-run" role="status">
                  Wait for the active assistant run to finish before posting another message.
                </p>
              )}
              <button disabled={Boolean(activeRun) || startingRun || submittingTurn} type="submit">
                {activeRun ? 'Assistant active' : submittingTurn ? 'Sending and starting…' : 'Send and run'}
              </button>
            </form>
          )}
        </section>
      </section>
    </main>
  )
}
