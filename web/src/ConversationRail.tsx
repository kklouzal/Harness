import { memo, useEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { api } from './appApi.ts'
import { conversationSearchPath, decodeConversationSearch, decodeMessageSearch, messageSearchPath, type ConversationSearchHit, type MessageSearchHit } from './conversationCreation.ts'
import { formatDate, formatDateTime, formatTime } from './dateTime.ts'
import type { Agent, Conversation } from './appTypes.ts'
import { memoryRequestAttentionText, questionConversations, type AttentionPage } from './notifications.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { channelConversationBadge, type ChannelConversation } from './channelConversations.ts'
import type { ConversationDirectoryView } from './conversationDirectory.ts'
import { ProjectSection, type ProjectSectionProps } from './ProjectSection.tsx'
import { ConfirmButton, WorkspaceEmptyState, WorkspaceRail } from './AppPrimitives.tsx'
import { withinLoadedPages } from './chatSelection.ts'
import { CHATS_LIST } from './listOrder.ts'
import { attachReorder, type RowMove } from './listReorder.ts'
import { NewButton, OrderFailure, reorderGrip, SortByActivity, type ListOrder } from './RailOrder.tsx'
import { useStableCallback } from './workspaceControls.ts'
import { onMousePress } from './earlyReads.ts'
import { useFocusAfter } from './focusRestore.ts'
import { Icon } from './icons.tsx'
import { chatSetupCopy, type ChatSetupNeed, type ChatSetupTarget } from './chatSetup.ts'
import { LazyView, splitView } from './ViewLoading.tsx'

const RelatedMessages = splitView(() => import('./RelatedMessages.tsx').then((module) => module.RelatedMessages))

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
  /** The Chats section: chats of every agent, newest activity first or in the person's own order (chatSelection.ts listedChats). */
  chats: readonly Conversation[]
  directory: Pick<ConversationDirectoryView<Conversation>, 'status' | 'ownOrder' | 'reachesBackTo' | 'older'>
  /** What the person moved in the lists. */
  order: ListOrder
  showOlder: () => void
  /** The Projects section. */
  projects: Omit<ProjectSectionProps, 'agents' | 'newProject' | 'order' | 'selectedConversationId'>
  /** The conversations a channel binding writes to, by conversation ID (empty for a User). */
  channelConversations: ReadonlyMap<string, ChannelConversation>
  attention: AttentionView
  selectedConversationId: string | null
  /** The agent list could not be read: not the same as having no agent. */
  agentsLoadFailed: boolean
  loadingConversations: boolean
  /** What a conversation still needs before it can start (chatSetup.ts): shown here on phones, where the rail is the
   * first thing seen; wider screens show it in the content pane, or here too while that pane shows a conversation. */
  setup: ChatSetupNeed | null
  administrator: boolean
  openSetup: (target: ChatSetupTarget) => void
  /** A conversation is being created, or the only agent is being changed. */
  creating: boolean
  /** Asks which agent to chat with; with one agent the conversation is created at once. */
  newConversation: () => void
  newProject: () => void
  openConversation: (conversationId: string) => void
  /** The mouse went down on a conversation's row: what it shows can be read before the click opens it. */
  pressConversation: (conversationId: string) => void
  /** Opens Memory Wiki → Memory status for an agent whose memory request failed. */
  openMemoryStatus: (agentId: string) => void
  /** Opens a message-search hit's conversation at that message. */
  openMessageHit: (hit: MessageSearchHit) => void
  /** What the last project action did. */
  notice: ReactNode
  /** Rename and delete for the selected conversation. */
  manageControls: ReactNode
}

/** When a chat was last active: the time today, else the day. */
function activityLabel(conversation: Conversation): string {
  const at = conversation.lastActivityAt ?? conversation.createdAt
  if (!at) return ''
  return new Date(at).toDateString() === new Date().toDateString() ? formatTime(at) : formatDate(at)
}

/** The rail in the page, which RailDivider.tsx makes wider or narrower. */
export const CONVERSATION_RAIL_ID = 'conversation-rail'

/**
 * The one conversation list: what waits for the person, projects with their coding conversations, and the chats of
 * every agent. Projects, a project's conversations and chats can be moved by hand (listReorder.ts). The chosen conversation decides whether the page shows the coding controls. Memoized so transcript
 * streaming and composer typing in the chat owner do not re-render it.
 */
export const ConversationRail = memo(function ConversationRail({
  agents, chats, directory, order, showOlder, projects, channelConversations, attention, selectedConversationId, agentsLoadFailed, loadingConversations,
  setup, administrator, openSetup, creating, newConversation, newProject, openConversation, pressConversation, openMemoryStatus, openMessageHit, notice, manageControls,
}: ConversationRailProps) {
  const page = attention.page
  const agentNames = useMemo(() => new Map(agents.map((agent) => [agent.id, agent.name])), [agents])
  const onlyAgent = agents.length === 1 ? agents[0]! : null
  // With one agent its name on every row would say nothing.
  const rows = useMemo(() => {
    const listed = chats.map((conversation) => ({ conversation,
      detail: [onlyAgent ? null : agentNames.get(conversation.agentId), activityLabel(conversation)].filter(Boolean).join(' · ') }))
    const seen = new Map<string, number>()
    const looks = (row: typeof listed[number]) => JSON.stringify([row.conversation.title, row.detail])
    for (const row of listed) seen.set(looks(row), (seen.get(looks(row)) ?? 0) + 1)
    // Two rows that would read the same are told apart by their IDs.
    return listed.map((row) => ({ ...row, alike: seen.get(looks(row))! > 1 }))
  }, [agentNames, chats, onlyAgent])
  // Badges come from the pending set of all agents, never from page membership.
  const pendingConversations = useMemo(() => new Set(page?.pendingConversationIds), [page])
  // Device calls waiting for an approval, by conversation (the page lists every conversation holding one, up to 50).
  const approvals = page?.deviceConfirmations.conversations ?? []
  const approvalConversations = useMemo(() => new Set(page?.deviceConfirmations.conversations.map((item) => item.conversationId)), [page])
  const approvalTotal = page?.deviceConfirmations.totalCount ?? 0
  // Failed explicit memory requests, across agents (the newest 50 listed).
  const failedMemory = page?.memoryRequests.requests ?? []
  const failedMemoryTotal = page?.memoryRequests.totalCount ?? 0
  const totalCount = page?.totalCount ?? 0
  // Without a provider a new conversation is refused: the hint replaces the way to start one.
  const providerNeeded = setup === 'provider' || setup === 'provider-choice'
  const focusAfterOlder = useFocusAfter(directory.older.loading)
  // The projects arrive beside the first chats: both sections appear together, so neither pushes the other away. A later
  // read of the projects (Retry) leaves the chats in place.
  const projectsStatus = projects.coding.projects?.status
  const [projectsRead, setProjectsRead] = useState(false)
  if (!projectsRead && (projectsStatus === 'loaded' || projectsStatus === 'failed')) setProjectsRead(true)
  const loading = loadingConversations || directory.status === 'ready' && !projectsRead
  const readOlder = () => { focusAfterOlder(); showOlder() }
  const list = useRef<HTMLDivElement>(null)
  const [announcement, setAnnouncement] = useState('')
  const moved = useStableCallback((move: RowMove) => {
    order.mover.move(move.list, { id: move.id, after: move.after })
    setAnnouncement(`Moved ${move.name} to place ${move.place} of ${move.total}.`)
  })
  useEffect(() => attachReorder(list.current!, moved), [moved])
  return (
    <WorkspaceRail className="conversation-rail" id={CONVERSATION_RAIL_ID} labelledBy="conversations-title">
      <h2 className="visually-hidden" id="conversations-title">Conversations</h2>
      {agents.length > 0 && providerNeeded && <div className="chat-setup-rail" data-shown={selectedConversationId ? 'always' : undefined}><ChatSetupNotice administrator={administrator} headingLevel="h3" need={setup!} open={openSetup} /></div>}
      {agents.length > 0 && <ConversationSearch open={openConversation} openMessage={openMessageHit} selectedConversationId={selectedConversationId} />}
      {notice}
      <span className="visually-hidden" role="status">{announcement}</span>
      <div className={workspaceClasses.list} ref={list}>
      {approvalTotal > 0 && <>
        <h3 className="context-label">Needs approval ({approvalTotal})</h3>
        <div aria-label="Conversations with device actions waiting for approval">
          {approvals.map((item) => (
            <button
              aria-current={item.conversationId === selectedConversationId ? 'true' : undefined}
              className={`${workspaceClasses.row} conversation-needs-input`}
              key={item.conversationId}
              onClick={() => openConversation(item.conversationId)}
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
        <h3 className="context-label">Memory requests failed ({failedMemoryTotal})</h3>
        <div aria-label="Memory requests that failed">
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
        <h3 className="context-label">Needs input ({totalCount})</h3>
        {attention.stale && <p className="muted" role="status">
          Could not refresh; showing the last loaded list.{' '}
          <button className="link-button" onClick={attention.retry} type="button">Retry</button>
        </p>}
        <div aria-label="Conversations needing input">
          {questionConversations(page.pendingQuestions).map(({ question, count }) => (
            <button
              aria-current={question.conversationId === selectedConversationId
                ? 'true' : undefined}
              className={`${workspaceClasses.row} conversation-needs-input`}
              key={question.conversationId}
              onClick={() => openConversation(question.conversationId)}
              type="button"
            >
              <span className="agent-list-copy">
                <strong>{question.conversationTitle}</strong>
                <small>{question.agentName}{count > 1 ? ` · ${count} open questions` : ''}</small>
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
      {agents.length === 0 ? loading
        ? <p className="muted" role="status">Loading conversations…</p>
        : agentsLoadFailed
          ? <WorkspaceEmptyState description="The agent list could not be read, so no conversation can be shown. Check your connection and choose Retry loading agents." headingLevel="h3" title="Agents could not be loaded" />
          : <div className="chat-setup-rail"><ChatSetupNotice administrator={administrator} headingLevel="h3" need="agent" open={openSetup} /></div>
      : <>
        {!loading && <ProjectSection {...projects} agents={agents} newProject={newProject} order={order} selectedConversationId={selectedConversationId} />}
        <section aria-labelledby="chats-title" className="rail-section" data-reorder-list={CHATS_LIST}>
          <div className="rail-section-heading">
            <h3 className="context-label" id="chats-title">Chats</h3>
            {!providerNeeded && <NewButton dialog={!onlyAgent} disabled={creating} icon="chat" onClick={newConversation} what="conversation"
              title={onlyAgent ? `Start a new conversation with ${onlyAgent.name}. Its first message becomes its title.` : 'Choose an agent and start a new conversation'} />}
            {directory.ownOrder && <SortByActivity list={CHATS_LIST} name="chats" order={order} />}
          </div>
          <OrderFailure list={CHATS_LIST} order={order} />
          {loading ? <p className="muted" role="status">Loading conversations…</p>
            : directory.status === 'failed' && rows.length === 0 ? <p className="muted" role="status">Conversation list unavailable</p>
            : rows.length === 0 && directory.reachesBackTo === null && <p className="muted">No chats yet.</p>}
          {!loading && rows.map(({ conversation, detail, alike }) => (
            <button
              {...reorderGrip}
              aria-current={conversation.id === selectedConversationId ? 'true' : undefined}
              className={`${workspaceClasses.row} conversation-row${pendingConversations.has(conversation.id) || approvalConversations.has(conversation.id)
                ? ' conversation-needs-input' : ''}`}
              data-reorder-extra={withinLoadedPages(conversation, directory.reachesBackTo, directory.ownOrder) ? undefined : ''}
              data-reorder-id={conversation.id}
              key={conversation.id}
              onClick={() => openConversation(conversation.id)}
              onPointerDown={onMousePress(() => pressConversation(conversation.id))}
              type="button"
            >
              <Icon name="chat" />
              <span className="agent-list-copy">
                <strong title={conversation.title}>{conversation.title}</strong>
                <small>{detail}{alike && <span title={conversation.id}> · #{conversation.id.slice(-6)}</span>}</small>
              </span>
              {(channelConversations.has(conversation.id) || pendingConversations.has(conversation.id) || approvalConversations.has(conversation.id))
                && <span className="conversation-row-badges">
                  {channelConversations.has(conversation.id) &&
                    <span className="channel-conversation-badge">{channelConversationBadge(channelConversations.get(conversation.id)!)}</span>}
                  {pendingConversations.has(conversation.id) &&
                    <span className="needs-input-label">Needs input</span>}
                  {approvalConversations.has(conversation.id) &&
                    <span className="needs-input-label">Needs approval</span>}
                </span>}
            </button>
          ))}
          {!loading && directory.older.error && <p className="muted" role="alert">Older chats could not be loaded. {directory.older.error}{' '}
            <button className="link-button" onClick={readOlder} type="button">Retry</button></p>}
          {!loading && directory.reachesBackTo !== null && !directory.older.error && <button className="link-button rail-more" onClick={readOlder} type="button">
            {directory.older.loading ? 'Loading older chats…' : 'Show older'}</button>}
        </section>
      </>}
      </div>
      {manageControls}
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
 * holds text, and choosing one opens it, a message hit at that message. An agent's name finds its conversations. Escape,
 * or clearing the box, closes them. The last row asks for related messages (RelatedMessages.tsx): only a press does, or
 * Enter when nothing was found.
 */
function ConversationSearch({ open, openMessage, selectedConversationId }: {
  open: (conversationId: string) => void; openMessage: (hit: MessageSearchHit) => void; selectedConversationId: string | null
}) {
  const [query, setQuery] = useState('')
  const search = useRef<HTMLInputElement>(null)
  type Found = { query: string; titles: ConversationSearchHit[] | null; messages: MessageSearchHit[] | null; error: string | null }
  const [found, setFound] = useState<Found | null>(null)
  const [attempt, setAttempt] = useState(0)
  // The text whose related messages were asked for. Other text forgets it, also when it comes back.
  const [related, setRelated] = useState<string | null>(null)
  const text = query.trim()
  useEffect(() => {
    setRelated(null)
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
  const choose = (conversationId: string) => { open(conversationId); setQuery('') }
  const messageRow = (hit: MessageSearchHit) => <button className={`${workspaceClasses.row} conversation-search-message`} key={hit.messageId}
    onClick={() => { openMessage(hit); setQuery('') }} title={`Open at this message · ${hit.role === 'user' ? 'You' : hit.agentName}, ${formatDateTime(hit.createdAt)}`} type="button">
    <span className="agent-list-copy"><strong>{hit.title}</strong>
      <small>{hit.agentName}{hit.projectId ? ' · coding' : ''} · {hit.role === 'user' ? 'you' : 'reply'} · {formatDateTime(hit.createdAt)}</small>
      <small className="conversation-search-snippet">{hit.snippet}</small></span>
  </button>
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
    <input aria-label="Search titles, agents and messages of all conversations" maxLength={100} onChange={(event) => setQuery(event.target.value)}
      placeholder="Search conversations" ref={search} title="Search titles, agent names and messages" type="search" value={query} />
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
      {nothing && <p className="muted" role="status">No title, agent or message contains “{text}”.</p>}
      {current && !nothing && !current.error && <span className="visually-hidden" role="status">
        {current.titles?.length} title matches and {current.messages?.length} message matches. Use the arrow keys to browse or Enter to open the first match.
      </span>}
      {current?.titles && current.titles.length > 0 && <p className="context-label">Titles</p>}
      {current?.titles?.map((hit) => <button aria-current={hit.id === selectedConversationId ? 'true' : undefined} className={workspaceClasses.row}
        key={hit.id} onClick={() => choose(hit.id)} type="button">
        <span className="agent-list-copy"><strong>{hit.title}</strong><small>{hit.agentName}{hit.projectId ? ' · coding' : ''}</small></span>
      </button>)}
      {current?.messages && current.messages.length > 0 && <p className="context-label">Messages</p>}
      {current?.messages?.map(messageRow)}
      {current?.messages && (related === text
        ? <LazyView label="Related messages"><RelatedMessages query={text} row={messageRow} shown={current.messages} /></LazyView>
        : <button className={`${workspaceClasses.row} conversation-search-related`} onClick={(event) => {
          setRelated(text)
          event.stopPropagation() // It opens nothing: on a phone the list stays.
        }} onFocus={RelatedMessages.prepare} onPointerEnter={RelatedMessages.prepare} type="button">
          <span className="agent-list-copy"><strong>Find related messages</strong><small>By meaning or some of the words</small></span>
        </button>)}
    </div>}
  </div>
}

/** Rename and delete for the selected conversation, a chat or a coding one. */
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
