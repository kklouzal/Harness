import { useLayoutEffect, useEffect, useMemo, useRef, useState } from 'react'
import { isRecord } from './jsonValues.ts'
import { useStableCallback } from './workspaceControls.ts'

// Which projects are open in the rail, remembered per account in this browser. A project is in here once it was opened or
// closed; every other one is closed.

const FOLDS_KEY = 'coding-rail.projects.v1'
export type ProjectFolds = Readonly<Record<string, boolean>>

type FoldStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>

export function readProjectFolds(storage: Pick<Storage, 'getItem'>): ProjectFolds {
  try {
    const stored: unknown = JSON.parse(storage.getItem(FOLDS_KEY) ?? '{}')
    return isRecord(stored) ? Object.fromEntries(Object.entries(stored).filter((entry): entry is [string, boolean] => typeof entry[1] === 'boolean')) : {}
  } catch { return {} }
}

function writeProjectFolds(storage: FoldStorage, folds: ProjectFolds): void {
  try {
    if (Object.keys(folds).length === 0) storage.removeItem(FOLDS_KEY)
    else storage.setItem(FOLDS_KEY, JSON.stringify(folds))
  } catch { /* The choice then lasts for this page only. */ }
}

/** One choice at a time, onto what is stored now: another tab may have stored one of its own. */
export const writeProjectFold = (storage: FoldStorage, projectId: string, open: boolean): void =>
  writeProjectFolds(storage, { ...readProjectFolds(storage), [projectId]: open })

/** Forgets projects that are gone. */
export function pruneProjectFolds(storage: FoldStorage, projectIds: readonly string[]): void {
  const stored = readProjectFolds(storage), kept = Object.fromEntries(Object.entries(stored).filter(([id]) => projectIds.includes(id)))
  if (Object.keys(kept).length !== Object.keys(stored).length) writeProjectFolds(storage, kept)
}

export type OpenProjects = {
  /** The projects whose conversations are shown. */
  expanded: ReadonlySet<string>
  toggle(projectId: string): void
  /** Opens a project that was just created. */
  open(projectId: string): void
}

/**
 * The open projects, kept while another view is shown. Opening a conversation opens its project, so that its row is seen, also
 * when the person closed that project; it then stays closed for the next time. A reload is not an opening: the conversation it
 * restores (`restoredConversationId`) leaves a closed project closed.
 */
export function useOpenProjects({ storage, projectIds, conversationId, projectId, restoredConversationId }: {
  storage: FoldStorage
  /** The account's projects, once they are read. */
  projectIds: readonly string[] | null
  conversationId: string | null
  /** The open conversation's project, once it is known. */
  projectId: string | null
  restoredConversationId: string | null
}): OpenProjects {
  const [folds, setFolds] = useState(() => readProjectFolds(storage))
  /** Closed by the person, and open to show the conversation that was opened in them. */
  const [shown, setShown] = useState<ReadonlySet<string>>(() => new Set())
  const expanded = useMemo(() => new Set([...Object.keys(folds).filter((id) => folds[id]), ...shown]), [folds, shown])
  const choose = useStableCallback((id: string, open: boolean) => {
    setFolds((current) => ({ ...current, [id]: open }))
    setShown((current) => current.has(id) ? new Set([...current].filter((other) => other !== id)) : current)
    writeProjectFold(storage, id, open)
  })
  const toggle = useStableCallback((id: string) => choose(id, !expanded.has(id)))
  const open = useStableCallback((id: string) => choose(id, true))

  const followed = useRef<{ conversationId: string | null; seen: boolean; restored: boolean }>({ conversationId: null, seen: true, restored: true })
  useLayoutEffect(() => {
    if (followed.current.conversationId !== conversationId) {
      const first = followed.current.conversationId === null && followed.current.restored
      followed.current = { conversationId, seen: false, restored: first && (conversationId === null || conversationId === restoredConversationId) }
    }
    if (!projectId || followed.current.seen) return
    followed.current.seen = true
    if (folds[projectId] === undefined) choose(projectId, true)
    else if (!folds[projectId] && !followed.current.restored) setShown((current) => new Set([...current, projectId]))
  }, [choose, conversationId, folds, projectId, restoredConversationId])

  useEffect(() => { if (projectIds) pruneProjectFolds(storage, projectIds) }, [projectIds, storage])
  return useMemo(() => ({ expanded, toggle, open }), [expanded, open, toggle])
}
