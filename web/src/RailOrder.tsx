import { useMemo, useState } from 'react'
import { ConfirmButton } from './AppPrimitives.tsx'
import { api, jsonRequest } from './appApi.ts'
import type { Conversation } from './appTypes.ts'
import type { CodingProjects } from './codingHooks.ts'
import type { ConversationDirectory } from './conversationDirectory.ts'
import { Icon, type IconName } from './icons.tsx'
import { CHATS_LIST, createListMover, decodeListPlaces, noListMoves, PROJECTS_LIST, type ListMover, type ListMoves } from './listOrder.ts'
import { useStableCallback } from './workspaceControls.ts'

/** What was moved in the rail's lists, and the way to move more (listOrder.ts). */
export type ListOrder = ListMoves & { mover: ListMover }

export function useListOrder(directory: Pick<ConversationDirectory<Conversation>, 'placeChats' | 'rereadChats'>,
  projects: Pick<CodingProjects, 'placeRows' | 'reloadProjects' | 'reloadConversations'>): ListOrder {
  const [state, publish] = useState(noListMoves)
  const placed = useStableCallback((list: string, positions: ReadonlyMap<string, number>, movedId: string) => {
    if (list === CHATS_LIST) directory.placeChats(positions, movedId)
    else projects.placeRows(list, positions)
  })
  const reread = useStableCallback((list: string) => {
    if (list === CHATS_LIST) directory.rereadChats()
    else if (list === PROJECTS_LIST) projects.reloadProjects()
    else projects.reloadConversations(list)
  })
  const [mover] = useState(() => {
    const path = (list: string) => `/api/list-orders/${encodeURIComponent(list)}`
    return createListMover({
      send: async (list, move) => decodeListPlaces(await api<unknown>(path(list), jsonRequest(move, 'PUT'))),
      sort: (list) => api<void>(path(list), { method: 'DELETE' }),
      placed: (list, positions, move) => placed(list, positions, move.id),
      reread, publish,
    })
  })
  // The rail is memoized on it: it changes only when something was moved.
  return useMemo(() => ({ ...state, mover }), [mover, state])
}

/** What a row's button says and carries so that it can be moved (listReorder.ts). */
export const reorderGrip = { 'aria-keyshortcuts': 'Alt+ArrowUp Alt+ArrowDown', 'data-reorder-grip': '' }

/** Starts a conversation or a project, beside its section's heading. */
export function NewButton({ what, icon, title, dialog, disabled = false, onClick }: {
  what: string; icon: IconName; title: string; dialog: boolean; disabled?: boolean; onClick: () => void
}) {
  return <button aria-haspopup={dialog ? 'dialog' : undefined} aria-label={`New ${what}`} className="rail-new" disabled={disabled} onClick={onClick} title={title} type="button">
    <Icon name={icon} /><span>New</span>
  </button>
}

/** Gives up the list's own order, which nothing brings back: it asks once more. `name` is the list in words. */
export function SortByActivity({ list, name, order }: { list: string; name: string; order: ListOrder }) {
  return <ConfirmButton className="rail-sort" confirmLabel="Confirm sorting by latest activity" disabled={order.sorting !== null || (order.moves[list]?.length ?? 0) > 0}
    label={`Sort ${name} by latest activity`} message="Sort by latest activity? Your own order of this list is lost." onConfirm={() => order.mover.sortByActivity(list)} title="Sort by latest activity">
    <Icon name="sort" />
  </ConfirmButton>
}

export function OrderFailure({ list, order }: { list: string; order: ListOrder }) {
  return order.failure?.list === list && <p className="rail-order-failure" role="alert">{order.failure.text}{' '}
    <button className="link-button" onClick={order.mover.dismiss} type="button">Dismiss</button></p>
}
