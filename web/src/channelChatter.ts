import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { isOneOf, isRecord } from './jsonValues.ts'
import { compareText, compareTimestamps } from './timestampOrder.ts'

// Channel chatter (docs/channels.md, round 26): in a multi-user conversation bound to a Cloak channel, the other people's
// messages that did not reach the model ("dormant"), those carried later as context into an addressed turn, and the
// Audience addressee scores of every scored message, admitted ones included. GET
// /api/conversations/{id}/channel-chatter?after=&before=&beforeEventId=&limit= answers the newest `limit` items of the range
// (both bounds exclusive; with beforeEventId the upper bound is the exact (occurredAt, eventId) position, so a page that
// ends inside a run of equal times continues exactly) and whether older ones exist in it; a `channel-chatter` user event
// names a newly recorded or scored item.

export type ChatterDecision = 'respond' | 'ignore'
export type ChatterPerson = { label: string; isAgent: boolean; probability: number }
export type ChatterScore = {
  release: string
  /** Null only with an `error`: the model did not produce the value. */
  latencyMs: number | null
  error: string | null
  agentProbability: number | null
  unclear: number | null
  toGroup: number | null
  top: ChatterPerson | null
  people: ChatterPerson[]
  decisions: {
    live: ChatterDecision
    liveReason: 'call' | 'mention' | 'native' | 'always' | 'audience' | 'none'
    legacy: ChatterDecision
    /** Null only with an `error`: no shadow decision without scores. */
    shadow: ChatterDecision | null
    shadowReason: 'call' | 'score' | 'follow_up' | 'native' | 'always' | 'none' | null
  }
  /** Where the people came from and how crowded the room was; null on scores recorded before it was kept (schema 37). */
  roster: ChatterRoster | null
}
export type ChatterRoster = {
  source: 'presence' | 'recent_speakers' | 'activity'
  /** People in the voice room besides the bot and the speaker; null unless the source is presence. */
  present: number | null
  /** People besides the speaker who spoke in the 5 minutes before the line. */
  speakers: number
  /** Too many people for Audience: its threshold does not admit (recorded whether or not the binding has one). */
  crowded: boolean
}
export type ChannelChatterItem = {
  eventId: string
  occurredAt: string
  channelMode: 'voice' | 'text'
  speaker: string
  /** Null once retention pruned the event's text (its score is pruned with it). */
  text: string | null
  state: 'dormant' | 'admitted' | 'carried'
  /** The transcript message an admitted item became; null otherwise. */
  messageId: string | null
  score: ChatterScore | null
}
export type ChannelChatterPage = { items: ChannelChatterItem[]; hasMoreBefore: boolean }

/** Items per read: the newest of a range; older ones are read on request ("Load earlier channel chatter"). */
export const CHATTER_PAGE_ITEMS = 200
/** Pages one live refresh reads to close the gap after its last held item before it starts over from the newest. */
export const CHATTER_LIVE_PAGES = 3
/** Items a page keeps while live chatter arrives (a voice channel can have tens of thousands): the oldest are let go and
 * can be read again. Only the reader's own Load earlier goes beyond it. */
export const CHATTER_MAX_HELD = 1_000

const INVALID = 'Channel chatter returned an invalid response; refresh the page.'
const DECISIONS = ['respond', 'ignore'] as const
const LIVE_REASONS = ['call', 'mention', 'native', 'always', 'audience', 'none'] as const
const SHADOW_REASONS = ['call', 'score', 'follow_up', 'native', 'always', 'none'] as const
const MAX_PEOPLE = 8
const ROSTER_SOURCES = ['presence', 'recent_speakers', 'activity'] as const
const count = (value: unknown): value is number => typeof value === 'number' && Number.isInteger(value) && value >= 0

function decodeRoster(value: unknown): ChatterRoster | null {
  if (value === null) return null
  if (!isRecord(value) || !isOneOf(ROSTER_SOURCES, value.source) || !count(value.speakers) || typeof value.crowded !== 'boolean'
    || !(value.source === 'presence' ? count(value.present) : value.present === null)) throw new Error(INVALID)
  return { source: value.source, present: value.present as number | null, speakers: value.speakers, crowded: value.crowded }
}

const text = (value: unknown): value is string => typeof value === 'string'
const nonEmpty = (value: unknown): value is string => typeof value === 'string' && value.length > 0
const instant = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
const probability = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value) && value >= 0 && value <= 1
const nullable = <T>(check: (value: unknown) => value is T) => (value: unknown): value is T | null => value === null || check(value)

function decodePerson(value: unknown): ChatterPerson {
  if (!isRecord(value) || !text(value.label) || typeof value.isAgent !== 'boolean' || !probability(value.probability)) throw new Error(INVALID)
  return { label: value.label, isAgent: value.isAgent, probability: value.probability }
}

function decodeScore(value: unknown): ChatterScore {
  if (!isRecord(value) || !nonEmpty(value.release) || !nullable(text)(value.error) || !isRecord(value.decisions)
    || !Array.isArray(value.people) || value.people.length > MAX_PEOPLE) throw new Error(INVALID)
  const failed = value.error !== null
  // A failed score may lack what the model would have produced; a successful one has all of it.
  const measured = (check: (value: unknown) => boolean, field: unknown) => check(field) || failed && field === null
  const d = value.decisions
  if (!measured((latency) => typeof latency === 'number' && Number.isFinite(latency) && latency >= 0, value.latencyMs)
    || !measured(probability, value.agentProbability) || !measured(probability, value.unclear) || !measured(probability, value.toGroup)
    // No top without people: a failed score, or one whose people retention pruned with the event's text.
    || !(value.top === null ? failed || value.people.length === 0 : isRecord(value.top) && value.people.length > 0)
    || !isOneOf(DECISIONS, d.live) || !isOneOf(LIVE_REASONS, d.liveReason) || !isOneOf(DECISIONS, d.legacy)
    || !measured((shadow) => isOneOf(DECISIONS, shadow), d.shadow) || !measured((reason) => isOneOf(SHADOW_REASONS, reason), d.shadowReason))
    throw new Error(INVALID)
  return {
    release: value.release, latencyMs: value.latencyMs as number | null, error: value.error,
    agentProbability: value.agentProbability as number | null, unclear: value.unclear as number | null, toGroup: value.toGroup as number | null,
    top: value.top === null ? null : decodePerson(value.top), people: value.people.map(decodePerson),
    decisions: { live: d.live, liveReason: d.liveReason, legacy: d.legacy,
      shadow: d.shadow as ChatterDecision | null, shadowReason: d.shadowReason as ChatterScore['decisions']['shadowReason'] },
    roster: decodeRoster(value.roster),
  }
}

function decodeItem(value: unknown): ChannelChatterItem {
  if (!isRecord(value) || !nonEmpty(value.eventId) || !instant(value.occurredAt) || !isOneOf(['voice', 'text'] as const, value.channelMode)
    || !text(value.speaker) || !nullable(text)(value.text) || !isOneOf(['dormant', 'admitted', 'carried'] as const, value.state)
    || !nullable(nonEmpty)(value.messageId) || value.messageId !== null && value.state !== 'admitted'
    || !(value.score === null || isRecord(value.score)))
    throw new Error(INVALID)
  return { eventId: value.eventId, occurredAt: value.occurredAt, channelMode: value.channelMode, speaker: value.speaker, text: value.text,
    state: value.state, messageId: value.messageId, score: value.score === null ? null : decodeScore(value.score) }
}

export const compareChatter = (left: ChannelChatterItem, right: ChannelChatterItem) =>
  compareTimestamps(left.occurredAt, right.occurredAt) || compareText(left.eventId, right.eventId)

/** A page in time order (whatever order the server sent), rejecting malformed data and repeated items. */
export function decodeChannelChatterPage(value: unknown): ChannelChatterPage {
  if (!isRecord(value) || !Array.isArray(value.items) || typeof value.hasMoreBefore !== 'boolean') throw new Error(INVALID)
  const items = value.items.map(decodeItem)
  if (new Set(items.map((item) => item.eventId)).size !== items.length) throw new Error(INVALID)
  return { items: items.sort(compareChatter), hasMoreBefore: value.hasMoreBefore }
}

/** The `channel-chatter` user event, or null when it is not one. */
export function decodeChannelChatterEvent(data: unknown): { conversationId: string; eventId: string } | null {
  try {
    const value: unknown = typeof data === 'string' ? JSON.parse(data) : data
    return isRecord(value) && nonEmpty(value.conversationId) && nonEmpty(value.eventId)
      ? { conversationId: value.conversationId, eventId: value.eventId } : null
  } catch { return null }
}

/** `before` with the event id of the item it comes from (the server's exact position); `after` alone (refreshes reread
 * from just before an item on purpose). */
export type ChatterQuery = { after: string | null; before: string | null; beforeEventId?: string }

/** The query that reads the items before `oldest` (after `after`), or the newest ones when there is none. */
const beforeItem = (after: string | null, oldest: ChannelChatterItem | undefined): ChatterQuery =>
  oldest ? { after, before: oldest.occurredAt, beforeEventId: oldest.eventId } : { after, before: null }

export function channelChatterPath(conversationId: string, { after, before, beforeEventId }: ChatterQuery, limit = CHATTER_PAGE_ITEMS): string {
  const query = new URLSearchParams()
  if (after !== null) query.set('after', after)
  if (before !== null) query.set('before', before)
  if (before !== null && beforeEventId !== undefined) query.set('beforeEventId', beforeEventId)
  query.set('limit', String(limit))
  return `/api/conversations/${encodeURIComponent(conversationId)}/channel-chatter?${query}`
}

// Show channel chatter: a convenience of this account in this browser, on unless turned off.
export const SHOW_CHATTER_KEY = 'chat.show-channel-chatter.v1'
export function readShowChatter(storage: Pick<Storage, 'getItem'>): boolean {
  try { return storage.getItem(SHOW_CHATTER_KEY) !== 'false' } catch { return true }
}
export function writeShowChatter(storage: Pick<Storage, 'setItem'>, shown: boolean): void {
  try { storage.setItem(SHOW_CHATTER_KEY, String(shown)) } catch { /* The choice then lasts for this page only. */ }
}

/** A newly recorded or scored item of a conversation, or null: events may have been missed (the stream reconnected). */
export type ChatterChange = { conversationId: string; eventId: string } | null
export type ChatterSignals = { emit(change: ChatterChange): void; subscribe(listener: (change: ChatterChange) => void): () => void }
/** Delivers user events to the shown transcript without re-rendering the chat owner. */
export function createChatterSignals(): ChatterSignals {
  const listeners = new Set<(change: ChatterChange) => void>()
  return {
    emit: (change) => { for (const listener of [...listeners]) listener(change) },
    subscribe: (listener) => { listeners.add(listener); return () => { listeners.delete(listener) } },
  }
}

// ---- The held items -------------------------------------------------------------------------------------------------

/** What a transcript holds: `items` in time order are every item after `floor` (the transcript's loaded range, null: its
 * whole history) from the oldest held one on; `complete` when none older exists after the floor. */
export type ChatterState = {
  items: readonly ChannelChatterItem[]
  complete: boolean
  floor: string | null
  loading: boolean
  loadingEarlier: boolean
  error: string | null
}

export type ChatterReader = (query: ChatterQuery) => Promise<ChannelChatterPage>

const after = (at: string, floor: string | null) => floor === null || compareTimestamps(at, floor) > 0
const sameItem = (left: ChannelChatterItem, right: ChannelChatterItem) => JSON.stringify(left) === JSON.stringify(right)
/** One millisecond before `at`: a refresh from there rereads items of that same instant, which `after` (exclusive) skips. */
const justBefore = (at: string) => new Date(Date.parse(at) - 1).toISOString()

/** `incoming` replaces the held items it covers; an unchanged item keeps its identity so its bubble does not render again. */
export function mergeChatter(held: readonly ChannelChatterItem[], incoming: readonly ChannelChatterItem[],
  covers: (item: ChannelChatterItem) => boolean): ChannelChatterItem[] {
  const byId = new Map(held.map((item) => [item.eventId, item]))
  const fresh = incoming.map((item) => { const kept = byId.get(item.eventId); return kept && sameItem(kept, item) ? kept : item })
  const freshIds = new Set(fresh.map((item) => item.eventId))
  return [...held.filter((item) => !covers(item) && !freshIds.has(item.eventId)), ...fresh].sort(compareChatter)
}

const sameList = (left: readonly unknown[], right: readonly unknown[]) => left.length === right.length && left.every((item, index) => item === right[index])

/**
 * One transcript's chatter, read and kept current one request at a time: the first read, then the transcript's floor as it
 * moves (an older window loaded reads the newly covered range; a window let go lets its chatter go), live changes coalesced
 * into one refresh, and Load earlier. A failed read keeps what is held and says so; the next change or request reads again.
 */
export class ChatterRunner {
  private state: ChatterState
  private wantedFloor: string | null
  private initial = true
  private loaded = false
  private earlier = false
  private live: { all: boolean; ids: Set<string> } | null = null
  private running = false
  private disposed = false
  private readonly read: ChatterReader
  private readonly publish: (state: ChatterState) => void

  constructor(read: ChatterReader, publish: (state: ChatterState) => void, floor: string | null) {
    this.read = read
    this.publish = publish
    this.wantedFloor = floor
    this.state = { items: [], complete: false, floor, loading: true, loadingEarlier: false, error: null }
  }

  get current(): ChatterState { return this.state }

  setFloor(floor: string | null): void { if (floor !== this.wantedFloor) { this.wantedFloor = floor; this.pump() } }
  changed(eventId: string | null): void {
    this.live ??= { all: false, ids: new Set() }
    if (eventId === null) this.live.all = true
    else this.live.ids.add(eventId)
    this.pump()
  }
  loadEarlier(): void { if (!this.state.complete) { this.earlier = true; this.pump() } }
  retry(): void {
    if (this.state.error === null) return
    if (this.loaded) this.changed(null)
    else { this.initial = true; this.pump() }
  }
  dispose(): void { this.disposed = true }

  start(): void { this.pump() }

  private set(next: Partial<ChatterState>): void {
    const merged = { ...this.state, ...next }
    if (sameList(merged.items, this.state.items) && merged.complete === this.state.complete && merged.floor === this.state.floor
      && merged.loading === this.state.loading && merged.loadingEarlier === this.state.loadingEarlier && merged.error === this.state.error) return
    this.state = merged
    if (!this.disposed) this.publish(merged)
  }

  private pump(): void {
    if (this.running || this.disposed) return
    this.running = true
    void this.drain().finally(() => { this.running = false })
  }

  private async drain(): Promise<void> {
    while (!this.disposed) {
      if (this.initial) {
        this.initial = false
        const floor = this.wantedFloor
        this.set({ loading: true })
        await this.attempt(async () => {
          const page = await this.read({ after: floor, before: null })
          this.loaded = true
          return { items: page.items, complete: !page.hasMoreBefore, floor, loading: false }
        }, { loading: false })
        continue
      }
      if (!this.loaded) return // The first read failed: Retry starts it again.
      if (this.wantedFloor !== this.state.floor) { this.moveFloor(this.wantedFloor); continue }
      if (this.live) {
        const live = this.live
        this.live = null
        await this.attempt(() => this.refresh(live), {})
        continue
      }
      if (this.earlier && !this.state.complete) {
        this.earlier = false
        this.set({ loadingEarlier: true })
        const { items, floor } = this.state
        await this.attempt(async () => {
          const page = await this.read(beforeItem(floor, items[0]))
          return { items: mergeChatter(this.state.items, page.items, () => false), complete: !page.hasMoreBefore, loadingEarlier: false }
        }, { loadingEarlier: false })
        continue
      }
      this.earlier = false
      return
    }
  }

  private async attempt(step: () => Promise<Partial<ChatterState>>, onFailure: Partial<ChatterState>): Promise<void> {
    try {
      const next = await step()
      this.set({ ...next, error: null })
    } catch (reason) {
      if (this.disposed) return
      this.set({ ...onFailure, error: reason instanceof Error ? reason.message : 'Channel chatter could not be read.' })
    }
  }

  /** The transcript's floor moved: up lets the chatter below it go; down needs the range newly covered. */
  private moveFloor(floor: string | null): void {
    const current = this.state.floor
    const down = floor === null || current !== null && compareTimestamps(floor, current) < 0
    if (!down) { this.set({ floor, items: this.state.items.filter((item) => after(item.occurredAt, floor)) }); return }
    if (this.state.complete) this.earlier = true
    this.set({ floor, complete: false })
  }

  /** Rereads from just before the oldest changed held item (else the newest held one): new items, a later score, a text
   * carried later. After changes may have been missed (`all`: the stream reconnected), it rereads every held item, so a
   * held item that changed meanwhile is current again, as far back as the bounded pages reach: when they stop before the
   * oldest held item but reach the newest one, only the range they read is replaced and the older held items stay (a
   * large held window is not cut on every reconnect). A gap that they do not close (they stop after the newest held
   * item) starts over from the newest items. */
  private async refresh(live: { all: boolean; ids: Set<string> }): Promise<Partial<ChatterState>> {
    const { items, floor } = this.state
    const changedHeld = live.all ? items[0] : items.find((item) => live.ids.has(item.eventId))
    const newest = items.at(-1)
    const anchor = changedHeld ?? newest
    let from = anchor ? justBefore(anchor.occurredAt) : floor
    if (from !== null && floor !== null && compareTimestamps(from, floor) < 0) from = floor
    const read: ChannelChatterItem[] = []
    let oldest: ChannelChatterItem | undefined
    let more = true
    for (let page = 0; page < CHATTER_LIVE_PAGES && more; page++) {
      const result = await this.read(beforeItem(from, oldest))
      read.push(...result.items)
      more = result.hasMoreBefore && result.items.length > 0
      oldest = result.items[0]
    }
    const reachesHeld = more && oldest !== undefined && newest !== undefined && compareChatter(oldest, newest) <= 0
    if (more && !reachesHeld) return { items: mergeChatter(this.state.items, read, () => true), complete: false }
    const covered = oldest
    const merged = mergeChatter(this.state.items, read, more && covered
      ? (item) => compareChatter(item, covered) >= 0
      : (item) => from === null || compareTimestamps(item.occurredAt, from) > 0)
    return merged.length > CHATTER_MAX_HELD ? { items: merged.slice(-CHATTER_MAX_HELD), complete: false } : { items: merged }
  }
}

const IDLE: ChatterState = { items: [], complete: true, floor: null, loading: false, loadingEarlier: false, error: null }

export type ChatterSource = { conversationId: string; floor: string | null; signals: ChatterSignals }
export type ChatterView = ChatterState & { loadEarlier: () => void; retry: () => void }

/** The shown conversation's chatter while `source` is set; nothing is read while it is null (the toggle is off). */
export function useChannelChatter(source: ChatterSource | null): ChatterView | null {
  const conversationId = source?.conversationId ?? null
  const signals = source?.signals ?? null
  const [held, setHeld] = useState<{ owner: string; runner: ChatterRunner; state: ChatterState } | null>(null)
  useEffect(() => {
    if (conversationId === null || signals === null) { setHeld(null); return }
    const owner = conversationId
    const controller = new AbortController()
    const runner = new ChatterRunner(async (query) => decodeChannelChatterPage(
      await api<unknown>(channelChatterPath(owner, query), { signal: controller.signal })),
    (state) => setHeld((current) => current?.runner === runner ? { ...current, state } : current), source!.floor)
    setHeld({ owner, runner, state: runner.current })
    const unsubscribe = signals.subscribe((change) => { if (change === null || change.conversationId === owner) runner.changed(change?.eventId ?? null) })
    runner.start()
    return () => { unsubscribe(); runner.dispose(); controller.abort() }
    // The floor is followed below without starting over.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [conversationId, signals])
  const floor = source?.floor ?? null
  const runner = held?.owner === conversationId ? held.runner : null
  useEffect(() => { runner?.setFloor(floor) }, [runner, floor])
  if (conversationId === null) return null
  const state = runner ? held!.state : { ...IDLE, loading: true }
  return { ...state, loadEarlier: () => runner?.loadEarlier(), retry: () => runner?.retry() }
}

// ---- Placement among the transcript rows ----------------------------------------------------------------------------

type PlacedRow = { key: string; kind: string }
export type ChatterPlacement = {
  /** Standalone bubbles shown before a row (dormant, carried, and admitted ones without a transcript message). */
  before: Map<string, ChannelChatterItem[]>
  /** Score lines of admitted items, after the message row they became. */
  after: Map<string, ChannelChatterItem[]>
  /** Standalone bubbles newer than every row. */
  trailing: ChannelChatterItem[]
  /** The oldest standalone bubble shown (Load earlier sits before it); null when none is. */
  oldestShown: ChannelChatterItem | null
  /** Held items older than the shown rows (the transcript hides older history): Load earlier would read further back still. */
  hiddenOlder: number
}

/**
 * Places each item at its time among the shown rows (`rows` in transcript order; `rowTime` a row's timestamp, null when
 * unknown). An admitted item's score line follows its message row; one whose message is not shown (older history, or not
 * arrived yet) is not shown. While older rows are hidden, standalone items before the first shown row are not shown.
 */
export function placeChatter<Row extends PlacedRow>(rows: readonly Row[], rowTime: (row: Row) => string | null,
  items: readonly ChannelChatterItem[], olderRowsHidden: boolean): ChatterPlacement {
  const placement: ChatterPlacement = { before: new Map(), after: new Map(), trailing: [], oldestShown: null, hiddenOlder: 0 }
  const push = (map: Map<string, ChannelChatterItem[]>, key: string, item: ChannelChatterItem) => {
    const list = map.get(key)
    if (list) list.push(item)
    else map.set(key, [item])
  }
  const messageRows = new Map<string, string>()
  for (const row of rows) if (row.kind === 'message') messageRows.set(row.key.slice('message:'.length), row.key)
  // Running maximum: one row out of time order cannot pull later chatter above earlier rows.
  const reached: (string | null)[] = []
  let latest: string | null = null
  for (const row of rows) {
    const time = rowTime(row)
    if (time !== null && (latest === null || compareTimestamps(time, latest) > 0)) latest = time
    reached.push(latest)
  }
  const first = reached.find((time) => time !== null) ?? null
  let index = 0
  for (const item of items) {
    if (item.state === 'admitted' && item.messageId !== null) {
      const key = messageRows.get(item.messageId)
      if (key) push(placement.after, key, item)
      continue
    }
    if (olderRowsHidden && (first === null || compareTimestamps(item.occurredAt, first) < 0)) { placement.hiddenOlder++; continue }
    while (index < rows.length && (reached[index] === null || compareTimestamps(reached[index]!, item.occurredAt) <= 0)) index++
    if (index < rows.length) push(placement.before, rows[index]!.key, item)
    else placement.trailing.push(item)
    placement.oldestShown ??= item
  }
  return placement
}

type TimedRow =
  | { kind: 'message'; message: { createdAt: string } }
  | { kind: 'tool-group'; tools: readonly { requestedAt: string }[] }
  | { kind: 'reasoning'; reasoning: { createdAt: string } }
  | { kind: 'failure'; run: { createdAt: string; completedAt: string | null } }
  | { kind: 'compaction'; compaction: { createdAt: string } }

/** The time a transcript row is placed at. */
export function transcriptRowTime(row: TimedRow): string | null {
  switch (row.kind) {
    case 'message': return row.message.createdAt
    case 'tool-group': return row.tools[0]?.requestedAt ?? null
    case 'reasoning': return row.reasoning.createdAt
    case 'failure': return row.run.completedAt ?? row.run.createdAt
    case 'compaction': return row.compaction.createdAt
  }
}

// ---- Presentation text ----------------------------------------------------------------------------------------------

/** A probability as a percentage that never rounds a small one to 0 % or a near-certain one to 100 %. */
export function formatProbability(value: number): string {
  const percent = value * 100
  if (percent === 0 || percent === 100) return `${percent}%`
  if (percent < 1) return `${(Math.ceil(percent * 10) / 10).toFixed(1)}%`
  if (percent >= 99) return `${(Math.floor(percent * 10) / 10).toFixed(1)}%`
  return `${Math.round(percent)}%`
}

export const LIVE_REASON_TEXT: Readonly<Record<ChatterScore['decisions']['liveReason'], string>> = {
  call: 'name called', mention: 'name only mentioned', native: 'mention or reply', always: 'always passes', audience: 'Audience at or above threshold', none: 'not addressed',
}
export const SHADOW_REASON_TEXT: Readonly<Record<NonNullable<ChatterScore['decisions']['shadowReason']>, string>> = {
  call: 'name called', score: 'high score', follow_up: 'follow-up', native: 'mention or reply', always: 'always passes', none: 'no trigger',
}

export const ROSTER_SOURCE_TEXT: Readonly<Record<ChatterRoster['source'], string>> = {
  presence: 'live', recent_speakers: 'recent speakers', activity: 'week\'s writers',
}

/** The roster line of a score's details: "live, 3 present, 1 speaking", and "crowded" when Audience could not admit. */
export function rosterText(roster: ChatterRoster): string {
  const parts = [ROSTER_SOURCE_TEXT[roster.source]]
  if (roster.present !== null) parts.push(`${roster.present} present`)
  parts.push(`${roster.speakers} speaking`)
  if (roster.crowded) parts.push('crowded')
  return parts.join(', ')
}

export const CHATTER_STATE_TEXT: Readonly<Record<ChannelChatterItem['state'], string>> = {
  dormant: 'Not sent to the agent', carried: 'Carried into the next addressed turn', admitted: 'Sent to the agent',
}
