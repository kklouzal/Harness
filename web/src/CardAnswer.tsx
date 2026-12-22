import { useContext, useState, useSyncExternalStore, type RefObject } from 'react'
import { AnswerClock } from './answerDeadline.ts'
import type { RequestKind } from './answerExchange.ts'
import { McpLiveContext } from './mcpLiveActivity.ts'
import { serverNow } from './serverClock.ts'

const idle = () => () => {}

/** A single decision belongs to the live request even when its card is remounted.
 * Only field-level or other explicit refusals go back to the caller for editing. */
export function useCardAnswer<Status extends string>(kind: RequestKind, id: string,
  route: (conversationId: string, id: string) => string, labels: Record<Status, string>, element: RefObject<HTMLElement | null>) {
  const store = useContext(McpLiveContext)
  const [origin] = useState(() => Symbol())
  const clock = useContext(AnswerClock)
  const card = useSyncExternalStore(store?.subscribe ?? idle, () => store?.answers.read(kind, id) ?? null)
  const state = card?.state
  const status = state?.phase === 'recorded' ? state.label : state?.phase === 'sending' ? 'Sending…'
    : state?.phase === 'checking' ? 'Checking…' : state?.phase === 'closed' ? 'Closed'
    : state?.phase === 'unknown' ? 'Answer unconfirmed' : state?.phase === 'pending' ? 'Pending' : null
  const elapsed = () => !card || Date.parse(card.expiresAt) <= serverNow(clock, Date.now())
  // Focus the card before disabling its controls. A response arriving later
  // must leave the user wherever they moved while the request was in flight.
  const focus = () => {
    if (element.current?.contains(document.activeElement)) element.current.focus({ preventScroll: true })
  }
  const submit = async (action: string, body: object, decode: (value: unknown) => Status, open?: () => boolean) => {
    if (!store || !card || card.state.phase !== 'ready' || store.answers.read(kind, id) !== card || elapsed()) return null
    // Consent and opening a URL share this one deadline and admission check.
    // The opener must run synchronously in the user gesture.
    if (open && !open()) return null
    focus()
    const refusal = await store.answers.send(kind, id, card, route, action, body, raw => labels[decode(raw)], origin)
    return element.current ? refusal : null
  }
  // The original form owns detailed field errors. A remount can still report
  // the refusal without storing the form or any rejected values.
  const feedback = state?.phase === 'ready' && state.refusedFor && state.refusedFor !== origin
    ? <p className="error" role="alert">The server refused your previous answer. Review the request and try again.</p>
    : store && card && state && 'message' in state && <div className="card-answer-feedback">
    <p className="muted" role={state.phase === 'pending' ? 'status' : 'alert'}>{state.message}</p>
    <div className="form-actions">
      <button className="secondary-button" onClick={() => { focus(); void store.answers.check(kind, id, card, route, labels) }}
        type="button">Check status</button>
      {state.phase === 'pending' && !elapsed() && <button className="secondary-button" type="button"
        onClick={() => { if (!elapsed()) { focus(); store.answers.review(kind, id, card) } }}>Review choices</button>}
    </div>
  </div>
  return {
    sending: state?.phase === 'sending' ? state.action : null,
    locked: !state || state.phase !== 'ready' && state.phase !== 'sending',
    status, feedback, submit,
  }
}
