import { memo, useEffect, useLayoutEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { Icon } from './icons.tsx'
import { AgentActiveMemory } from './AgentActiveMemory.tsx'
import { AgentInstructionFiles } from './AgentInstructionFiles.tsx'
import { AGENT_PRONOUN_MAX_LENGTH, AGENT_PRONOUN_PRESETS, AGENT_PRONOUNS_MAX, AGENT_STEP_LIMIT_MAX, AGENT_STEP_LIMIT_MIN, AGENT_SYSTEM_PROMPT_MAX_BYTES, agentDraftIsDirty, agentNameTaken, agentPromptPreview, agentSystemPromptBytes, parseAgentPronouns, parseAgentStepLimit } from './agentView.ts'
import { ApiError, api, jsonRequest } from './appApi.ts'
import type { RequestGuard } from './appState.ts'
import type { Agent, Conversation } from './appTypes.ts'
import { decodeAgent } from './workspaceContracts.ts'
import type { ComposerSessionState } from './composerSession.ts'
import {
  describeLocalUnsentWork,
  knownConversationIdsForAgent,
  removeAgentFromComposerSession,
  removeConversationsFromComposerSession,
  summarizeAgentUnsentWork,
  type PendingAttachmentWork,
} from './unsentWork.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import {
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceEmptyState,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
  ConfirmButton,
  CountBadge,
} from './AppPrimitives.tsx'
import type { WorkspaceControls } from './workspaceControls.ts'
import { useDiscardConfirmation } from './DiscardChangesDialog.tsx'

// Names need not be unique (the server allows duplicates), but every agent selector lists names only.
// The editor always shows one input per allowed pronoun; blank ones are not saved.
function pronounEntries(pronouns: readonly string[]): string[] {
  return Array.from({ length: AGENT_PRONOUNS_MAX }, (_, index) => pronouns[index] ?? '')
}

const AGENT_NAME_TAKEN = 'Another agent already has this name. Agent lists show names only, so the two would look the same.'

type AgentsWorkspaceProps = {
  /** Whether the Agents view is shown. Hidden owners keep unsaved drafts. */
  active: boolean
  controls: WorkspaceControls
  agents: Agent[]
  loadingAgents: boolean
  /** The agent list failed to load: it is not empty, so nothing invites creating a first agent. */
  agentsLoadFailed?: boolean
  agentMutations: RequestGuard
  /** Read for the deletion warning only while the view is shown. */
  conversations: Conversation[]
  composerSession: ComposerSessionState
  pendingAttachmentWork: PendingAttachmentWork | null
}

/** Agent directory, creation and editing. Drafts survive switching views. */
export const AgentsWorkspace = memo(function AgentsWorkspace({
  active, controls, agents, loadingAgents, agentsLoadFailed = false, agentMutations, conversations, composerSession, pendingAttachmentWork,
}: AgentsWorkspaceProps) {
  const {
    selectedAgentIdRef: chatAgentIdRef, conversationsRef, composerSessionRef, agentMutationsRef, setAgents,
    setConversations, setSelectedConversationId, setComposerDrafts, setQueuedTurnsByConversation,
    setComposerConversations, setComposerSkills, acknowledgeContextControlChange, tryAcquireAgentMutation,
    releaseAgentMutation, resetConversationState, selectAgent, selectView,
  } = controls
  // Editor selection stays local: changing it must not navigate the chat owner.
  const [editingAgentId, setEditingAgentId] = useState<string | null>(null)
  const editingAgentIdRef = useRef(editingAgentId)
  const editorGenerationRef = useRef(0)
  const editDraftGenerationRef = useRef(0)
  const createDraftGenerationRef = useRef(0)
  const createFormGenerationRef = useRef(0)
  const activeRef = useRef(active)
  const editingAgent = agents.find((agent) => agent.id === editingAgentId) ?? null
  const [agentError, setAgentError] = useState<string | null>(null)
  const { confirmDiscard, dialog: discardDialog } = useDiscardConfirmation()
  // The editor draft a pending save carries; switching away then loses nothing.
  const savingDraftRef = useRef<{ agentId: string; draftGeneration: number } | null>(null)
  useLayoutEffect(() => { activeRef.current = active }, [active])
  function selectEditingAgent(agent: Agent | null) {
    const agentId = agent?.id ?? null
    if (editingAgentIdRef.current === agentId) return
    // Identity alone cannot distinguish leaving an editor and returning to it.
    // Advance before React commits so an earlier completion loses ownership at once.
    editDraftGenerationRef.current += 1
    editorGenerationRef.current += 1
    editingAgentIdRef.current = agentId
    setEditingAgentId(agentId)
    setEditAgentName(agent?.name ?? '')
    setEditSystemPrompt(agent?.systemPrompt ?? '')
    setEditStepLimit(agent?.stepLimit?.toString() ?? '')
    setEditPronouns(pronounEntries(agent?.pronouns ?? []))
    setAgentEditStatus(null)
    setAgentError(null)
  }
  useEffect(() => {
    if (!agents.some((agent) => agent.id === editingAgentId))
      selectEditingAgent(agents[0] ?? null)
  }, [agents, editingAgentId])

  const [agentName, setAgentName] = useState('')
  const [systemPrompt, setSystemPrompt] = useState('')
  const [createAgentOpen, setCreateAgentOpen] = useState(false)
  const [creatingAgent, setCreatingAgent] = useState(false)
  const creatingAgentRef = useRef(false)
  const [editAgentName, setEditAgentName] = useState('')
  const [editSystemPrompt, setEditSystemPrompt] = useState('')
  const [editStepLimit, setEditStepLimit] = useState('')
  const [editPronouns, setEditPronouns] = useState<string[]>(() => pronounEntries([]))
  const [savingAgentId, setSavingAgentId] = useState<string | null>(null)
  const [deletingAgentId, setDeletingAgentId] = useState<string | null>(null)
  const [agentEditStatus, setAgentEditStatus] = useState<string | null>(null)

  function changePronouns(pronouns: string[]) {
    editDraftGenerationRef.current += 1
    setEditPronouns(pronouns)
    setAgentEditStatus(null)
  }

  const editingAgentMutating = editingAgent ? agentMutations.has(editingAgent.id) : false
  const systemPromptBytes = useMemo(() => agentSystemPromptBytes(systemPrompt), [systemPrompt])
  const editSystemPromptBytes = useMemo(() => agentSystemPromptBytes(editSystemPrompt), [editSystemPrompt])
  const systemPromptTooLarge = systemPromptBytes > AGENT_SYSTEM_PROMPT_MAX_BYTES
  const editSystemPromptTooLarge = editSystemPromptBytes > AGENT_SYSTEM_PROMPT_MAX_BYTES
  const systemPromptLimitKiB = AGENT_SYSTEM_PROMPT_MAX_BYTES / 1024
  const parsedEditStepLimit = parseAgentStepLimit(editStepLimit)
  const editStepLimitError = 'error' in parsedEditStepLimit ? parsedEditStepLimit.error : null
  const parsedEditPronouns = parseAgentPronouns(editPronouns)
  const editPronounsError = 'error' in parsedEditPronouns ? parsedEditPronouns.error : null
  const newAgentNameTaken = agentNameTaken(agents, agentName, null)
  const editAgentNameTaken = agentNameTaken(agents, editAgentName, editingAgentId)
  const editingAgentDirty = editingAgent
    ? editStepLimitError !== null || editPronounsError !== null || agentDraftIsDirty(editingAgent, {
      name: editAgentName, systemPrompt: editSystemPrompt,
      stepLimit: 'value' in parsedEditStepLimit ? parsedEditStepLimit.value : null,
      pronouns: 'value' in parsedEditPronouns ? parsedEditPronouns.value : [],
    })
    : false

  useEffect(() => {
    if (!loadingAgents && !agentsLoadFailed && agents.length === 0) setCreateAgentOpen(true)
  }, [loadingAgents, agentsLoadFailed, agents.length])

  async function createAgent(event: FormEvent) {
    event.preventDefault()
    if (creatingAgentRef.current || systemPromptTooLarge) return
    creatingAgentRef.current = true
    const draftGeneration = createDraftGenerationRef.current
    const formGeneration = createFormGenerationRef.current
    const editorGeneration = editDraftGenerationRef.current
    const submittedName = agentName
    let acknowledged = false
    const clearSubmittedDraft = () => {
      if (createDraftGenerationRef.current !== draftGeneration) return false
      createDraftGenerationRef.current += 1
      setAgentName('')
      setSystemPrompt('')
      return true
    }
    setCreatingAgent(true)
    setAgentError(null)
    try {
      const response = await api<unknown>('/api/agents', jsonRequest({ name: agentName, systemPrompt }), () => { acknowledged = true })
      let created: Agent
      try { created = decodeAgent(response) } catch {
        // The 2xx means the agent exists; clearing the form prevents a duplicate.
        clearSubmittedDraft()
        setAgentError('The agent was created, but the server returned invalid agent data. Reload Harness to see it; do not create it again.')
        return
      }
      setAgents((current) => [...current, created]
        .sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id)))
      if (clearSubmittedDraft()) {
        if (createFormGenerationRef.current === formGeneration) setCreateAgentOpen(false)
        if (createFormGenerationRef.current === formGeneration
            && editDraftGenerationRef.current === editorGeneration) {
          selectEditingAgent(created)
          const focusGeneration = editDraftGenerationRef.current
          window.requestAnimationFrame(() => {
            if (activeRef.current && editDraftGenerationRef.current === focusGeneration)
              document.getElementById('edit-agent-name')?.focus()
          })
        }
      }
    } catch (reason) {
      if (acknowledged) {
        clearSubmittedDraft()
        setAgentError('The agent was created, but its response could not be read. Reload Harness to see it; do not create it again.')
      } else {
        const detail = reason instanceof Error ? reason.message : 'Could not create agent.'
        setAgentError(createDraftGenerationRef.current === draftGeneration
          ? detail : `Earlier creation for “${submittedName}” failed: ${detail}`)
      }
    } finally {
      creatingAgentRef.current = false
      setCreatingAgent(false)
    }
  }

  async function updateAgent(event: FormEvent) {
    event.preventDefault()
    if (!editingAgentId || editSystemPromptTooLarge || !('value' in parsedEditStepLimit) || !('value' in parsedEditPronouns)
        || !tryAcquireAgentMutation(editingAgentId)) return
    const stepLimit = parsedEditStepLimit.value
    const pronouns = parsedEditPronouns.value
    const agentId = editingAgentId
    const editorGeneration = editorGenerationRef.current
    const draftGeneration = editDraftGenerationRef.current
    const ownsEditor = () => editingAgentIdRef.current === agentId
      && editorGenerationRef.current === editorGeneration
    const ownsDraft = () => ownsEditor() && editDraftGenerationRef.current === draftGeneration
    const saving = { agentId, draftGeneration }
    savingDraftRef.current = saving
    let acknowledged = false
    setSavingAgentId(agentId)
    setAgentEditStatus(null)
    setAgentError(null)
    try {
      const response = await api<unknown>(
        `/api/agents/${encodeURIComponent(agentId)}`,
        jsonRequest({ name: editAgentName, systemPrompt: editSystemPrompt, stepLimit, pronouns }, 'PUT'),
        () => {
          acknowledged = true
          if (chatAgentIdRef.current === agentId) acknowledgeContextControlChange()
        },
      )
      let updated: Agent
      try {
        updated = decodeAgent(response)
        if (updated.id !== agentId) throw new Error('Agent update returned another agent.')
      } catch {
        if (ownsEditor())
          setAgentError('The agent was saved, but the server returned invalid agent data. Reload Harness to verify it.')
        return
      }
      setAgents((current) =>
        current.map((agent) => agent.id === updated.id ? updated : agent)
          .sort((a, b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id)),
      )
      if (ownsDraft()) {
        setEditAgentName(updated.name)
        setEditSystemPrompt(updated.systemPrompt)
        setEditStepLimit(updated.stepLimit?.toString() ?? '')
        setEditPronouns(pronounEntries(updated.pronouns))
        setAgentEditStatus('Saved.')
      }
    } catch (reason) {
      if (ownsEditor()) {
        setAgentError(acknowledged
          ? 'The agent was saved, but its response could not be read. Reload Harness to verify it.'
          // The route answers 404 with no body; the bare status says nothing a person can act on.
          : reason instanceof ApiError && reason.status === 404
            ? 'This agent no longer exists; it was deleted in another tab or session. Copy any edits you want to keep, then reload Harness.'
            : reason instanceof Error ? reason.message : 'Could not update agent.')
      }
    } finally {
      if (savingDraftRef.current === saving) savingDraftRef.current = null
      releaseAgentMutation(agentId)
      setSavingAgentId((current) => current === agentId ? null : current)
    }
  }

  /** Whether selecting another agent would discard edits that neither a save holds nor the agent has. */
  function editDraftAtRisk() {
    const saving = savingDraftRef.current
    return editingAgentDirty && !(saving !== null && saving.agentId === editingAgentIdRef.current
      && saving.draftGeneration === editDraftGenerationRef.current)
  }

  async function deleteAgent() {
    if (!editingAgent) return
    const agentId = editingAgent.id
    if (agentMutationsRef.current.has(agentId)) return
    const knownAgentConversations = conversationsRef.current.filter((conversation) => conversation.agentId === agentId)
    if (!tryAcquireAgentMutation(agentId)) return
    setDeletingAgentId(agentId)
    setAgentError(null)
    try {
      try {
        await api<void>(`/api/agents/${encodeURIComponent(agentId)}`, { method: 'DELETE' })
      } catch (reason) {
        // Already deleted elsewhere: the outcome the person asked for, so finish the local cleanup.
        if (!(reason instanceof ApiError && reason.status === 404)) throw reason
      }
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
      setComposerSkills((current) => removeConversationsFromComposerSession(
        { ...composerSessionRef.current, skills: current }, conversationIds,
      ).skills ?? {})
      setAgents((current) => current.filter((agent) => agent.id !== agentId))
      if (chatAgentIdRef.current === agentId) {
        setConversations([]); setSelectedConversationId(null); resetConversationState()
      }
    } catch (reason) {
      if (editingAgentIdRef.current === agentId)
        setAgentError(reason instanceof Error ? reason.message : 'Could not delete agent.')
    } finally {
      releaseAgentMutation(agentId)
      setDeletingAgentId((current) => current === agentId ? null : current)
    }
  }

  // The local unsent work this tab would lose is shown beside the button.
  const agentDeletionWarning = useMemo(() => {
    if (!active || !editingAgent) return { message: '', unsentWork: null }
    const localSummary = summarizeAgentUnsentWork(composerSession, editingAgent.id,
      conversations.filter((conversation) => conversation.agentId === editingAgent.id), pendingAttachmentWork)
    const unsentWork = localSummary.conversationCount === 0 ? null
      : `${localSummary.conversationCount} ${localSummary.conversationCount === 1 ? 'conversation has' : 'conversations have'} local unsent work: ${describeLocalUnsentWork(localSummary)} That local work will also be deleted.`
    return { message: `Permanently delete agent “${editingAgent.name}” with all of its conversations and history, its memory, its Cron jobs and its channel bindings?${unsentWork ? ` ${unsentWork}` : ''} This cannot be undone.`, unsentWork }
  }, [active, composerSession, conversations, editingAgent, pendingAttachmentWork])

  if (!active) return null
  return (
      <WorkspaceFrame
      labelledBy="agents-title"
      railLabel="Agents"
      selectionEmpty={!editingAgent && !loadingAgents}
      view="agents"
      rail={(
      <WorkspaceRail label="Agent directory">
        <WorkspaceHeader
          actions={<CountBadge count={agents.length} label={`${agents.length} ${agents.length === 1 ? 'agent' : 'agents'}`} />}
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
            createFormGenerationRef.current += 1
            const opening = !createAgentOpen
            setCreateAgentOpen(opening)
            window.requestAnimationFrame(() => document.getElementById(opening ? 'new-agent-name' : 'agent-create-toggle')?.focus())
          }}
          type="button"
        >
          <span className="rail-action-icon" aria-hidden="true"><Icon name="plus" /></span>
          <span><strong>Create agent</strong><small>Define a new assistant</small></span>
          <span className="row-arrow" aria-hidden="true">{createAgentOpen ? '−' : '›'}</span>
        </button>
        <div className="rail-form" hidden={!createAgentOpen} id="agent-create-panel">
          <WorkspaceSurfaceHeader
            actions={<button className="icon-button" aria-label="Close new agent form" onClick={() => {
              createFormGenerationRef.current += 1
              setCreateAgentOpen(false)
              window.requestAnimationFrame(() => document.getElementById('agent-create-toggle')?.focus())
            }} type="button">×</button>}
            description="Start with a name; instructions are optional."
            title="New agent"
          />
          <form aria-label="Create agent" className={workspaceClasses.form} onSubmit={createAgent}>
            <label htmlFor="new-agent-name">Name <span className="agent-required">required</span></label>
            <input aria-describedby={newAgentNameTaken ? 'new-agent-name-taken' : undefined} autoComplete="off" id="new-agent-name" maxLength={100} required value={agentName} onChange={(e) => { createDraftGenerationRef.current += 1; setAgentName(e.target.value) }} />
            {newAgentNameTaken && <small className="agent-name-taken" id="new-agent-name-taken">{AGENT_NAME_TAKEN}</small>}
            <label htmlFor="new-agent-prompt">System prompt <span className="agent-field-hint">optional</span></label>
            <textarea id="new-agent-prompt" aria-invalid={systemPromptTooLarge} aria-describedby="new-agent-prompt-size" rows={4} value={systemPrompt} onChange={(e) => { createDraftGenerationRef.current += 1; setSystemPrompt(e.target.value) }} />
            <div className={workspaceClasses.toolbar}>
              <small id="new-agent-prompt-size">{systemPromptBytes.toLocaleString()} / {AGENT_SYSTEM_PROMPT_MAX_BYTES.toLocaleString()} UTF-8 bytes ({systemPromptLimitKiB} KiB){systemPromptTooLarge ? ' — shorten the prompt to save.' : ''}</small>
              <button disabled={creatingAgent || deletingAgentId !== null || systemPromptTooLarge} type="submit">
                {creatingAgent ? 'Creating…' : 'Create agent'}
              </button>
            </div>
          </form>
        </div>
        <div className={workspaceClasses.list} aria-busy={loadingAgents}>
          {loadingAgents && <p className="muted" role="status">Loading agents…</p>}
          {!loadingAgents && agents.length === 0 && <p className="agent-list-empty">{agentsLoadFailed ? 'The agent list could not be read.' : 'No agents yet. Use the create form above to add your first.'}</p>}
          {agents.map((agent) => (
            <button
              aria-current={agent.id === editingAgentId ? 'true' : undefined}
              className={workspaceClasses.row}
              key={agent.id}
              onClick={() => confirmDiscard(agent.id !== editingAgentId && editDraftAtRisk(), () => selectEditingAgent(agent))}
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
        {discardDialog}
        {agentError && <p className="error workspace-feedback" role="alert">{agentError}</p>}
        {editingAgent ? (
          <>
            <form aria-labelledby="agent-editor-title" className="content-form" onSubmit={updateAgent}>
              <WorkspaceHeader
                titleId="agent-editor-title"
                title={editingAgent.name}
                eyebrow="Agent configuration"
                actions={<>
                  {/* Chat shows the agent as saved; an unsaved draft stays here (drafts survive switching views). */}
                  <button className="secondary-button" onClick={() => { selectAgent(editingAgent.id); selectView('chat') }} title={`Open Chat with ${editingAgent.name} selected`} type="button">Open chat</button>
                  <span className={editingAgentDirty ? 'agent-dirty' : 'agent-saved'} aria-live="polite">
                    {savingAgentId === editingAgent.id ? 'Saving…' : agentEditStatus ?? (editingAgentDirty ? 'Unsaved changes' : 'Up to date')}
                  </span>
                  <button disabled={editingAgentMutating || !editingAgentDirty || editSystemPromptTooLarge || editStepLimitError !== null || editPronounsError !== null} type="submit">
                    {savingAgentId === editingAgent.id ? 'Saving…' : 'Save changes'}
                  </button>
                </>}
              />
              <WorkspaceBody className="agent-editor-body">
                <section className={`${workspaceClasses.surface} agent-identity-surface`} aria-labelledby="agent-identity-title">
                  <WorkspaceSurfaceHeader description="The display name used throughout Harness." title="Identity" titleId="agent-identity-title" />
                  <label htmlFor="edit-agent-name">Agent name <span className="agent-required">required</span></label>
                  <input aria-describedby={editAgentNameTaken ? 'edit-agent-name-taken' : undefined} autoComplete="off" id="edit-agent-name" maxLength={100} required value={editAgentName} onChange={(e) => { editDraftGenerationRef.current += 1; setEditAgentName(e.target.value); setAgentEditStatus(null) }} />
                  {editAgentNameTaken && <small className="agent-name-taken" id="edit-agent-name-taken">{AGENT_NAME_TAKEN}</small>}
                </section>
                <section className={`${workspaceClasses.surface} agent-pronouns-surface`} aria-labelledby="agent-pronouns-title">
                  <WorkspaceSurfaceHeader description="Optional, up to three. In voice channels, Audience treats a line that uses one of them without a “you” as talk about the agent, not to it." title="Pronouns" titleId="agent-pronouns-title" />
                  <fieldset aria-describedby={editPronounsError ? 'edit-agent-pronouns-error' : undefined} className="agent-pronouns-fields">
                    <legend className="visually-hidden">Pronouns</legend>
                    {editPronouns.map((pronoun, index) => (
                      <input aria-invalid={editPronounsError !== null} aria-label={`Pronoun ${index + 1} of ${AGENT_PRONOUNS_MAX}`} autoCapitalize="none" autoComplete="off" id={`edit-agent-pronoun-${index + 1}`} key={index} maxLength={AGENT_PRONOUN_MAX_LENGTH * 2} spellCheck={false} value={pronoun}
                        onChange={(e) => changePronouns(editPronouns.map((entry, at) => at === index ? e.target.value : entry))} />
                    ))}
                  </fieldset>
                  <div aria-label="Pronoun presets" className="agent-pronoun-presets" role="group">
                    {AGENT_PRONOUN_PRESETS.map((preset) => (
                      <button className="secondary-button" key={preset.join('/')} onClick={() => changePronouns(pronounEntries(preset))} type="button">{preset.join('/')}</button>
                    ))}
                    <button className="secondary-button" disabled={editPronouns.every((entry) => entry === '')} onClick={() => changePronouns(pronounEntries([]))} type="button">Clear</button>
                  </div>
                  {editPronounsError && <small id="edit-agent-pronouns-error" role="alert">{editPronounsError}</small>}
                </section>
                <section className={`${workspaceClasses.surface} agent-prompt-surface`} aria-labelledby="agent-prompt-title">
                  <WorkspaceSurfaceHeader description="Core instructions applied to every conversation with this agent. It takes precedence over the instruction files below where they conflict." meta={`${editSystemPromptBytes.toLocaleString()} / ${AGENT_SYSTEM_PROMPT_MAX_BYTES.toLocaleString()} UTF-8 bytes (${systemPromptLimitKiB} KiB)`} title="System prompt" titleId="agent-prompt-title" />
                  <label className="visually-hidden" htmlFor="edit-agent-prompt">System prompt instructions</label>
                  <textarea id="edit-agent-prompt" aria-invalid={editSystemPromptTooLarge} aria-describedby={editSystemPromptTooLarge ? 'edit-agent-prompt-error' : undefined} placeholder="Describe the agent’s role, priorities, tone, and boundaries…" value={editSystemPrompt} onChange={(e) => { editDraftGenerationRef.current += 1; setEditSystemPrompt(e.target.value); setAgentEditStatus(null) }} />
                  {editSystemPromptTooLarge && <small id="edit-agent-prompt-error" role="alert">System prompt exceeds {systemPromptLimitKiB} KiB of UTF-8 text; shorten it to save.</small>}
                </section>
                <AgentInstructionFiles agentId={editingAgent.id} key={`instructions-${editingAgent.id}`} />
                <section className={`${workspaceClasses.surface} agent-limits-surface`} aria-labelledby="agent-limits-title">
                  <WorkspaceSurfaceHeader description="Applies to new runs on providers whose tool loop Harness runs (llama.cpp, vLLM, TensorFold). The last allowed call asks for a summary of status and next steps; tools in that reply do not run." title="Run limits" titleId="agent-limits-title" />
                  <label htmlFor="edit-agent-step-limit">Step limit (provider calls per run)</label>
                  <input aria-describedby={editStepLimitError ? 'edit-agent-step-limit-error' : 'edit-agent-step-limit-help'} aria-invalid={editStepLimitError !== null} autoComplete="off" id="edit-agent-step-limit" inputMode="numeric" max={AGENT_STEP_LIMIT_MAX} min={AGENT_STEP_LIMIT_MIN} placeholder="No limit" step={1} type="number" value={editStepLimit} onChange={(e) => { editDraftGenerationRef.current += 1; setEditStepLimit(e.target.value); setAgentEditStatus(null) }} />
                  {editStepLimitError
                    ? <small id="edit-agent-step-limit-error" role="alert">{editStepLimitError}</small>
                    : <small id="edit-agent-step-limit-help">Leave blank for no limit.</small>}
                </section>
                <AgentActiveMemory agentId={editingAgent.id} agentName={editingAgent.name} key={editingAgent.id} />
              </WorkspaceBody>
            </form>
            <section aria-label={`Delete ${editingAgent.name}`} className="agent-danger-zone">
              <div>
                <div>
                  <strong>Delete this agent</strong>
                  <p>Removes its conversations and history, its memory (wiki pages and saved memories), its Cron jobs and its channel bindings. Shared skills stay in the Skill Library.</p>
                  {agentDeletionWarning.unsentWork && <p className="error">{agentDeletionWarning.unsentWork}</p>}
                </div>
                <ConfirmButton key={editingAgent.id} className="danger-button" confirmLabel="Confirm delete" disabled={editingAgentMutating}
                  message={agentDeletionWarning.message} onConfirm={() => void deleteAgent()}>
                  {deletingAgentId === editingAgent.id ? 'Deleting…' : `Delete ${editingAgent.name}`}
                </ConfirmButton>
              </div>
            </section>
          </>
        ) : (
          <WorkspaceEmptyState
            description={loadingAgents ? 'The editor will be ready shortly.' : agentsLoadFailed ? 'The agent list could not be read. Check the connection and reload the page.' : 'Select an agent or create a new one.'}
            title={loadingAgents ? 'Loading agents…' : agentsLoadFailed ? 'Agents could not be loaded' : 'No agent selected'}
          />
        )}
      </WorkspaceContent>
    </WorkspaceFrame>
  )
})
