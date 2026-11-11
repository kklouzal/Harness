import { memo, useMemo, type FormEvent, type ReactNode } from 'react'
import type { Agent, Conversation } from './appTypes.ts'
import type { AttentionPage } from './notifications.ts'
import { workspaceClasses, type WorkspaceViewId } from './viewArchitecture.ts'
import { AgentSelector, ConfirmButton, CountBadge, WorkspaceEmptyState, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'
import { Icon } from './icons.tsx'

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
  attention: AttentionView
  selectedAgent: Agent | null
  selectedConversation: Conversation | null
  selectedConversationId: string | null
  loadingAgents: boolean
  loadingConversations: boolean
  editConversationTitle: string
  conversationEditStatus: string | null
  savingConversationId: string | null
  deletingConversationId: string | null
  selectedConversationMutating: boolean
  selectedAgentMutating: boolean
  conversationDeletionAllowed: boolean
  conversationDeletionLabel: string | undefined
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
  selectView: (view: WorkspaceViewId) => void
  openChannelConversation: (agentId: string, conversationId: string) => void
  /** The Chat page's Conversation/Coding switch. */
  modeSwitch: ReactNode
}

/** Conversation directory and per-conversation controls. Memoized so transcript
 * streaming and composer typing in the chat owner do not re-render the rail. */
export const ConversationRail = memo(function ConversationRail({
  agents, conversations, attention, selectedAgent, selectedConversation, selectedConversationId,
  loadingAgents, loadingConversations, editConversationTitle, conversationEditStatus, savingConversationId,
  deletingConversationId, selectedConversationMutating, selectedAgentMutating, conversationDeletionAllowed,
  conversationDeletionLabel, conversationDeletionMessage, conversationTitle, newConversationAgentId,
  creatingConversation, newConversationAgentMutating, setEditConversationTitle, setConversationTitle,
  setNewConversationAgentId, updateConversation, createConversation, createQuickConversation, deleteConversation,
  selectConversation, selectAgent, selectView, openChannelConversation, modeSwitch,
}: ConversationRailProps) {
  const page = attention.page
  // Badges come from the selected agent's pending set, never from page membership.
  const pendingConversations = useMemo(() => new Set(
    page?.agent?.agentId === selectedAgent?.id ? page?.agent?.pendingConversationIds : []), [page, selectedAgent?.id])
  // Device calls waiting for an approval, by conversation (the page lists every conversation holding one, up to 50).
  const approvals = page?.deviceConfirmations.conversations ?? []
  const approvalConversations = useMemo(() => new Set((page?.deviceConfirmations.conversations ?? [])
    .filter((item) => item.agentId === selectedAgent?.id).map((item) => item.conversationId)), [page, selectedAgent?.id])
  const approvalTotal = page?.deviceConfirmations.totalCount ?? 0
  const totalCount = page?.totalCount ?? 0
  return (
    <WorkspaceRail labelledBy="conversations-title">
      <WorkspaceHeader
        actions={<>
          <CountBadge count={conversations.length} label={`${conversations.length} ${conversations.length === 1 ? 'conversation' : 'conversations'}`} />
          {selectedAgent && <button aria-label={`New conversation with ${selectedAgent.name}`} className="rail-new-conversation" disabled={creatingConversation || selectedAgentMutating}
            onClick={createQuickConversation} title="Start a new conversation with this agent. Its first message becomes its title." type="button">
            <Icon name="plus" /><span>New</span></button>}
        </>}
        title="Conversations"
        titleId="conversations-title"
      />
      {modeSwitch}
      <AgentSelector agents={agents} id="chat-agent" loading={loadingAgents} onSelect={selectAgent} selectedAgentId={selectedAgent?.id ?? null} />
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
      {!selectedAgent && (
        <WorkspaceEmptyState description="Create an agent before starting a conversation." headingLevel="h3" title="No agent available">
          <button onClick={() => selectView('agents')} type="button">Go to Agents</button>
        </WorkspaceEmptyState>
      )}
      {selectedAgent && (
        <>
          <div className={workspaceClasses.list}>
            {loadingConversations && <p className="muted" role="status">Loading conversations…</p>}
            {!loadingConversations && conversations.length === 0 && <p className="muted">No conversations yet.</p>}
            {conversations.map((conversation) => (
              <button
                aria-current={conversation.id === selectedConversationId ? 'true' : undefined}
                className={`${workspaceClasses.row}${pendingConversations.has(conversation.id) || approvalConversations.has(conversation.id)
                  ? ' conversation-needs-input' : ''}`}
                key={conversation.id}
                onClick={() => selectConversation(conversation.id)}
                type="button"
              >
                <strong>{conversation.title}</strong>
                {pendingConversations.has(conversation.id) &&
                  <span className="needs-input-label">Needs input</span>}
                {approvalConversations.has(conversation.id) &&
                  <span className="needs-input-label">Needs approval</span>}
              </button>
            ))}
          </div>
          {selectedConversation && <ConversationManageControls
            conversationId={selectedConversation.id}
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
          <details className="conversation-controls">
            <summary>New conversation</summary>
            <form className="create-form" onSubmit={createConversation}>
              <label>
                Agent
                <select disabled={creatingConversation} required value={newConversationAgentId} onChange={(event) => setNewConversationAgentId(event.target.value)}>
                  {agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
                </select>
              </label>
              <label>Title<input disabled={creatingConversation} maxLength={200} placeholder="Optional: the first message titles it" value={conversationTitle} onChange={(e) => setConversationTitle(e.target.value)} /></label>
              <button disabled={creatingConversation || newConversationAgentMutating} type="submit">
                {creatingConversation ? 'Creating…' : 'Create conversation'}
              </button>
            </form>
          </details>
        </>
      )}
    </WorkspaceRail>
  )
})

/** Rename and delete for the selected conversation; shared by the conversation and project rails. */
export function ConversationManageControls({
  conversationId, editConversationTitle, conversationEditStatus, saving, deleting, saveDisabled, conversationDeletionAllowed,
  conversationDeletionLabel, conversationDeletionMessage, setEditConversationTitle, updateConversation, deleteConversation,
}: {
  conversationId: string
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
  return (
    <details className="conversation-controls">
      <summary>Manage selected</summary>
      <form className="edit-form" onSubmit={updateConversation}>
        <label>Title<input maxLength={200} required value={editConversationTitle} onChange={(e) => setEditConversationTitle(e.target.value)} /></label>
        <div className="form-actions">
          <button disabled={saveDisabled} type="submit">
            {saving ? 'Saving…' : 'Save title'}
          </button>
          {conversationEditStatus && <span role="status">{conversationEditStatus}</span>}
        </div>
        <ConfirmButton
          className="danger-button"
          confirmLabel="Confirm delete"
          disabled={!conversationDeletionAllowed}
          key={conversationId}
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
