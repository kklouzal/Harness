import { useId, useRef, useState, type KeyboardEvent } from 'react'
import { useFocusHandoffOnUnmount } from './cardFocus.ts'
import { countdownText, remainingText, useAnswerNow } from './answerDeadline.ts'
import { failureText } from './appApi.ts'
import { useCardAnswer } from './CardAnswer.tsx'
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
} from './deviceProtections.ts'

/** Targets shown before the rest fold under "more". */
const SHOWN_TARGETS = 4

/**
 * A device call that waits for the owner (docs/design/device-protections.md): what the agent wants to do and
 * why, on which device, and the command or path. Nothing runs without an explicit answer, and unanswered it declines by itself; the card disappears
 * when the conversation's snapshot no longer lists it. Add folder opens a depth picker with the deepest folder
 * (the narrowest approval) preselected.
 */
export function DeviceConfirmationCard({ confirmation }: { confirmation: DeviceConfirmation }) {
  const id = useId()
  const [requestError, setRequestError] = useState<string | null>(null)
  const [picking, setPicking] = useState(false)
  const scopes = deviceConfirmationScopes(confirmation)
  const [folder, setFolder] = useState<string | null>(() => defaultFolderChoice(scopes.folderChoices))
  const card = useRef<HTMLElement>(null)
  const { sending, status: answerStatus, locked, feedback, submit } = useCardAnswer(
    'device', confirmation.id, deviceConfirmationPath, deviceConfirmationStatusLabels, card)
  // Settled, the card leaves the transcript: focus it held goes to the next waiting card or the message box.
  useFocusHandoffOnUnmount(card)
  const toggle = useRef<HTMLButtonElement>(null)
  const now = useAnswerNow()
  // A local timer says nothing about an answer already dispatched. Wait for
  // the server receipt, including when the deadline passes during submission.
  const expired = !answerStatus && remainingText(confirmation.expiresAt, now) === 'Expired'
  const retired = locked || expired
  const disabled = sending !== null || retired
  const headline = deviceConfirmationHeadline(confirmation)
  const titleId = `${id}-title`
  const pickerId = `${id}-folders`
  const grantId = `${id}-grant`
  const granted = scopes.conversation ? conversationGrantFolders(confirmation) : []
  const reasons = [...new Set(confirmation.findings.map(finding => finding.reason))]
  const targets = [...new Set(confirmation.findings.flatMap(finding => finding.targets))].filter(target => target !== confirmation.summary)

  async function answer(decision: DeviceConfirmationDecision) {
    if (disabled || decision === 'folder' && folder === null) return
    setRequestError(null)
    const refusal = await submit(decision, deviceConfirmationBody(decision, folder),
      raw => readDeviceConfirmationAnswer(raw, confirmation.id, decision))
    if (refusal) setRequestError(failureText(refusal, 'The server refused this answer.'))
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

  const status = answerStatus ?? (expired ? 'Expired' : 'Waiting for you')
  const severe = headline === 'catastrophic'
  return <article aria-labelledby={titleId} className={`device-confirmation-card${severe ? ' severe' : ''}${retired ? ' settled' : ''}`}
    ref={card} tabIndex={-1}>
    <div className="device-confirmation-header">
      <strong>Device approval</strong>
      <span><span role="status">{status}</span> · <code>{confirmation.toolName}</code>
        {!retired && sending === null && <> · Declines by itself in <time dateTime={confirmation.expiresAt}>{countdownText(confirmation.expiresAt, now)}</time></>}</span>
    </div>
    <h3 className="device-confirmation-title" id={titleId}>{deviceActionKindLabels[headline]} on <strong>{confirmation.node}</strong></h3>
    {confirmation.subagent && <p className="device-confirmation-subagent muted">Asked by the subagent <strong>{confirmation.subagent}</strong></p>}
    {reasons.length === 1
      ? <p className="device-confirmation-reason">{reasons[0]}</p>
      : <ul className="device-confirmation-reason">{reasons.map(reason => <li key={reason}>{reason}</li>)}</ul>}
    <pre className="device-confirmation-summary"><code>{confirmation.summary}</code></pre>
    {targets.length > 0 && <TargetList targets={targets} />}
    {severe && !retired && <p className="device-confirmation-warning">This can make the device unusable. Approve only if you meant it.</p>}
    {requestError && <p className="error" role="alert">{requestError}</p>}
    {feedback}
    {expired && <p className="muted">The time to answer has passed. An unanswered request is declined, and nothing is run.</p>}
    {!retired && <div className="device-confirmation-actions">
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
    {granted.length > 0 && !retired && <p className="device-confirmation-grant muted" id={grantId}>
      For this conversation, deletes inside {granted.map((folder, index) => <span key={folder}>{index > 0 && ', '}<code>{folder}</code></span>)} run
      without asking.</p>}
    {picking && !retired && <fieldset className="device-confirmation-folders" disabled={disabled} id={pickerId} onKeyDown={closeOnEscape}>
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
