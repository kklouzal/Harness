import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { isRecord } from './jsonValues.ts'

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

/** Harness-written text inside a user row, shown in the bubble as if the user typed it. */
export type ContextInputSpan = { messageId: string; origin: string; content: string }

export type ContextInjectionPage = { injections: ContextInjection[]; inputSpans: ContextInputSpan[]; nextSequence: number | null; lastSequence: number }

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
    : origin === 'user_steering' ? 'Added to this message: your steering, with its Harness label'
      : 'Added to this message by Harness'
}

export type InjectionPlacement = {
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

export type ContextInjectionState = { injections: ContextInjection[]; inputSpans: ContextInputSpan[]; error: string | null }
const EMPTY_STATE: ContextInjectionState = { injections: [], inputSpans: [], error: null }
const ACTIVE_RUN_REFRESH_MS = 5_000
const MAX_PAGES_PER_READ = 10

/** The conversation's recorded injections while `enabled`; nothing is requested while it is off.
 * `changeKey` rereads when the transcript changes, and an active run rereads on a short interval. */
export function useContextInjections(conversationId: string | null, enabled: boolean, changeKey: string, runActive: boolean): ContextInjectionState {
  const [state, setState] = useState<ContextInjectionState & { owner: string | null; cursor: number }>({ ...EMPTY_STATE, owner: null, cursor: 0 })
  const [tick, setTick] = useState(0)
  useEffect(() => {
    if (!enabled || !runActive) return
    const timer = setInterval(() => setTick((value) => value + 1), ACTIVE_RUN_REFRESH_MS)
    return () => clearInterval(timer)
  }, [enabled, runActive])
  const owner = enabled ? conversationId : null
  useEffect(() => {
    if (!owner) return
    const controller = new AbortController()
    const read = async () => {
      let cursor = state.owner === owner ? state.cursor : 0
      const injections = state.owner === owner ? [...state.injections] : []
      let inputSpans: ContextInputSpan[] = []
      for (let pages = 0; pages < MAX_PAGES_PER_READ; pages++) {
        const page = decodeContextInjectionPage(await api<unknown>(
          `/api/conversations/${encodeURIComponent(owner)}/context-injections?after=${cursor}`, { signal: controller.signal }))
        injections.push(...page.injections)
        inputSpans = page.inputSpans
        cursor = Math.max(cursor, page.lastSequence)
        if (page.nextSequence === null) break
      }
      if (controller.signal.aborted) return
      // An unchanged read keeps the state's identity, or every poll would rebuild the transcript's rows.
      setState((current) => current.owner === owner && !current.error && current.cursor === cursor
        && JSON.stringify(current.inputSpans) === JSON.stringify(inputSpans)
        ? current : { injections, inputSpans, error: null, owner, cursor })
    }
    read().catch((reason: unknown) => {
      if (controller.signal.aborted) return
      const error = reason instanceof Error ? reason.message : 'Injections could not be read.'
      // A failure keeps this conversation's rows and cursor; another conversation's never carry over.
      setState((current) => current.owner === owner ? { ...current, error } : { ...EMPTY_STATE, owner, cursor: 0, error })
    })
    return () => controller.abort()
    // The cursor state is the read's input, not a reason to read again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [owner, changeKey, tick])
  return state.owner === owner && owner ? state : EMPTY_STATE
}
