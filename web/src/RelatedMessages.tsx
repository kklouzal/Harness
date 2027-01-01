import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { api } from './appApi.ts'
import { decodeMessageSearch, type MessageSearchHit } from './conversationCreation.ts'
import { focusIfDropped } from './focusRestore.ts'
import { relatedMessagesPath } from './relatedMessages.ts'

/**
 * The answer to "Find related messages" in the conversation search (GET /api/conversations/message-search/related): messages
 * close in meaning or with some of the words, below the ones that have them all. Mounted by that press and for one search
 * text, so nothing is asked while somebody types. The row that was pressed gives its place, and the focus, to this.
 */
export function RelatedMessages({ query, shown, row }: {
  query: string
  /** What the search already lists. */
  shown: readonly MessageSearchHit[]
  row: (hit: MessageSearchHit) => ReactNode
}) {
  const heading = useId()
  const group = useRef<HTMLDivElement>(null)
  const [found, setFound] = useState<{ hits: MessageSearchHit[]; error?: string } | null>(null)
  const [attempt, setAttempt] = useState(0)
  useEffect(() => { focusIfDropped(() => group.current) }, [attempt])
  useEffect(() => {
    const controller = new AbortController()
    api<unknown>(relatedMessagesPath(query, shown.map((hit) => hit.messageId)), { signal: controller.signal }).then(decodeMessageSearch).then(
      (hits) => { if (!controller.signal.aborted) setFound({ hits }) },
      (reason: unknown) => {
        if (!controller.signal.aborted) setFound({ hits: [], error: reason instanceof Error ? reason.message : 'The search could not be run.' })
      })
    return () => controller.abort()
  }, [query, shown, attempt])
  // Still on the group that stands in for the pressed row, or on its way there: on to the first of what it asked for.
  useEffect(() => {
    if (found && (document.activeElement === group.current || document.activeElement === document.body)) group.current?.querySelector('button')?.focus()
  }, [found])
  return <div aria-busy={!found} aria-labelledby={heading} className="conversation-related" ref={group} role="group" tabIndex={-1}>
    <p className="context-label" id={heading}>Related messages</p>
    {found?.error ? <p className="muted" role="alert">Related messages could not be searched. {found.error}{' '}
      <button className="link-button" onClick={() => { setFound(null); setAttempt((value) => value + 1) }} type="button">Try again</button></p>
      : <p className={found?.hits.length ? 'visually-hidden' : 'muted'} role="status">{!found ? 'Looking for related messages…'
        : found.hits.length ? `${found.hits.length} related ${found.hits.length === 1 ? 'message' : 'messages'}.` : 'No related messages found.'}</p>}
    {found?.hits.map(row)}
  </div>
}
