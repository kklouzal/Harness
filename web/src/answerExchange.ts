import { type api, ApiError, jsonRequest } from './appApi.ts'
import { isRecord } from './jsonValues.ts'

export type RequestKind = 'device' | 'mcp'
type Pending = { id: string; expiresAt: string }
export type AnswerState =
  | { phase: 'ready'; refusedFor?: symbol }
  | { phase: 'sending'; action: string }
  | { phase: 'checking' }
  | { phase: 'recorded'; label: string }
  | { phase: 'closed' | 'unknown' | 'pending'; message: string }

export type AnswerCard = Readonly<{
  conversationId: string
  expiresAt: string
  state: AnswerState
}>

type Route = (conversationId: string, id: string) => string
// The UI exchange is bounded like the other interactive requests behind the
// /api/ proxy. A lost POST, including a timeout, can only lead to a GET.
const exchangeTimeout = 60_000

/** Each conversation snapshot lists at most eight pending items of each kind.
 * Keep the receipt here as the same card moves between its tool row and the
 * live tail. The store never retains form contents or credentials. */
export function createAnswerExchange(request: typeof api, notify: () => void) {
  const cards = { device: new Map<string, AnswerCard>(), mcp: new Map<string, AnswerCard>() }
  const read = (kind: RequestKind, id: string) => cards[kind].get(id) ?? null
  const retain = (kind: RequestKind, conversationId: string | null, items: readonly Pending[]) => {
    const entries = cards[kind]
    for (const [id, card] of entries) {
      if (card.conversationId !== conversationId || !items.some(item => item.id === id && item.expiresAt === card.expiresAt))
        entries.delete(id)
    }
    if (conversationId) for (const { id, expiresAt } of items) {
      if (!entries.has(id)) entries.set(id, { conversationId, expiresAt, state: { phase: 'ready' } })
    }
  }
  // Compare the exact attempt, even after leaving and returning to the same
  // conversation. Repeated presses and late responses cannot replace it.
  const update = (kind: RequestKind, id: string, previous: AnswerCard, state: AnswerState): AnswerCard | null => {
    if (read(kind, id) !== previous) return null
    const next = { ...previous, state }
    cards[kind].set(id, next)
    notify()
    return next
  }
  async function send(kind: RequestKind, id: string, card: AnswerCard, route: Route, action: string,
    body: object, decodeLabel: (value: unknown) => string, origin: symbol): Promise<ApiError | null> {
    if (card.state.phase !== 'ready') return null
    const attempt = update(kind, id, card, { phase: 'sending', action })
    if (!attempt) return null
    try {
      const raw = await request<unknown>(route(card.conversationId, id), { ...jsonRequest(body), timeoutMilliseconds: exchangeTimeout })
      update(kind, id, attempt, { phase: 'recorded', label: decodeLabel(raw) })
    } catch (error) {
      if (error instanceof ApiError && (error.status === 400 || error.status === 409 && (kind === 'device' && error.code === 'folder_limit' || error.code === null)))
        return update(kind, id, attempt, { phase: 'ready', refusedFor: origin }) ? error : null
      if (error instanceof ApiError && (error.status === 404 || error.status === 409)) {
        update(kind, id, attempt, { phase: 'closed', message: error.message })
      } else {
        update(kind, id, attempt, { phase: 'unknown', message: 'Your answer may have reached the server. Check its status before trying again.' })
      }
    }
    return null
  }

  async function check(kind: RequestKind, id: string, card: AnswerCard, route: Route, labels: Readonly<Record<string, string>>) {
    if (card.state.phase !== 'closed' && card.state.phase !== 'unknown' && card.state.phase !== 'pending') return
    const attempt = update(kind, id, card, { phase: 'checking' })
    if (!attempt) return
    try {
      const raw = await request<unknown>(route(card.conversationId, id), { cache: 'no-store', timeoutMilliseconds: exchangeTimeout })
      if (!isRecord(raw) || raw.id !== id || typeof raw.status !== 'string') throw new Error('Unexpected answer receipt.')
      if (raw.status === 'pending') {
        update(kind, id, attempt, { phase: 'pending', message: 'The server still lists this request as pending. An earlier answer may still arrive.' })
        return
      }
      const label = Object.hasOwn(labels, raw.status) ? labels[raw.status]
        : raw.status === 'expired' ? 'Expired' : raw.status === 'cancelled' ? 'Cancelled' : null
      if (!label) throw new Error('Unexpected answer status.')
      update(kind, id, attempt, { phase: 'recorded', label })
    } catch {
      update(kind, id, attempt, { phase: 'unknown', message: 'The status could not be verified. Checking again will not resend your answer.' })
    }
  }
  const review = (kind: RequestKind, id: string, card: AnswerCard) => {
    // A fresh positive pending receipt permits a deliberate new choice.
    // The server conditionally accepts exactly one answer for this identity.
    if (card.state.phase === 'pending') update(kind, id, card, { phase: 'ready' })
  }
  return { read, retain, send, check, review }
}
