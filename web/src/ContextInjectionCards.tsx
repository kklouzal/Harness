import { memo, useState } from 'react'
import { inputSpanLabel, injectionCarrierText, type ContextInjection, type ContextInputSpan } from './contextInjections.ts'
import { formatDateTime } from './dateTime.ts'

/** One recorded injection: what was added, where it went, and the request that first carried it. */
export const ContextInjectionCard = memo(function ContextInjectionCard({ injection }: { injection: ContextInjection }) {
  // The text (up to 262,144 characters a card) enters the page when the card is opened, as reasoning and tool output do.
  const [open, setOpen] = useState(false)
  return (
    <details className="context-injection" data-carrier={injection.carrier} onToggle={(event) => setOpen(event.currentTarget.open)}>
      <summary>
        <span className="context-injection-tag">Injected</span>
        <strong>{injection.label}</strong>
        <small>{injectionCarrierText(injection.carrier)} · {injection.contentChars.toLocaleString()} chars
          {injection.providerRequest > 0 ? ` · request ${injection.providerRequest}` : ''} · <time dateTime={injection.createdAt}>{formatDateTime(injection.createdAt)}</time></small>
      </summary>
      {open && <pre>{injection.content}</pre>}
    </details>
  )
})

/** Harness-written text the bubble above already shows as if the user typed it. */
export const ContextInputSpanCard = memo(function ContextInputSpanCard({ span }: { span: ContextInputSpan }) {
  return (
    <details className="context-injection" data-carrier="input_span">
      <summary>
        <span className="context-injection-tag">In this message</span>
        <strong>{inputSpanLabel(span.origin)}</strong>
      </summary>
      {span.content && <pre>{span.content}</pre>}
    </details>
  )
})
