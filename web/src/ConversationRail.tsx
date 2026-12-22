import { memo, useEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { api } from './appApi.ts'
import { conversationSearchPath, decodeConversationSearch, decodeMessageSearch, messageSearchPath, type ConversationSearchHit, type ConversationDirectoryStatus, type MessageSearchHit } from './conversationCreation.ts'
import { formatDateTime } from './dateTime.ts'
import type { Agent, Conversation } from './appTypes.ts'
import { memoryRequestAttentionText, type AttentionPage } from './notifications.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { channelConversationBadge, type ChannelConversation } from './channelConversations.ts'
import { AgentSelector, ConfirmButton, CountBadge, WorkspaceEmptyState, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'
import { Icon } from './icons.tsx'
import { chatSetupCopy, type ChatSetupNeed, type ChatSetupTarget } from './chatSetup.ts'

/** The accepted bounded attention page and its navigation (owned by App). */
export type AttentionView = {
  page: AttentionPage | null
  /** The last reread failed; `page` is the previously accepted one. */
  stale: boolean
  cursor: string | null
  showPage: (cursor: string | null) => void
  retry: () => void
}

type ConversationRailProps = {
  agents: Agent[]
  conversations: Conversation[]
  /** The conversations a channel binding writes to, by conversation ID (empty for a User). */
  channelConversations: ReadonlyMap<string, ChannelConversation>
  attention: AttentionView
  selectedAgent: Agent | null
  selectedConversation: Conversation | null
  selectedConversationId: string | null
  loadingAgents: boolean
  /** The agent list could not be read: not the same as having no agent. */
  agentsLoadFailed: boolean
  loadingConversations: boolean
  directoryStatus: ConversationDirectoryStatus
  /** What a conversation still needs before it can start (chatSetup.ts): shown here on phones, where the rail is the
   * first thing seen; wider screens show it in the content pane, or here too while that pane shows a conversation. */
  setup: ChatSetupNeed | null
  administrator: boolean
  openSetup: (target: ChatSetupTarget) => void
  editConversationTitle: string
  conversationEditStatus: string | null
  savingConversationId: string | null
  deletingConversationId: string | null
  selectedConversationMutating: boolean
  selectedAgentMutating: boolean
  conversationDeletionAllowed: boolean
  conversationDeletionLabel: string | undefined
  deletionKey: string
  conversationDeletionMessage: () => string
  conversationTitle: string
  newConversationAgentId: string
  creatingConversation: boolean
  newConversationAgentMutating: boolean
  setEditConversationTitle: (value: string) => void
  setConversationTitle: (value: string) => void
  setNewConversationAgentId: (value: string) => void
  updateConversation: (event: FormEvent) => void
  createConversation: (event: FormEvent) => void
  /** Creates an untitled conversation of the selected agent in one step. */
  createQuickConversation: () => void
  deleteConversation: () => void
  selectConversation: (conversationId: string) => void
  selectAgent: (agentId: string) => void
  openChannelConversation: (agentId: string, conversationId: string) => void
  /** Opens Memory Wiki → Memory status for an agent whose memory request failed. */
  openMemoryStatus: (agentId: string) => void
  /** Opens a message-search hit's conversation at that message. */
  openMessageHit: (hit: MessageSearchHit) => void
  /** The Chat page's Conversation/Coding switch. */
  modeSwitch: ReactNode
}

/** Conversation directory and per-conversation controls. Memoized so transcript
 * streaming and composer typing in the chat owner do not re-render the rail. */
export const ConversationRail = memo(function ConversationRail({
  agents, conversations, channelConversations, attention, selectedAgent, selectedConversation, selectedConversationId,
  loadingAgents, agentsLoadFailed, loadingConversations, directoryStatus, setup, administrator, openSetup, editConversationTitle, conversationEditStatus, savingConversationId,
  deletingConversationId, selectedConversationMutating, selectedAgentMutating, conversationDeletionAllowed,
  conversationDeletionLabel, conversationDeletionMessage, deletionKey, conversationTitle, newConversationAgentId,
  creatingConversation, newConversationAgentMutating, setEditConversationTitle, setConversationTitle,
  setNewConversationAgentId, updateConversation, createConversation, createQuickConversation, deleteConversation,
  selectConversation, selectAgent, openChannelConversation, openMemoryStatus, openMessageHit, modeSwitch,
}: ConversationRailProps) {
  const page = attention.page
  const duplicateTitles = useMemo(() => {
    const seen = new Set<string>()
    const duplicates = new Set<string>()
    for (const { title } of conversations) {
      if (seen.has(title)) duplicates.add(title)
      else seen.add(title)
    }
    return duplicates
  }, [conversations])
  // Badges come from the selected agent's pending set, never from page membership.
  const pendingConversations = useMemo(() => new Set(
    page?.agent?.agentId === selectedAgent?.id ? page?.agent?.pendingConversationIds : []), [page, selectedAgent?.id])
  // Device calls waiting for an approval, by conversation (the page lists every conversation holding one, up to 50).
  const approvals = page?.deviceConfirmations.conversations ?? []
  const approvalConversations = useMemo(() => new Set((page?.deviceConfirmations.conversations ?? [])
    .filter((item) => item.agentId === selectedAgent?.id).map((item) => item.conversationId)), [page, selectedAgent?.id])
  const approvalTotal = page?.deviceConfirmations.totalCount ?? 0
  // Failed explicit memory requests, across agents (the newest 50 listed).
  const failedMemory = page?.memoryRequests.requests ?? []
  const failedMemoryTotal = page?.memoryRequests.totalCount ?? 0
  const totalCount = page?.totalCount ?? 0
  // Without a provider a new conversation is refused: the hint replaces the ways to start one.
  const providerNeeded = setup === 'provider' || setup === 'provider-choice'
  return (
    <WorkspaceRail labelledBy="conversations-title">
      <WorkspaceHeader
        actions={!loadingConversations && directoryStatus !== 'unavailable' && <CountBadge count={conversations.length} label={`${conversations.length} ${conversations.length === 1 ? 'conversation' : 'conversations'}`} />}
        title="Conversations"
        titleId="conversations-title"
      />
      {modeSwitch}
      <AgentSelector agents={agents} id="chat-agent" loading={loadingAgents} onSelect={selectAgent} selectedAgentId={selectedAgent?.id ?? null} />
      {selectedAgent && providerNeeded && <div className="chat-setup-rail" data-shown={selectedConversation ? 'always' : undefined}><ChatSetupNotice administrator={administrator} headingLevel="h3" need={setup!} open={openSetup} /></div>}
      {selectedAgent && !providerNeeded && directoryStatus === 'ready' && <div className="conversation-start">
        <button className="rail-new-conversation" disabled={loadingConversations || creatingConversation || selectedAgentMutating}
          onClick={createQuickConversation} title="Start a new conversation with this agent. Its first message becomes its title." type="button">
          <Icon name="plus" /><span>New conversation</span><span className="compact-new-chat">New chat</span>
          <span className="visually-hidden"> with {selectedAgent.name}</span>
        </button>
        <details className="conversation-controls">
          <summary aria-label="New conversation options" title="Choose an agent and optional title">
            <span>Options</span><span>New conversation options</span>
          </summary>
          <form className="create-form" onSubmit={createConversation}>
            {agents.length > 1 && <label>
              Agent for this chat
              <select disabled={creatingConversation} required value={newConversationAgentId} onChange={(event) => setNewConversationAgentId(event.target.value)}>
                {agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
              </select>
            </label>}
            <label>Title (optional)<input disabled={creatingConversation} maxLength={200} placeholder="Uses the first message" value={conversationTitle} onChange={(e) => setConversationTitle(e.target.value)} /></label>
            <button disabled={!newConversationAgentId || loadingConversations || creatingConversation || newConversationAgentMutating} type="submit">
              {creatingConversation ? 'Creating…' : 'Create conversation'}
            </button>
          </form>
        </details>
      </div>}
      {selectedAgent && <ConversationSearch open={openChannelConversation} openMessage={openMessageHit} selectedConversationId={selectedConversationId} />}
      {approvalTotal > 0 && <>
        <p className="context-label">Needs approval ({approvalTotal})</p>
        <div aria-label="Conversations with device actions waiting for approval" className={workspaceClasses.list}>
          {approvals.map((item) => (
            <button
              aria-current={item.conversationId === selectedConversationId ? 'true' : undefined}
              className={`${workspaceClasses.row} conversation-needs-input`}
              key={item.conversationId}
              onClick={() => openChannelConversation(item.agentId, item.conversationId)}
              type="button"
            >
              <span className="agent-list-copy">
                <strong>{item.conversationTitle}</strong>
                <small>{item.agentName}</small>
              </span>
              <span className="needs-input-label">{item.count === 1 ? 'Needs approval' : `${item.count} approvals`}</span>
            </button>
          ))}
        </div>
      </>}
      {failedMemoryTotal > 0 && <>
        <p className="context-label">Memory requests failed ({failedMemoryTotal})</p>
        <div aria-label="Memory requests that failed" className={workspaceClasses.list}>
          {failedMemory.map((request) => {
            const text = memoryRequestAttentionText(request)
            return <button
              className={`${workspaceClasses.row} conversation-needs-input`}
              key={request.id}
              onClick={() => openMemoryStatus(request.agentId)}
              title={text.next}
              type="button"
            >
              <span className="agent-list-copy">
                <strong>{text.title}</strong>
                <small>{request.agentName} · {text.next}</small>
              </span>
              <span className="needs-input-label">Review</span>
            </button>
          })}
        </div>
      </>}
      {(totalCount > 0 || attention.cursor !== null) && page && <>
        <p className="context-label">Needs input ({totalCount})</p>
        {attention.stale && <p className="muted" role="status">
          Could not refresh; showing the last loaded list.{' '}
          <button className="link-button" onClick={attention.retry} type="button">Retry</button>
        </p>}
        <div aria-label="Conversations needing input" className={workspaceClasses.list}>
          {page.pendingQuestions.map((question) => (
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
        {(attention.cursor !== null || page.previousCursor !== null || page.nextCursor !== null) &&
          <div aria-label="Needs input pages" className="needs-input-pages" role="group">
            {attention.cursor !== null && <button onClick={() => attention.showPage(null)} type="button">First</button>}
            {page.previousCursor !== null &&
              <button onClick={() => attention.showPage(page.previousCursor)} type="button">Previous</button>}
            {page.nextCursor !== null &&
              <button onClick={() => attention.showPage(page.nextCursor)} type="button">Next</button>}
          </div>}
      </>}
      {!selectedAgent && (loadingAgents
        ? <p className="muted" role="status">Loading agents…</p>
        : agentsLoadFailed
          ? <WorkspaceEmptyState description="The agent list could not be read, so no conversation can be shown. Check your connection and choose Retry loading agents." headingLevel="h3" title="Agents could not be loaded" />
          : <div className="chat-setup-rail"><ChatSetupNotice administrator={administrator} headingLevel="h3" need="agent" open={openSetup} /></div>
      )}
      {selectedAgent && (
        <>
          <div className={workspaceClasses.list}>
            {loadingConversations && <p className="muted" role="status">Loading conversations…</p>}
            {directoryStatus === 'unavailable' && <p className="muted" role="status">Conversation list unavailable</p>}
            {directoryStatus === 'ready' && !loadingConversations && conversations.length === 0 && <p className="muted">No conversations yet.</p>}
            {conversations.map((conversation) => (
              <button
                aria-current={conversation.id === selectedConversationId ? 'true' : undefined}
                className={`${workspaceClasses.row}${pendingConversations.has(conversation.id) || approvalConversations.has(conversation.id)
                  ? ' conversation-needs-input' : ''}`}
                key={conversation.id}
                onClick={() => selectConversation(conversation.id)}
                type="button"
              >
                <strong title={conversation.title}>{conversation.title}</strong>
                {duplicateTitles.has(conversation.title) && <small className="conversation-distinction">
                  {conversation.lastActivityAt && <>{formatDateTime(conversation.lastActivityAt)} · </>}
                  <span title={conversation.id}>#{conversation.id.slice(-6)}</span>
                </small>}
                {channelConversations.has(conversation.id) &&
                  <span className="channel-conversation-badge">{channelConversationBadge(channelConversations.get(conversation.id)!)}</span>}
                {pendingConversations.has(conversation.id) &&
                  <span className="needs-input-label">Needs input</span>}
                {approvalConversations.has(conversation.id) &&
                  <span className="needs-input-label">Needs approval</span>}
              </button>
            ))}
          </div>
          {selectedConversation && <ConversationManageControls
            deletionKey={deletionKey}
            savedTitle={selectedConversation.title}
            conversationDeletionAllowed={conversationDeletionAllowed}
            conversationDeletionLabel={conversationDeletionLabel}
            conversationDeletionMessage={conversationDeletionMessage}
            conversationEditStatus={conversationEditStatus}
            deleting={deletingConversationId === selectedConversation.id}
            editConversationTitle={editConversationTitle}
            deleteConversation={deleteConversation}
            saveDisabled={selectedConversationMutating || selectedAgentMutating}
            saving={savingConversationId === selectedConversation.id}
            setEditConversationTitle={setEditConversationTitle}
            updateConversation={updateConversation}
          />}
        </>
      )}
    </WorkspaceRail>
  )
})

/** What is missing before a conversation can start, and the way to it (chatSetup.ts). */
export function ChatSetupNotice({ need, administrator, open, headingLevel = 'h2' }: {
  need: ChatSetupNeed; administrator: boolean; open: (target: ChatSetupTarget) => void; headingLevel?: 'h2' | 'h3'
}) {
  const copy = chatSetupCopy(need, administrator)
  return <WorkspaceEmptyState description={copy.description} headingLevel={headingLevel} title={<>
    <span className="setup-symbol"><Icon name={need === 'agent' ? 'agent' : 'link'} /></span>
    {copy.title}
  </>}>
    <div className="chat-setup-actions">
      {copy.actions.map((action, index) => <button className={index === 0 ? undefined : 'secondary-button'} key={action.target}
        onClick={() => open(action.target)} type="button">{action.label}</button>)}
    </div>
  </WorkspaceEmptyState>
}

/**
 * Finds a conversation by title, or by the text of a message, across every agent of the account (GET
 * /api/conversations/search and …/message-search). Results replace nothing: they are listed under the box while it
 * holds text, and choosing one opens it (switching agent or mode as needed), a message hit at that message. Escape,
 * or clearing the box, closes them.
 */
function ConversationSearch({ open, openMessage, selectedConversationId }: {
  open: (agentId: string, conversationId: string) => void; openMessage: (hit: MessageSearchHit) => void; selectedConversationId: string | null
}) {
  const [query, setQuery] = useState('')
  const search = useRef<HTMLInputElement>(null)
  type Found = { query: string; titles: ConversationSearchHit[] | null; messages: MessageSearchHit[] | null; error: string | null }
  const [found, setFound] = useState<Found | null>(null)
  const [attempt, setAttempt] = useState(0)
  const text = query.trim()
  useEffect(() => {
    if (!text) { setFound(null); return }
    const controller = new AbortController()
    // A short pause, so a typed word is one pair of requests (titles and message text).
    const timer = window.setTimeout(() => {
      const read = <T,>(path: string, decode: (value: unknown) => T) => api<unknown>(path, { signal: controller.signal }).then(decode)
      Promise.allSettled([read(conversationSearchPath(text), decodeConversationSearch), read(messageSearchPath(text), decodeMessageSearch)])
        .then(([titles, messages]) => {
          if (controller.signal.aborted) return
          const failure = [titles, messages].find((result): result is PromiseRejectedResult => result.status === 'rejected')
          setFound({ query: text, titles: titles.status === 'fulfilled' ? titles.value : null,
            messages: messages.status === 'fulfilled' ? messages.value : null,
            error: failure ? failure.reason instanceof Error ? failure.reason.message : 'The search could not be run.' : null })
        })
    }, 250)
    return () => { window.clearTimeout(timer); controller.abort() }
  }, [text, attempt])
  const current = found?.query === text ? found : null
  const choose = (agentId: string, conversationId: string) => { open(agentId, conversationId); setQuery('') }
  const nothing = current !== null && current.error === null && current.titles?.length === 0 && current.messages?.length === 0
  return <div className="conversation-search" onKeyDown={event => {
    if (!query || event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229
      || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      setQuery('')
      search.current?.focus()
      return
    }
    if (event.key === 'Enter' && event.target === search.current) {
      event.preventDefault()
      event.currentTarget.querySelector<HTMLButtonElement>(`button.${workspaceClasses.row}`)?.click()
      return
    }
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return
    const hits = event.currentTarget.querySelectorAll<HTMLButtonElement>(`button.${workspaceClasses.row}`)
    if (!hits.length) return
    event.preventDefault()
    const index = Array.from(hits).indexOf(event.target as HTMLButtonElement)
    const next = event.key === 'ArrowDown' ? index + 1 : index < 0 ? hits.length - 1 : index - 1
    const destination = hits[next] ?? search.current
    destination?.focus()
  }}>
    <input aria-label="Search titles and messages of all agents' conversations" maxLength={100} onChange={(event) => setQuery(event.target.value)}
      placeholder="Search chats" ref={search} title="Search titles and messages across all agents" type="search" value={query} />
    {text && <div aria-label="Search results" className={workspaceClasses.list} role="group">
      <p className="context-label">Results across all agents</p>
      {!current && <p className="muted" role="status">Searching…</p>}
      {current?.error && <p className="muted" role="alert">
        {current.titles ? 'Message search failed.' : current.messages ? 'Title search failed.' : 'Search failed.'} {current.error}{' '}
        <button className="link-button" type="button" onClick={() => {
          search.current?.focus()
          setFound(null)
          setAttempt(value => value + 1)
        }}>Retry search</button>
      </p>}
      {nothing && <p className="muted" role="status">No title or message contains “{text}”.</p>}
      {current && !nothing && !current.error && <span className="visually-hidden" role="status">
        {current.titles?.length} title matches and {current.messages?.length} message matches. Use the arrow keys to browse or Enter to open the first match.
      </span>}
      {current?.titles && current.titles.length > 0 && <p className="context-label">Titles</p>}
      {current?.titles?.map((hit) => <button aria-current={hit.id === selectedConversationId ? 'true' : undefined} className={workspaceClasses.row}
        key={hit.id} onClick={() => choose(hit.agentId, hit.id)} type="button">
        <span className="agent-list-copy"><strong>{hit.title}</strong><small>{hit.agentName}{hit.projectId ? ' · coding' : ''}</small></span>
      </button>)}
      {current?.messages && current.messages.length > 0 && <p className="context-label">Messages</p>}
      {current?.messages?.map((hit) => <button className={`${workspaceClasses.row} conversation-search-message`} key={hit.messageId}
        onClick={() => { openMessage(hit); setQuery('') }} title={`Open at this message · ${hit.role === 'user' ? 'You' : hit.agentName}, ${formatDateTime(hit.createdAt)}`} type="button">
        <span className="agent-list-copy"><strong>{hit.title}</strong>
          <small>{hit.agentName}{hit.projectId ? ' · coding' : ''} · {hit.role === 'user' ? 'you' : 'reply'} · {formatDateTime(hit.createdAt)}</small>
          <small className="conversation-search-snippet">{hit.snippet}</small></span>
      </button>)}
    </div>}
  </div>
}

/** Rename and delete for the selected conversation; shared by the conversation and project rails. */
export function ConversationManageControls({
  deletionKey, savedTitle, editConversationTitle, conversationEditStatus, saving, deleting, saveDisabled, conversationDeletionAllowed,
  conversationDeletionLabel, conversationDeletionMessage, setEditConversationTitle, updateConversation, deleteConversation,
}: {
  deletionKey: string
  savedTitle: string
  editConversationTitle: string
  conversationEditStatus: string | null
  saving: boolean
  deleting: boolean
  saveDisabled: boolean
  conversationDeletionAllowed: boolean
  conversationDeletionLabel: string | undefined
  conversationDeletionMessage: () => string
  setEditConversationTitle: (value: string) => void
  updateConversation: (event: FormEvent) => void
  deleteConversation: () => void
}) {
  const changed = editConversationTitle !== savedTitle
  return (
    <details className="conversation-controls">
      <summary title="Rename or delete this conversation">Manage selected</summary>
      <form className="edit-form" onSubmit={updateConversation}>
        <label>Title<input maxLength={200} required value={editConversationTitle} onChange={(e) => setEditConversationTitle(e.target.value)} /></label>
        <div className="form-actions">
          <button disabled={saveDisabled || !changed || !editConversationTitle.trim()} type="submit">
            {saving ? 'Saving…' : 'Save title'}
          </button>
          {changed && <button className="secondary-button" disabled={saveDisabled}
            onClick={() => setEditConversationTitle(savedTitle)} type="button">Reset title</button>}
          {conversationEditStatus && <span role="status">{conversationEditStatus}</span>}
        </div>
        <ConfirmButton
          className="danger-button"
          confirmLabel="Confirm delete"
          disabled={!conversationDeletionAllowed}
          key={deletionKey}
          label={conversationDeletionLabel}
          message={conversationDeletionMessage}
          onConfirm={deleteConversation}
        >
          {deleting ? 'Deleting…' : 'Delete conversation'}
        </ConfirmButton>
      </form>
    </details>
  )
}
