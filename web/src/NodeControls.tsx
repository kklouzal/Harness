// The node a conversation, binding or cron job runs its tools on (spec 17.2).
import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import {
  decodeNodeList,
  decodeNodeSelection,
  multiUserDeviceWarning,
  multiUserEveryDeviceWarning,
  nodeFieldHelp,
  nodeFieldOptions,
  nodeFieldValue,
  nodeIdFromField,
  nodeOptionLabel,
  nodeRestrictionHelp,
  selectedNodeNote,
  type NodeAssignment,
  type NodeSelection,
  type NodeSummary,
} from './nodes.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { rememberFocus } from './focusRestore.ts'

const NODE_SELECTION_POLL_MS = 30_000

const selectionPath = (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/node-selection`

type ConversationNodeState = {
  selection: NodeSelection | null
  /** The last read failed. With no selection known the field says the node is unavailable, and with
   * one the notes say that its state may be out of date. */
  readFailure: string | null
  saving: boolean
  saveError: string | null
  choose: (nodeId: string | null) => void
  retry: () => void
}

/** The shown conversation's node. Online state changes with no event on this page, so it is reread
 * while the page is visible. A read in flight never overwrites a newer save, and none starts during
 * one: it could return the node from before the save, and starting it would disown the save's answer. */
export function useConversationNode({ conversationId, active, locked, request = api }: {
  conversationId: string | null
  active: boolean
  locked: boolean
  request?: typeof api
}): ConversationNodeState {
  const [selection, setSelection] = useState<NodeSelection | null>(null)
  const [readFailure, setReadFailure] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [saveError, setSaveError] = useState<string | null>(null)
  const generation = useRef(0)
  const savingRef = useRef(false)
  const lockedRef = useRef(locked)
  lockedRef.current = locked
  const poll = useRef<ReturnType<typeof pollWhileVisible> | null>(null)

  // A → B → A can leave two writes with the same conversation ID. Invalidate
  // the old generation at commit, including its error and focus cleanup.
  useLayoutEffect(() => {
    setSelection(null)
    setReadFailure(null)
    setSaveError(null)
    setSaving(false)
    savingRef.current = false
    generation.current += 1
  }, [conversationId])

  useEffect(() => {
    if (!active || !conversationId) return
    const controller = new AbortController()
    const refresh = async () => {
      if (savingRef.current) return
      const isCurrent = latestRequestGuard(generation, controller.signal)
      try {
        const loaded = decodeNodeSelection(await request<unknown>(selectionPath(conversationId), { signal: controller.signal }), conversationId)
        if (!isCurrent()) return
        setSelection(loaded)
        setReadFailure(null)
      } catch (failure) {
        if (isCurrent()) setReadFailure(failureText(failure, 'The node selection could not be read.'))
      }
    }
    poll.current = pollWhileVisible(refresh, () => NODE_SELECTION_POLL_MS, controller.signal)
    return () => controller.abort()
  }, [active, conversationId, request])

  async function choose(nodeId: string | null) {
    if (!conversationId || lockedRef.current || savingRef.current) return
    const isCurrent = latestRequestGuard(generation)
    // The Node field is disabled while its choice is saved.
    const restoreFocus = rememberFocus()
    savingRef.current = true
    setSaving(true)
    setSaveError(null)
    try {
      const saved = decodeNodeSelection(await request<unknown>(selectionPath(conversationId), jsonRequest({ nodeId }, 'PUT')), conversationId)
      if (isCurrent()) {
        setSelection(saved)
        setReadFailure(null)
      }
    } catch (failure) {
      if (isCurrent()) setSaveError(failureText(failure, 'The node could not be changed.'))
    } finally {
      if (isCurrent()) {
        savingRef.current = false
        setSaving(false)
        restoreFocus()
      }
    }
  }

  // The first render after a conversation change still holds the previous one's state.
  const shown = selection?.conversationId === conversationId ? selection : null
  return { selection: shown, readFailure, saving, saveError, choose: (nodeId) => void choose(nodeId),
    retry: () => {
      // The note with the button goes once the node is read.
      const restoreFocus = rememberFocus(() => document.getElementById('conversation-node'), { preventScroll: true })
      void poll.current?.refreshNow().then(restoreFocus)
    } }
}

/** The header's Node field, beside Provider, Model and Thinking. */
export function ConversationNodeField({ state, locked }: { state: ConversationNodeState; locked: boolean }) {
  const { selection, readFailure, saving, choose } = state
  if (!selection) {
    if (!readFailure) return null
    return <label className="conversation-selection-field" htmlFor="conversation-node" title={readFailure}>
      <span>Node</span>
      <select aria-describedby="conversation-node-read-error" aria-label="Node: unavailable" disabled id="conversation-node" value=""><option value="">Unavailable</option></select>
    </label>
  }
  if (selection.hidden) return null
  const label = nodeOptionLabel(selection.node)
  const described = [state.saveError && 'conversation-node-error', !selection.editable && selection.reason && 'conversation-node-reason',
    selectedNodeNote(selection.node) && 'conversation-node-note', readFailure && 'conversation-node-read-error'].filter(Boolean).join(' ')
  return <label className="conversation-selection-field" htmlFor="conversation-node">
    <span>Node</span>
    <select
      aria-describedby={described || undefined}
      aria-label={`Node: ${label}`}
      disabled={locked || saving || !selection.editable}
      id="conversation-node"
      onChange={(event) => choose(nodeIdFromField(event.target.value))}
      title={selection.reason ?? label}
      value={nodeFieldValue(selection.nodeId)}
    >
      {/* A read-only selection may name a device the list does not offer. */}
      {!selection.options.some((option) => option.id === selection.nodeId) && <option value={nodeFieldValue(selection.nodeId)}>{label}</option>}
      {selection.options.map((option) => <option key={option.id ?? 'harness'} value={nodeFieldValue(option.id)}>{nodeOptionLabel(option)}</option>)}
    </select>
  </label>
}

/** What the selection means now: why it cannot be changed, and what a device's state does to tool calls. */
export function ConversationNodeNotes({ state }: { state: ConversationNodeState }) {
  const { selection, readFailure, saveError } = state
  const reason = selection && !selection.hidden && !selection.editable ? selection.reason : null
  const note = selection && !selection.hidden ? selectedNodeNote(selection.node) : null
  return <>
    {saveError && <p className="provider-switch-error" id="conversation-node-error" role="alert">{saveError}</p>}
    {reason && <p className="provider-switch-note" id="conversation-node-reason">{reason}</p>}
    {note && <p className="provider-switch-note" id="conversation-node-note" role="status">{note}</p>}
    {!selection?.hidden && readFailure && <p className="provider-switch-note" id="conversation-node-read-error" role="status">
      {selection ? 'This node’s state may be out of date.' : 'Node unavailable.'} {readFailure}{' '}
      <button className="link-button" type="button" disabled={state.saving} onClick={state.retry}>Retry node status</button>
    </p>}
  </>
}

/** The Tools run on control of a binding or cron form. Only the web UI can change this node. */
export function NodeSelectField({ id, assignment, value, onChange, disabled = false, multiUser = false, coding = false, restricted = true, onRestrictedChange, request = api }: {
  id: string
  /** What the server last reported, so a saved node is shown even when the list cannot be read. */
  assignment: NodeAssignment
  value: string | null
  onChange: (nodeId: string | null) => void
  disabled?: boolean
  multiUser?: boolean
  /** A coding binding's conversations stay on Harness (spec 17.2), whatever is selected here. */
  coding?: boolean
  /** False lets the agent choose another node; only a binding offers this, through onRestrictedChange. */
  restricted?: boolean
  onRestrictedChange?: (restricted: boolean) => void
  request?: typeof api
}) {
  const [inventory, setInventory] = useState<{ savedId: string | null; nodes: NodeSummary[] } | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [error, setError] = useState<string | null>(null)
  const savedId = assignment.nodeId
  const nodes = inventory?.savedId === savedId ? inventory.nodes : null
  useEffect(() => {
    const controller = new AbortController()
    setError(null)
    void request<unknown>(`/api/nodes${savedId ? `?include=${encodeURIComponent(savedId)}` : ''}`, { signal: controller.signal })
      .then((loaded) => { if (!controller.signal.aborted) setInventory({ savedId, nodes: decodeNodeList(loaded) }) })
      .catch((failure) => { if (!controller.signal.aborted) setError(failureText(failure, 'The list of devices could not be read.')) })
    return () => controller.abort()
  }, [request, savedId, attempt])
  const chosen = (nodes ?? []).find((node) => node.id === value) ?? (assignment.nodeId === value ? assignment.node : null)
  const note = chosen ? selectedNodeNote(chosen) : null
  const helpId = `${id}-help`
  return <div className="node-select-field">
    <label htmlFor={id}>Tools run on</label>
    <select aria-describedby={helpId} disabled={disabled || coding && value === null} id={id} onChange={(event) => onChange(nodeIdFromField(event.target.value))} value={nodeFieldValue(value)}>
      {nodeFieldOptions(nodes, value, chosen).map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
    </select>
    <small className="muted" id={helpId}>{coding
      ? 'Coding conversations run on Harness in this release, because their worktree and git tools live there.'
      : nodeFieldHelp(restricted)}</small>
    {onRestrictedChange && !coding && <label className="checkbox-label"><input aria-describedby={`${id}-restricted-help`} aria-label="Restrict to this node only" checked={restricted} disabled={disabled} id={`${id}-restricted`} type="checkbox" onChange={(event) => onRestrictedChange(event.target.checked)} /><span>Restrict to this node only<small id={`${id}-restricted-help`}>{nodeRestrictionHelp(restricted)}</small></span></label>}
    {/* A read failure, not an invalid form: the saved node is kept and the form can still be saved. */}
    {error && <div className="node-select-note" role="alert">
      <span>{error}</span>{' '}
      <button type="button" className="link-button" disabled={disabled} onClick={() => {
        document.getElementById(id)?.focus()
        setAttempt(current => current + 1)
      }}>Retry nodes</button>
    </div>}
    {note && <small className="node-select-note" role="status">{note}</small>}
    {multiUser && !coding && (!restricted
      ? <p className="warning-notice node-select-warning" role="alert">{multiUserEveryDeviceWarning}</p>
      : value !== null && <p className="warning-notice node-select-warning" role="alert">{multiUserDeviceWarning(chosen?.label ?? 'that computer')}</p>)}
  </div>
}
