import { memo, useMemo, type FormEvent, type ReactNode } from 'react'
import type { Agent, Conversation } from './appTypes.ts'
import type { AttentionPage } from './notifications.ts'
import { workspaceClasses, type WorkspaceViewId } from './viewArchitecture.ts'
import { CountBadge, WorkspaceEmptyState, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'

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
  conversationDeletionArmed: boolean
  conversationDeletionAriaLabel: string | undefined
  conversationTitle: string
  newConversationAgentId: string
  creatingConversation: boolean
  newConversationAgentMutating: boolean
  setEditConversationTitle: (value: string) => void
  setConversationTitle: (value: string) => void
  setNewConversationAgentId: (value: string) => void
  updateConversation: (event: FormEvent) => void
  createConversation: (event: FormEvent) => void
  confirmConversationDeletion: () => void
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
  conversationDeletionArmed, conversationDeletionAriaLabel, conversationTitle, newConversationAgentId,
  creatingConversation, newConversationAgentMutating, setEditConversationTitle, setConversationTitle,
  setNewConversationAgentId, updateConversation, createConversation, confirmConversationDeletion,
  selectConversation, selectAgent, selectView, openChannelConversation, modeSwitch,
}: ConversationRailProps) {
  const page = attention.page
  // Badges come from the selected agent's pending set, never from page membership.
  const pendingConversations = useMemo(() => new Set(
    page?.agent?.agentId === selectedAgent?.id ? page?.agent?.pendingConversationIds : []), [page, selectedAgent?.id])
  const totalCount = page?.totalCount ?? 0
  return (
    <WorkspaceRail labelledBy="conversations-title">
      <WorkspaceHeader
        actions={<CountBadge count={conversations.length} label={`${conversations.length} ${conversations.length === 1 ? 'conversation' : 'conversations'}`} />}
        title="Conversations"
        titleId="conversations-title"
      />
      {modeSwitch}
      <div className="chat-agent-selector">
        <label htmlFor="chat-agent">Agent</label>
        <select
          disabled={loadingAgents || agents.length === 0}
          id="chat-agent"
          onChange={(event) => selectAgent(event.target.value)}
          value={selectedAgent?.id ?? ''}
        >
          {!selectedAgent && <option disabled value="">
            {loadingAgents ? 'Loading agents…' : agents.length === 0 ? 'No agents available' : 'Select an agent'}
          </option>}
          {agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
        </select>
      </div>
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
                className={`${workspaceClasses.row}${pendingConversations.has(conversation.id) ? ' conversation-needs-input' : ''}`}
                key={conversation.id}
                onClick={() => selectConversation(conversation.id)}
                type="button"
              >
                <strong>{conversation.title}</strong>
                {pendingConversations.has(conversation.id) &&
                  <span className="needs-input-label">Needs input</span>}
              </button>
            ))}
          </div>
          {selectedConversation && <ConversationManageControls
            conversationDeletionAllowed={conversationDeletionAllowed}
            conversationDeletionAriaLabel={conversationDeletionAriaLabel}
            conversationDeletionArmed={conversationDeletionArmed}
            conversationEditStatus={conversationEditStatus}
            deleting={deletingConversationId === selectedConversation.id}
            editConversationTitle={editConversationTitle}
            confirmConversationDeletion={confirmConversationDeletion}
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
              <label>Title<input disabled={creatingConversation} maxLength={200} required value={conversationTitle} onChange={(e) => setConversationTitle(e.target.value)} /></label>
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
  editConversationTitle, conversationEditStatus, saving, deleting, saveDisabled, conversationDeletionAllowed,
  conversationDeletionArmed, conversationDeletionAriaLabel, setEditConversationTitle, updateConversation, confirmConversationDeletion,
}: {
  editConversationTitle: string
  conversationEditStatus: string | null
  saving: boolean
  deleting: boolean
  saveDisabled: boolean
  conversationDeletionAllowed: boolean
  conversationDeletionArmed: boolean
  conversationDeletionAriaLabel: string | undefined
  setEditConversationTitle: (value: string) => void
  updateConversation: (event: FormEvent) => void
  confirmConversationDeletion: () => void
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
        <button
          aria-label={conversationDeletionAriaLabel}
          className="danger-button"
          disabled={!conversationDeletionAllowed}
          onClick={confirmConversationDeletion}
          type="button"
        >
          {deleting
            ? 'Deleting…'
            : conversationDeletionArmed ? 'Confirm' : 'Delete conversation'}
        </button>
      </form>
    </details>
  )
}
