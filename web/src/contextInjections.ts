import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { isRecord } from './jsonValues.ts'
import { pollWhileVisible } from './visiblePolling.ts'

/** Text Harness added to the model's input that the transcript does not show as such. */
export type ContextInjection = {
  id: string
  runId: string | null
  providerRequest: number
  kind: string
  label: string
  carrier: string
  anchorKind: 'none' | 'message' | 'tool'
  anchorId: string | null
  position: 'before' | 'after'
  content: string
  contentChars: number
  createdAt: string
}

/** A user row's text as the agent has it: one Harness wrote, or one that reached the agent while it worked, with its label. */
export type ContextInputSpan = { messageId: string; origin: string; content: string }

type ContextInjectionPage = { injections: ContextInjection[]; inputSpans: ContextInputSpan[]; nextSequence: number | null; lastSequence: number }

const text = (value: unknown): value is string => typeof value === 'string'
const nullableText = (value: unknown): value is string | null => value === null || text(value)

function decodeInjection(value: unknown): ContextInjection & { sequence: number } {
  if (!isRecord(value) || !text(value.id) || !nullableText(value.runId) || typeof value.providerRequest !== 'number'
    || typeof value.sequence !== 'number' || !text(value.kind) || !text(value.label) || !text(value.carrier)
    || (value.anchorKind !== 'none' && value.anchorKind !== 'message' && value.anchorKind !== 'tool')
    || !nullableText(value.anchorId) || (value.position !== 'before' && value.position !== 'after')
    || !text(value.content) || typeof value.contentChars !== 'number' || !text(value.createdAt))
    throw new Error('Invalid context injection response; refresh the page.')
  return { id: value.id, sequence: value.sequence, runId: value.runId, providerRequest: value.providerRequest, kind: value.kind,
    label: value.label, carrier: value.carrier, anchorKind: value.anchorKind, anchorId: value.anchorId, position: value.position,
    content: value.content, contentChars: value.contentChars, createdAt: value.createdAt }
}

export function decodeContextInjectionPage(value: unknown): ContextInjectionPage {
  if (!isRecord(value) || !Array.isArray(value.injections) || !Array.isArray(value.inputSpans)
    || !(value.nextSequence === null || typeof value.nextSequence === 'number'))
    throw new Error('Invalid context injection response; refresh the page.')
  const injections = value.injections.map(decodeInjection)
  const inputSpans = value.inputSpans.map((span: unknown): ContextInputSpan => {
    if (!isRecord(span) || !text(span.messageId) || !text(span.origin) || !text(span.content))
      throw new Error('Invalid context injection response; refresh the page.')
    return { messageId: span.messageId, origin: span.origin, content: span.content }
  })
  return { injections, inputSpans, nextSequence: value.nextSequence, lastSequence: injections.at(-1)?.sequence ?? 0 }
}

const CARRIERS: Readonly<Record<string, string>> = {
  system_prompt: 'system prompt',
  system_message: 'its own system message',
  guidance: 'guidance beside the user message',
  user_message: 'its own user message',
  user_prefix: 'added before this message',
  user_suffix: 'added after this message',
  user_replaced: 'sent instead of this message',
  assistant_prefix: 'added before this reply',
  assistant_suffix: 'added after this reply',
  assistant_replaced: 'sent instead of this reply',
  tool_result: 'inside this tool result',
  tool_definitions: 'tool list',
  media_evidence: 'beside this media',
  native_input: 'native provider input',
  native_steer: 'sent during the turn',
}

export function injectionCarrierText(carrier: string): string { return CARRIERS[carrier] ?? carrier }

export function inputSpanLabel(origin: string): string {
  return origin === 'wake_turn' ? 'Harness wrote this whole message'
    : origin === 'user_steering' ? 'This message as the agent got it while it worked'
      : 'Harness’s message as the agent got it while it worked'
}

type InjectionPlacement = {
  before: Map<string, ContextInjection[]>
  after: Map<string, ContextInjection[]>
  spans: Map<string, ContextInputSpan[]>
  /** Anchored to nothing currently loaded: earlier history, or text sent outside any message. */
  unplaced: ContextInjection[]
}

type PlaceableRow = { key: string; kind: string; tools?: readonly { id: string }[] }

/** Places each injection at the row of the message or tool it was sent beside. */
export function placeInjections(rows: readonly PlaceableRow[], injections: readonly ContextInjection[], spans: readonly ContextInputSpan[]): InjectionPlacement {
  const rowByAnchor = new Map<string, string>()
  for (const row of rows) {
    if (row.kind === 'tool-group') for (const tool of row.tools ?? []) rowByAnchor.set(tool.id, row.key)
    else if (row.kind === 'message') rowByAnchor.set(row.key.slice('message:'.length), row.key)
  }
  const placement: InjectionPlacement = { before: new Map(), after: new Map(), spans: new Map(), unplaced: [] }
  const push = <T,>(map: Map<string, T[]>, key: string, value: T) => {
    const list = map.get(key)
    if (list) list.push(value)
    else map.set(key, [value])
  }
  for (const injection of injections) {
    const key = injection.anchorId ? rowByAnchor.get(injection.anchorId) : undefined
    if (key) push(injection.position === 'before' ? placement.before : placement.after, key, injection)
    else placement.unplaced.push(injection)
  }
  for (const span of spans) {
    const key = rowByAnchor.get(span.messageId)
    if (key) push(placement.spans, key, span)
  }
  return placement
}

/** `loading`: the conversation's first read has not returned yet, so "nothing recorded" cannot be said. */
export type ContextInjectionState = { injections: ContextInjection[]; inputSpans: ContextInputSpan[]; error: string | null; loading?: boolean }
const EMPTY_STATE: ContextInjectionState = { injections: [], inputSpans: [], error: null }
const LOADING_STATE: ContextInjectionState = { injections: [], inputSpans: [], error: null, loading: true }

/** The one line Show Injections adds when it has no card to show, or null. */
export function injectionsStatusText(state: ContextInjectionState): string | null {
  if (state.error) return null
  if (state.loading) return 'Reading injections…'
  return state.injections.length === 0 && state.inputSpans.length === 0
    ? 'No injections are recorded for this conversation. Cards appear from the next model request; history from before this feature has none.'
    : null
}
const ACTIVE_RUN_REFRESH_MS = 5_000
const MAX_PAGES_PER_READ = 10

type InjectionRecord = { injections: ContextInjection[]; inputSpans: ContextInputSpan[]; cursor: number }

/** Reads the injections after `held.cursor`, up to `MAX_PAGES_PER_READ` pages; `more` says that it stopped before the
 * last page. The server sends the input spans with the last page only, so such a read keeps the spans it held. */
export async function readContextInjections(read: (after: number) => Promise<unknown>, held: InjectionRecord): Promise<InjectionRecord & { more: boolean }> {
  let cursor = held.cursor
  const injections = [...held.injections]
  let inputSpans = held.inputSpans
  let more = true
  for (let pages = 0; pages < MAX_PAGES_PER_READ; pages++) {
    const page = decodeContextInjectionPage(await read(cursor))
    injections.push(...page.injections)
    cursor = Math.max(cursor, page.lastSequence)
    if (page.nextSequence === null) { inputSpans = page.inputSpans; more = false; break }
  }
  return { injections, inputSpans, cursor, more }
}

/** The conversation's recorded injections while `enabled`; nothing is requested while it is off.
 * `changeKey` rereads when the transcript changes, and an active run rereads on a short interval while the page is
 * visible (and at once when it becomes visible again). */
export function useContextInjections(conversationId: string | null, enabled: boolean, changeKey: string, runActive: boolean): ContextInjectionState {
  const [state, setState] = useState<ContextInjectionState & { owner: string | null; cursor: number }>({ ...EMPTY_STATE, owner: null, cursor: 0 })
  const [tick, setTick] = useState(0)
  useEffect(() => {
    if (!enabled || !runActive) return
    const controller = new AbortController()
    // A visible page's first refresh would repeat the read the change key just started; a hidden one refreshes when shown.
    let skip = !document.hidden
    pollWhileVisible(async () => { if (skip) skip = false; else setTick((value) => value + 1) },
      () => ACTIVE_RUN_REFRESH_MS, controller.signal)
    return () => controller.abort()
  }, [enabled, runActive])
  const owner = enabled ? conversationId : null
  useEffect(() => {
    if (!owner) return
    const controller = new AbortController()
    const held = state.owner === owner ? state : { injections: [], inputSpans: [], cursor: 0 }
    readContextInjections((after) => api<unknown>(
      `/api/conversations/${encodeURIComponent(owner)}/context-injections?after=${after}`, { signal: controller.signal }), held)
      .then(({ injections, inputSpans, cursor, more }) => {
        if (controller.signal.aborted) return
        // Pages run from the oldest, so a long history's newest rows are in the reads that follow.
        if (more && cursor > held.cursor) setTick((value) => value + 1)
        // An unchanged read keeps the state's identity, or every poll would rebuild the transcript's rows.
        setState((current) => current.owner === owner && !current.error && current.cursor === cursor
          && JSON.stringify(current.inputSpans) === JSON.stringify(inputSpans)
          ? current : { injections, inputSpans, error: null, owner, cursor })
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return
        const error = reason instanceof Error ? reason.message : 'Injections could not be read.'
        // A failure keeps this conversation's rows and cursor; another conversation's never carry over.
        setState((current) => current.owner === owner ? { ...current, error } : { ...EMPTY_STATE, owner, cursor: 0, error })
      })
    return () => controller.abort()
    // The cursor state is the read's input, not a reason to read again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [owner, changeKey, tick])
  return state.owner === owner && owner ? state : owner ? LOADING_STATE : EMPTY_STATE
}
