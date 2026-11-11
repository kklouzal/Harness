import { useContext, useEffect, useId, useRef, useState, type KeyboardEvent } from 'react'
import { useFocusHandoffOnUnmount } from './cardFocus.ts'
import { remainingText, useNow } from './answerDeadline.ts'
import { ApiError, failureText, jsonRequest } from './appApi.ts'
import {
  conversationGrantFolders,
  defaultFolderChoice,
  deviceActionKindLabels,
  deviceConfirmationBody,
  deviceConfirmationHeadline,
  deviceConfirmationPath,
  deviceConfirmationScopes,
  deviceConfirmationStatusLabels,
  readDeviceConfirmationAnswer,
  type DeviceConfirmation,
  type DeviceConfirmationDecision,
  type DeviceConfirmationStatus,
} from './deviceProtections.ts'
import { McpLiveContext } from './mcpLiveActivity.ts'

/** Targets shown before the rest fold under "more". */
const SHOWN_TARGETS = 4

/**
 * A device call that waits for the owner (docs/design/device-protections.md): what the agent wants to do and
 * why, on which device, and the command or path. Nothing runs without an explicit answer; the card disappears
 * when the conversation's snapshot no longer lists it. Add folder opens a depth picker with the deepest folder
 * (the narrowest approval) preselected.
 */
export function DeviceConfirmationCard({ confirmation }: { confirmation: DeviceConfirmation }) {
  const store = useContext(McpLiveContext)
  const id = useId()
  const [sending, setSending] = useState<DeviceConfirmationDecision | null>(null)
  const [settled, setSettled] = useState<DeviceConfirmationStatus | null>(null)
  const [requestError, setRequestError] = useState<string | null>(null)
  const [picking, setPicking] = useState(false)
  const scopes = deviceConfirmationScopes(confirmation)
  const [folder, setFolder] = useState<string | null>(() => defaultFolderChoice(scopes.folderChoices))
  const lifetime = useRef<AbortController | null>(null)
  const card = useRef<HTMLElement>(null)
  // Settled, the card leaves the transcript: focus it held goes to the next waiting card or the message box.
  useFocusHandoffOnUnmount(card)
  const toggle = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => controller.abort()
  }, [])
  const now = useNow()
  const remaining = remainingText(confirmation.expiresAt, now)
  const expired = remaining === 'Expired'
  const disabled = sending !== null || settled !== null || expired || store === null
  const headline = deviceConfirmationHeadline(confirmation)
  const titleId = `${id}-title`
  const pickerId = `${id}-folders`
  const grantId = `${id}-grant`
  const granted = scopes.conversation ? conversationGrantFolders(confirmation) : []
  const reasons = [...new Set(confirmation.findings.map(finding => finding.reason))]
  const targets = [...new Set(confirmation.findings.flatMap(finding => finding.targets))].filter(target => target !== confirmation.summary)

  async function answer(decision: DeviceConfirmationDecision) {
    const signal = lifetime.current?.signal
    const conversationId = store?.conversationId()
    if (!store || !conversationId || !signal || disabled || decision === 'folder' && folder === null) return
    setSending(decision); setRequestError(null)
    try {
      const status = readDeviceConfirmationAnswer(await store.request<unknown>(deviceConfirmationPath(conversationId, confirmation.id),
        { ...jsonRequest(deviceConfirmationBody(decision, folder)), signal }), confirmation.id, decision)
      if (signal.aborted) return
      setSettled(status)
      setPicking(false)
      card.current?.focus()
    } catch (failure) {
      if (signal.aborted) return
      setRequestError(failure instanceof ApiError && failure.status === 409
        ? failureText(failure, 'This request is no longer waiting for an answer.')
        : failureText(failure, 'The answer was not sent.'))
    } finally {
      if (!signal.aborted) setSending(null)
    }
  }

  const openPicker = (open: boolean) => {
    setPicking(open)
    window.requestAnimationFrame(() => open
      ? card.current?.querySelector<HTMLInputElement>(`#${CSS.escape(pickerId)} input:checked`)?.focus()
      : toggle.current?.focus())
  }
  const closeOnEscape = (event: KeyboardEvent) => {
    if (event.key !== 'Escape') return
    event.preventDefault()
    openPicker(false)
  }

  const status = settled ? deviceConfirmationStatusLabels[settled] : sending ? 'Sending…' : expired ? 'Expired' : 'Waiting for you'
  const severe = headline === 'catastrophic'
  return <article aria-labelledby={titleId} className={`device-confirmation-card${severe ? ' severe' : ''}${settled || expired ? ' settled' : ''}`}
    ref={card} tabIndex={-1}>
    <div className="device-confirmation-header">
      <strong>Device approval</strong>
      <span><span role="status">{status}</span> · <code>{confirmation.toolName}</code>
        {!settled && !expired && <> · <time dateTime={confirmation.expiresAt}>{remaining}</time></>}</span>
    </div>
    <h3 className="device-confirmation-title" id={titleId}>{deviceActionKindLabels[headline]} on <strong>{confirmation.node}</strong></h3>
    {reasons.length === 1
      ? <p className="device-confirmation-reason">{reasons[0]}</p>
      : <ul className="device-confirmation-reason">{reasons.map(reason => <li key={reason}>{reason}</li>)}</ul>}
    <pre className="device-confirmation-summary"><code>{confirmation.summary}</code></pre>
    {targets.length > 0 && <TargetList targets={targets} />}
    {severe && !settled && !expired && <p className="device-confirmation-warning">This can make the device unusable. Approve only if you meant it.</p>}
    {requestError && <p className="error" role="alert">{requestError}</p>}
    {expired && !settled && <p className="muted">This request expired; nothing was run.</p>}
    {!settled && !expired && <div className="device-confirmation-actions">
      <button className="primary-button" disabled={disabled} onClick={() => void answer('once')} type="button">
        {sending === 'once' ? 'Approving…' : 'Approve once'}</button>
      {scopes.conversation && <button aria-describedby={grantId} className="secondary-button" disabled={disabled}
        onClick={() => void answer('conversation')} type="button">
        {sending === 'conversation' ? 'Approving…' : 'Approve for this conversation'}</button>}
      {scopes.folderChoices.length > 0 && <button aria-controls={picking ? pickerId : undefined} aria-expanded={picking} className="secondary-button"
        disabled={disabled} onClick={() => openPicker(!picking)} ref={toggle} type="button">Add folder <span aria-hidden="true">▾</span></button>}
      <button className="secondary-button" disabled={disabled} onClick={() => void answer('decline')} type="button">
        {sending === 'decline' ? 'Denying…' : 'Deny'}</button>
    </div>}
    {granted.length > 0 && !settled && !expired && <p className="device-confirmation-grant muted" id={grantId}>
      For this conversation, deletes inside {granted.map((folder, index) => <span key={folder}>{index > 0 && ', '}<code>{folder}</code></span>)} run
      without asking.</p>}
    {picking && !settled && !expired && <fieldset className="device-confirmation-folders" disabled={disabled} id={pickerId} onKeyDown={closeOnEscape}>
      <legend>Approve deletes inside this folder on {confirmation.node} from now on</legend>
      {scopes.folderChoices.map(choice => <label className="checkbox-label" key={choice}>
        <input checked={folder === choice} name={pickerId} onChange={() => setFolder(choice)} type="radio" value={choice} />
        <code>{choice}</code>
      </label>)}
      <small>It is saved to the device’s approved folders, where you can remove it.</small>
      <div className="device-confirmation-actions">
        <button className="primary-button" disabled={disabled || folder === null} onClick={() => void answer('folder')} type="button">
          {sending === 'folder' ? 'Adding…' : 'Add folder and approve'}</button>
        <button className="secondary-button" onClick={() => openPicker(false)} type="button">Cancel</button>
      </div>
    </fieldset>}
  </article>
}

function TargetList({ targets }: { targets: string[] }) {
  const shown = targets.slice(0, SHOWN_TARGETS), rest = targets.slice(SHOWN_TARGETS)
  return <div className="device-confirmation-targets">
    <span>{targets.length === 1 ? 'Target' : 'Targets'}</span>
    <ul>{shown.map(target => <li key={target}><code>{target}</code></li>)}</ul>
    {rest.length > 0 && <details>
      <summary>{rest.length} more</summary>
      <ul>{rest.map(target => <li key={target}><code>{target}</code></li>)}</ul>
    </details>}
  </div>
}
