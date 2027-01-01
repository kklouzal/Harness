import { conversationActivityTime } from './conversationCreation.ts'

// A person's own order of a list in the rail: the chats, the projects, or the conversations of one project (docs/api.md,
// "List order"). A list goes by latest activity until the person moves something in it. From then on every row has a place,
// the highest first, a new row comes in at the top, and nothing moves by itself. The server keeps the order, so every page
// and device shows the same one.

/** What places a row. `position` is its place in microseconds since 1970, which list reads give while the list has its own order. */
export type ListPlaced = { position?: number | null; lastActivityAt?: string | null; createdAt?: string | null }

/** A list's name on the server: these two, or a project's ID. */
export const CHATS_LIST = 'chats'
export const PROJECTS_LIST = 'projects'

/** `id` goes directly below `after`, or to the top when that is null. */
export type ListMove = Readonly<{ id: string; after: string | null }>

/** Whether these rows, read together, are in the person's own order. */
export const hasOwnOrder = (rows: readonly ListPlaced[]): boolean => rows.some((row) => typeof row.position === 'number')

/** Where a row stands, the highest first; null when no time is known of it. */
export function listPlace(row: ListPlaced, ownOrder: boolean): number | null {
  if (!ownOrder) return conversationActivityTime(row)
  if (typeof row.position === 'number') return row.position
  const created = Date.parse(row.createdAt ?? '')
  return Number.isFinite(created) ? created * 1_000 : null
}

/** The rows as the server lists them: the highest place first, those without one last, and equal places by ID, the highest first. */
export function inListOrder<T extends ListPlaced>(rows: readonly T[], ownOrder: boolean, id: (row: T) => string): T[] {
  return rows.map((row) => ({ row, id: id(row), place: listPlace(row, ownOrder) ?? Number.NEGATIVE_INFINITY }))
    .sort((left, right) => left.place !== right.place ? right.place > left.place ? 1 : -1 : right.id === left.id ? 0 : right.id > left.id ? 1 : -1)
    .map(({ row }) => row)
}

/** The rows as they are once these moves are saved. A move of a row that is gone, or below one, changes nothing. */
export function withMoves<T>(rows: readonly T[], moves: readonly ListMove[] | undefined, id: (row: T) => string): readonly T[] {
  if (!moves?.length) return rows
  const moved = [...rows]
  for (const move of moves) {
    const from = moved.findIndex((row) => id(row) === move.id)
    if (from < 0 || move.after !== null && !moved.some((row) => id(row) === move.after)) continue
    const [row] = moved.splice(from, 1)
    moved.splice(move.after === null ? 0 : moved.findIndex((other) => id(other) === move.after) + 1, 0, row!)
  }
  return moved
}

/** The places in the answer to a move, by row. */
export function decodeListPlaces(value: unknown): ReadonlyMap<string, number> {
  const positions = typeof value === 'object' && value !== null ? (value as { positions?: unknown }).positions : null
  if (typeof positions !== 'object' || positions === null || !Object.values(positions).every(Number.isSafeInteger))
    throw new Error('The server answered with an invalid order.')
  return new Map(Object.entries(positions as Record<string, number>))
}

export type ListMoves = Readonly<{
  /** By list, what the person moved and the server has not saved yet; the lists show it at once. */
  moves: Readonly<Record<string, readonly ListMove[]>>
  /** The list that is being sorted by latest activity. */
  sorting: string | null
  /** The last change that was not saved. */
  failure: Readonly<{ list: string; text: string }> | null
}>
export const noListMoves: ListMoves = { moves: {}, sorting: null, failure: null }

type ListMoverOptions = {
  send(list: string, move: ListMove): Promise<ReadonlyMap<string, number>>
  sort(list: string): Promise<void>
  /** The server saved the move: the list takes these places. */
  placed(list: string, positions: ReadonlyMap<string, number>, move: ListMove): void
  /** The server's list is another one than the page has. */
  reread(list: string): void
  publish(state: ListMoves): void
}

export type ListMover = {
  move(list: string, move: ListMove): void
  /** Gives up the list's own order. */
  sortByActivity(list: string): void
  dismiss(): void
}

/** Sends the person's moves, one after the other in each list, since each is said relative to the row above it. */
export function createListMover(options: ListMoverOptions): ListMover {
  let state = noListMoves
  const sending = new Set<string>()
  const publish = (change: Partial<ListMoves>) => { state = { ...state, ...change }; options.publish(state) }
  const waiting = (list: string) => state.moves[list] ?? []
  const keep = (list: string, moves: readonly ListMove[]) => publish({ moves: { ...state.moves, [list]: moves } })
  const failed = (list: string, reason: unknown) => {
    publish({ moves: { ...state.moves, [list]: [] }, sorting: null,
      failure: { list, text: `The order was not saved. ${reason instanceof Error ? reason.message : 'The server did not answer.'}` } })
    options.reread(list)
  }
  const send = async (list: string) => {
    if (sending.has(list)) return
    sending.add(list)
    try {
      for (let next = waiting(list)[0]; next; next = waiting(list)[0]) {
        const positions = await options.send(list, next)
        // In one update: the row has its place before the move is forgotten.
        options.placed(list, positions, next)
        keep(list, waiting(list).slice(1))
      }
    } catch (reason) { failed(list, reason) } finally { sending.delete(list) }
  }
  return {
    move(list, move) {
      const moves = waiting(list), last = moves.length - 1
      // The same row again before its last move was sent (an arrow key pressed several times): only where it ends counts.
      const replaced = last >= (sending.has(list) ? 1 : 0) && moves[last]!.id === move.id
      publish({ failure: null, moves: { ...state.moves, [list]: [...replaced ? moves.slice(0, last) : moves, move] } })
      void send(list)
    },
    sortByActivity(list) {
      if (sending.has(list) || state.sorting !== null) return
      publish({ failure: null, sorting: list })
      options.sort(list).then(() => { publish({ sorting: null }); options.reread(list) }, (reason) => failed(list, reason))
    },
    dismiss() { if (state.failure) publish({ failure: null }) },
  }
}
