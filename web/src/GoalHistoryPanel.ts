import { createElement, useEffect, useRef, useState, type ReactNode } from 'react'
import { GoalLedgerTree } from './GoalLedgerTree.ts'
import { goalHistoryPath, loadGoalHistoryPage, type GoalHistoryPage } from './goalHistory.ts'

export function GoalHistory({ conversationId, scopeId, runId }: {
  conversationId: string; scopeId: string; runId?: string | undefined
}): ReactNode {
  const [page, setPage] = useState<GoalHistoryPage | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const request = useRef<AbortController | null>(null)
  const previous = useRef<(string | null)[]>([])
  const cursor = useRef<string | null>(null)
  // The parent keys this component by immutable scope. Closing/switching views
  // cancels pending reads; a response that ignores abort cannot replace the page.
  useEffect(() => () => request.current?.abort(), [])
  async function load(after: string | null, direction: 'next' | 'previous' | 'reset') {
    request.current?.abort()
    const controller = new AbortController()
    request.current = controller
    setBusy(true)
    setError(null)
    try {
      const result = await loadGoalHistoryPage(goalHistoryPath(conversationId, runId, after), scopeId, controller.signal)
      if (request.current !== controller) return
      if (direction === 'next') {
        previous.current.push(cursor.current)
        if (previous.current.length > 128) previous.current.shift()
      }
      if (direction === 'previous') previous.current.pop()
      if (direction === 'reset') previous.current = []
      cursor.current = after
      setPage(result)
    } catch (failure) {
      if (!controller.signal.aborted && request.current === controller)
        setError(failure instanceof Error ? failure.message : 'Goal history could not be loaded.')
    } finally {
      if (request.current === controller) setBusy(false)
    }
  }
  return createElement('details', { className: 'goal-history', onToggle: (event) => {
    if ((event.currentTarget as HTMLDetailsElement).open) {
      if (!page && !busy) void load(null, 'reset')
    } else {
      request.current?.abort()
      setBusy(false)
    }
  } },
  createElement('summary', null, 'Browse all goals'),
  createElement('p', null, 'Saved goals, including satisfied and cancelled outcomes. This view does not change execution.'),
  error ? createElement('p', { role: 'alert', className: 'error' }, error) : null,
  busy ? createElement('p', { role: 'status' }, 'Loading goals…') : null,
  page ? createElement(GoalLedgerTree, { ledger: { focus: 'Saved goal history', goals: page.goals }, showFocus: false }) : null,
  createElement('div', { className: 'goal-history-controls' },
    createElement('button', { type: 'button', disabled: busy || !previous.current.length,
      onClick: () => void load(previous.current.at(-1) ?? null, 'previous') }, 'Previous goals'),
    createElement('button', { type: 'button', disabled: busy || !page?.nextCursor,
      onClick: () => void load(page!.nextCursor, 'next') }, 'Next goals'),
    createElement('button', { type: 'button', disabled: busy, onClick: () => void load(null, 'reset') }, 'Reload goals'),
  ))
}
