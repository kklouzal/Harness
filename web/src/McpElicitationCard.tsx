import { useContext, useEffect, useId, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { ApiError, failureText, jsonRequest } from './appApi.ts'
import {
  mcpElicitationAnswerText,
  mcpElicitationContent,
  mcpElicitationDraft,
  mcpElicitationErrorField,
  mcpFieldLabel,
  mcpFieldLooksSecret,
  mcpPaths,
  mcpRemainingText,
  mcpUrlPresentation,
  openMcpBrowserPage,
  readMcpElicitationAnswer,
  validateMcpElicitation,
  type McpElicitation,
  type McpElicitationAction,
  type McpElicitationDraft,
  type McpElicitationField,
  type McpElicitationStatus,
  type McpElicitationValue,
} from './mcp.ts'
import { McpLiveContext, useMcpToolElicitations, useMcpUnhostedElicitations } from './mcpLiveActivity.ts'

/** Radio buttons up to this many options; a select beyond. */
const MAX_RADIO_OPTIONS = 6
const answeredLabels: Record<McpElicitationStatus, string> = { accepted: 'Answer sent', declined: 'Declined', cancelled: 'Cancelled' }

/** The pending elicitations of one tool execution the transcript shows, beside its tool group. */
export function McpToolElicitations({ toolExecutionId }: { toolExecutionId: string }) {
  const items = useMcpToolElicitations(toolExecutionId)
  return <>{items.map(item => <McpElicitationCard elicitation={item} key={item.id} />)}</>
}

/** Pending elicitations whose tool execution is not in the shown transcript: at the end of the live tail. */
export function McpUnhostedElicitations() {
  const items = useMcpUnhostedElicitations()
  return <>{items.map(item => <McpElicitationCard elicitation={item} key={item.id} />)}</>
}

/** Seconds-resolution clock for the expiry countdown, ticking only while a card is shown. */
function useNow(): number {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1_000)
    return () => window.clearInterval(timer)
  }, [])
  return now
}

type Phase = 'edit' | 'review'

/**
 * One request of an MCP server for input during its tool call (MCP elicitation): the server is named, its
 * message is plain text, and nothing is sent without an explicit Accept (after a review of the values),
 * Decline or Cancel. A URL request is shown in full with its host emphasized and opened only on click.
 * The card disappears when the conversation's snapshot no longer lists the request.
 */
export function McpElicitationCard({ elicitation }: { elicitation: McpElicitation }) {
  const store = useContext(McpLiveContext)
  const id = useId()
  const fields = elicitation.fields ?? []
  const [phase, setPhase] = useState<Phase>('edit')
  const [draft, setDraft] = useState<McpElicitationDraft>(() => mcpElicitationDraft(fields))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [checked, setChecked] = useState(false)
  const [sending, setSending] = useState<McpElicitationAction | null>(null)
  const [settled, setSettled] = useState<McpElicitationStatus | null>(null)
  const [requestError, setRequestError] = useState<string | null>(null)
  const lifetime = useRef<AbortController | null>(null)
  const card = useRef<HTMLElement>(null)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => controller.abort()
  }, [])
  const now = useNow()
  const remaining = mcpRemainingText(elicitation.expiresAt, now)
  const expired = remaining === 'Expired'
  const disabled = sending !== null || settled !== null || expired || store === null
  const titleId = `${id}-title`
  const fieldId = (name: string) => `${id}-field-${encodeURIComponent(name)}`
  const focusLater = (selector: string) => window.requestAnimationFrame(() => card.current?.querySelector<HTMLElement>(selector)?.focus())

  const set = (name: string, value: McpElicitationValue) => {
    const next = { ...draft, [name]: value }
    setDraft(next)
    if (checked) setErrors(validateMcpElicitation(fields, next))
  }

  async function answer(action: McpElicitationAction) {
    const signal = lifetime.current?.signal
    const conversationId = store?.conversationId()
    if (!store || !conversationId || !signal || disabled) return
    const body = action === 'accept' && elicitation.mode === 'form' ? { action, content: mcpElicitationContent(fields, draft) } : { action }
    setSending(action); setRequestError(null)
    try {
      const result = readMcpElicitationAnswer(await store.request<unknown>(mcpPaths.elicitation(conversationId, elicitation.id),
        { ...jsonRequest(body), signal }), elicitation.id, action)
      if (signal.aborted) return
      setSettled(result.status)
      card.current?.focus()
    } catch (failure) {
      if (signal.aborted) return
      const field = mcpElicitationErrorField(failure, elicitation.fields)
      if (field !== null) {
        // The server refused a value: back to the form, at that field.
        setErrors({ [field]: failureText(failure, 'The server refused this value.') })
        setPhase('edit')
        focusLater(`#${CSS.escape(fieldId(field))}, [data-field-group="${CSS.escape(fieldId(field))}"] input`)
        return
      }
      setRequestError(failure instanceof ApiError && failure.status === 409
        ? `${failureText(failure, 'This request is no longer waiting for an answer.')} The server stopped waiting; nothing was sent.`
        : failureText(failure, 'The answer was not sent.'))
    } finally {
      if (!signal.aborted) setSending(null)
    }
  }

  const review = (event: FormEvent) => {
    event.preventDefault()
    setChecked(true)
    const problems = validateMcpElicitation(fields, draft)
    setErrors(problems)
    if (Object.keys(problems).length > 0) { focusLater('[aria-invalid="true"]'); return }
    setPhase('review')
    focusLater('.mcp-elicitation-review h4')
  }

  const status = settled ? answeredLabels[settled] : sending ? 'Sending…' : expired ? 'Expired' : 'Waiting for you'
  const secondary = <>
    <button className="secondary-button" disabled={disabled} onClick={() => void answer('decline')} type="button">
      {sending === 'decline' ? 'Declining…' : 'Decline'}</button>
    <button className="secondary-button" disabled={disabled} onClick={() => void answer('cancel')} type="button">
      {sending === 'cancel' ? 'Cancelling…' : 'Cancel'}</button>
  </>
  return <article aria-labelledby={titleId} className={`mcp-elicitation-card${settled || expired ? ' settled' : ''}`} ref={card} tabIndex={-1}>
    <div className="mcp-elicitation-header">
      <strong>MCP request</strong>
      <span><span role="status">{status}</span> · <code>{elicitation.toolName}</code>
        {!settled && !expired && <> · <time dateTime={elicitation.expiresAt}>{remaining}</time></>}</span>
    </div>
    <h3 className="mcp-elicitation-title" id={titleId}><code>{elicitation.serverName}</code> is asking</h3>
    <p className="mcp-elicitation-message">{elicitation.message}</p>
    {requestError && <p className="error" role="alert">{requestError}</p>}
    {expired && !settled && <p className="muted">This request expired; the server stopped waiting for an answer.</p>}
    {elicitation.mode === 'url'
      ? <McpUrlRequest disabled={disabled} elicitation={elicitation} onConsent={() => void answer('accept')} secondary={secondary} sending={sending} />
      : phase === 'edit'
        ? <form className="mcp-elicitation-form" noValidate onSubmit={review}>
          <p className="mcp-elicitation-note" role="note">MCP servers must not ask for passwords, API keys or other secrets. Decline if this asks for one.</p>
          <fieldset className="mcp-elicitation-fields" disabled={disabled}>
            <legend className="visually-hidden">{elicitation.serverName} asks for</legend>
            {fields.map(field => <ElicitationField error={errors[field.name]} field={field} id={fieldId(field.name)} key={field.name}
              onChange={value => set(field.name, value)} value={draft[field.name]} />)}
          </fieldset>
          <div className="mcp-elicitation-actions">
            <button className="primary-button" disabled={disabled} type="submit">Review answer</button>
            {secondary}
          </div>
        </form>
        : <section aria-labelledby={`${id}-review`} className="mcp-elicitation-review">
          <h4 id={`${id}-review`} tabIndex={-1}>Review what {elicitation.serverName} receives</h4>
          <dl>
            {fields.map(field => <div key={field.name}><dt>{mcpFieldLabel(field)}</dt><dd>{mcpElicitationAnswerText(field, draft)}</dd></div>)}
          </dl>
          <div className="mcp-elicitation-actions">
            <button className="primary-button" disabled={disabled} onClick={() => void answer('accept')} type="button">
              {sending === 'accept' ? 'Sending…' : 'Accept and send'}</button>
            <button className="secondary-button" disabled={disabled} type="button"
              onClick={() => { setPhase('edit'); focusLater('.mcp-elicitation-fields input, .mcp-elicitation-fields select') }}>Edit</button>
            {secondary}
          </div>
        </section>}
    <small className="mcp-elicitation-help">Decline tells the server you refuse; Cancel dismisses the request without an answer.</small>
  </article>
}

function McpUrlRequest({ elicitation, disabled, sending, onConsent, secondary }: {
  elicitation: McpElicitation; disabled: boolean; sending: McpElicitationAction | null; onConsent: () => void; secondary: ReactNode
}) {
  const shown = mcpUrlPresentation(elicitation.url!)
  if (shown === null) return <p className="error">This request’s address cannot be opened safely.</p>
  return <div className="mcp-elicitation-form">
    <p className="mcp-elicitation-label">It asks you to open this page in a new tab:</p>
    {/* Text only: never a link, image or frame, so nothing is fetched before an explicit click. */}
    <p className="mcp-elicitation-url"><span>{shown.before}</span><strong className="mcp-elicitation-host">{shown.host}</strong><span>{shown.after}</span></p>
    {shown.punycode && <p className="storage-warning" role="note">The site name uses international characters (<code>xn--</code>), which can
      imitate another site’s name. Check that <strong>{shown.host}</strong> is the site you expect.</p>}
    {shown.userInfo && <p className="storage-warning" role="note">The address puts a name before the site; the page actually opens on
      {' '}<strong>{shown.host}</strong>.</p>}
    {shown.insecure && <p className="storage-warning" role="note">This page is not encrypted (http). Only continue for a server on this computer you trust.</p>}
    <div className="mcp-elicitation-actions">
      <button className="primary-button" disabled={disabled} type="button" onClick={() => {
        // Opened synchronously inside the click; accepting means consent to open it, nothing more.
        if (openMcpBrowserPage(shown.href)) onConsent()
      }}>{sending === 'accept' ? 'Sending…' : 'Open and consent'}</button>
      {secondary}
    </div>
  </div>
}

function ElicitationField({ field, id, value, error, onChange }: {
  field: McpElicitationField; id: string; value: McpElicitationValue | undefined; error: string | undefined; onChange: (value: McpElicitationValue) => void
}) {
  const label = mcpFieldLabel(field)
  const secret = mcpFieldLooksSecret(field)
  const described = [error ? `${id}-error` : null, secret ? `${id}-secret` : null, field.description ? `${id}-help` : null]
    .filter(Boolean).join(' ') || undefined
  const marker = field.required && <span className="mcp-required"><span aria-hidden="true"> *</span><span className="visually-hidden"> (required)</span></span>
  const notes = <>
    {secret && <span className="mcp-elicitation-secret" id={`${id}-secret`}>This looks like a secret. Servers must not ask for one; decline unless you are sure.</span>}
    {error && <span className="field-error" id={`${id}-error`}>{error}</span>}
    {field.description && <small id={`${id}-help`}>{field.description}</small>}
  </>
  const invalid = error ? true : undefined
  if (field.type === 'boolean') return <div className="mcp-elicitation-field mcp-check">
    <input aria-describedby={described} checked={value === true} id={id} type="checkbox" onChange={event => onChange(event.target.checked)} />
    <div><label htmlFor={id}>{label}{marker}</label>{notes}</div>
  </div>
  const options = field.options ?? []
  if (field.type === 'multi_enum' || field.type === 'enum' && options.length <= MAX_RADIO_OPTIONS) {
    const multiple = field.type === 'multi_enum'
    const chosen = Array.isArray(value) ? value : []
    const choices = multiple || field.required ? options : [...options, { value: '', title: 'No answer' }]
    return <fieldset aria-describedby={described} aria-invalid={invalid} className="mcp-elicitation-field mcp-elicitation-choices" data-field-group={id}>
      <legend>{label}{marker}</legend>
      {choices.map((option, index) => <label className="checkbox-label" key={`${index}:${option.value}`}>
        <input checked={multiple ? chosen.includes(option.value) : value === option.value} name={id} type={multiple ? 'checkbox' : 'radio'}
          aria-invalid={invalid} onChange={event => onChange(multiple
            ? event.target.checked ? [...chosen, option.value] : chosen.filter(item => item !== option.value)
            : option.value)} />
        <span>{option.title || option.value}</span>
      </label>)}
      {notes}
    </fieldset>
  }
  const text = typeof value === 'string' ? value : ''
  const common = { 'aria-describedby': described, 'aria-invalid': invalid, 'aria-required': field.required || undefined, id }
  return <div className="mcp-elicitation-field mcp-field">
    <label htmlFor={id}>{label}{marker}</label>
    {field.type === 'enum'
      ? <select {...common} value={text} onChange={event => onChange(event.target.value)}>
        <option value="">{field.required ? 'Choose…' : 'No answer'}</option>
        {options.map(option => <option key={option.value} value={option.value}>{option.title || option.value}</option>)}
      </select>
      : <input {...common} autoCapitalize="none" autoComplete="off" spellCheck={false} value={text} onChange={event => onChange(event.target.value)}
        inputMode={field.type === 'integer' ? 'numeric' : field.type === 'number' ? 'decimal' : field.format === 'email' ? 'email' : field.format === 'uri' ? 'url' : undefined}
        placeholder={field.format === 'date-time' ? '2026-10-27T14:30:00Z' : undefined}
        type={field.format === 'email' ? 'email' : field.format === 'uri' ? 'url' : field.format === 'date' ? 'date' : 'text'} />}
    {notes}
  </div>
}
