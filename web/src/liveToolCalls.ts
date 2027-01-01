import { createContext, useContext, useSyncExternalStore } from 'react'
import { isRecord } from './jsonValues.ts'
import { ArgumentsReader, type WrittenText } from './writtenArguments.ts'

/** A `tool-call-delta` event: what a provider wrote of one tool call since the last one (LiveToolCalls.cs). */
export type ToolCallPiece = {
  conversationId: string
  runId: string
  /** Names the call among the conversation's live calls; its provider ID can come later, or be missing. */
  call: number
  providerCallId: string | null
  name: string
  /** Where `text` begins in the arguments. Beyond what came before: the server no longer had the part between. */
  offset: number
  text: string
  /** `kept`: the call is recorded and the next state has it. `dropped`: it came to nothing. */
  ended: 'kept' | 'dropped' | null
}

export function isToolCallPiece(value: unknown, conversationId: string): value is ToolCallPiece {
  return isRecord(value) && value.conversationId === conversationId &&
    typeof value.runId === 'string' && value.runId !== '' && Number.isSafeInteger(value.call) &&
    (value.providerCallId === null || typeof value.providerCallId === 'string' && value.providerCallId !== '') &&
    typeof value.name === 'string' && value.name !== '' &&
    typeof value.offset === 'number' && Number.isSafeInteger(value.offset) && value.offset >= 0 &&
    typeof value.text === 'string' && (value.ended === null || value.ended === 'kept' || value.ended === 'dropped')
}

/**
 * What the calls being written say so far, for one shown conversation. Only the row of a call reads its text
 * (`useSyncExternalStore`), at most once per frame, so a piece re-renders neither the transcript nor its owner. The text stays
 * until the call has run, and so does what the person opened: the recorded row that takes the place of a live one looks the same.
 */
export type LiveToolCallStore = {
  subscribe: (listener: () => void) => () => void
  /** Takes a piece; whether the row itself changed (a new call, a new ID, an end), not only its text. */
  apply: (piece: ToolCallPiece) => boolean
  written: (runId: string, call: number) => WrittenText | null
  /** The same by the ID the recorded call has. */
  writtenFor: (runId: string, providerCallId: string) => WrittenText | null
  /** Remembers that the person has the group of these calls open or closed against the page's setting; null: as the setting says. */
  setOpen: (calls: readonly CallName[], open: boolean | null) => void
  isOpen: (calls: readonly CallName[]) => boolean | null
  /** Reconnect, conversation change: the server tells the live calls again from their beginning. */
  clear: () => void
}
type CallName = { runId: string; providerCallId: string | null }

/** Calls whose text is remembered; the oldest go first. */
export const REMEMBERED_CALLS = 32

type Entry = { runId: string; providerCallId: string | null; name: string; reader: ArgumentsReader; text: WrittenText | null }

const callName = ({ runId, providerCallId }: CallName) => `${runId}\0${providerCallId}`

/** Once before the next paint, or soon where nothing is painted (a hidden tab). */
const beforePaint = (run: () => void) => { if (document.hidden) setTimeout(run, 250); else requestAnimationFrame(run) }

export function createLiveToolCallStore(schedule: (run: () => void) => void = beforePaint): LiveToolCallStore {
  const listeners = new Set<() => void>()
  const entries = new Map<string, Entry>()
  const opened = new Map<string, boolean>()
  let scheduled = false
  const notify = () => {
    if (scheduled) return
    scheduled = true
    schedule(() => {
      scheduled = false
      for (const listener of [...listeners]) listener()
    })
  }
  const trim = (map: Map<string, unknown>) => { while (map.size > REMEMBERED_CALLS) map.delete(map.keys().next().value!) }
  const read = (entry: Entry | undefined) => entry ? entry.text ??= entry.reader.text : null
  return {
    subscribe: listener => { listeners.add(listener); return () => { listeners.delete(listener) } },
    apply: piece => {
      const key = `${piece.runId}:${piece.call}`
      const known = entries.get(key)
      if (piece.ended === 'dropped') { entries.delete(key); return true }
      if (piece.ended === 'kept') return true
      const entry = known ?? { runId: piece.runId, providerCallId: null, name: piece.name, reader: new ArgumentsReader(), text: null }
      const changed = !known || entry.providerCallId !== piece.providerCallId
      entry.providerCallId = piece.providerCallId
      entry.reader.append(piece.offset, piece.text)
      entry.text = null
      if (!known) { entries.set(key, entry); trim(entries) }
      notify()
      return changed
    },
    written: (runId, call) => read(entries.get(`${runId}:${call}`)),
    writtenFor: (runId, providerCallId) => {
      let found: Entry | undefined
      for (const entry of entries.values()) if (entry.runId === runId && entry.providerCallId === providerCallId) found = entry
      return read(found)
    },
    setOpen: (calls, open) => {
      for (const call of calls) {
        if (open === null) opened.delete(callName(call))
        else if (call.providerCallId !== null) opened.set(callName(call), open)
      }
      trim(opened)
    },
    isOpen: calls => {
      for (const call of calls) { const open = opened.get(callName(call)); if (open !== undefined) return open }
      return null
    },
    clear: () => {
      opened.clear()
      if (entries.size === 0) return
      entries.clear()
      notify()
    },
  }
}

export const LiveToolCallContext = createContext<LiveToolCallStore | null>(null)

const nothing = () => () => {}

/** What is written of a live call. */
export function useWrittenCall(runId: string, call: number | undefined): WrittenText | null {
  const store = useContext(LiveToolCallContext)
  return useSyncExternalStore(store?.subscribe ?? nothing, () => call === undefined ? null : store?.written(runId, call) ?? null)
}

/** What was written of a recorded call; null once `wanted` is false. */
export function useRecordedCallText(runId: string, providerCallId: string, wanted: boolean): WrittenText | null {
  const store = useContext(LiveToolCallContext)
  return useSyncExternalStore(wanted && store ? store.subscribe : nothing, () => wanted ? store?.writtenFor(runId, providerCallId) ?? null : null)
}
