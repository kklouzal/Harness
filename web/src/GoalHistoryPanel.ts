import { createElement, useEffect, useRef, useState, type ChangeEvent, type ReactNode } from 'react'
import { formatDateTime } from './dateTime.ts'
import { GoalLedgerTree } from './GoalLedgerTree.ts'
import { describeGoalRevision, goalRevisionsPath, loadGoalRevisions, type GoalRevision } from './goalRevisions.ts'
import { goalHistoryPath, goalHistoryStates, loadGoalHistoryPage, type GoalHistoryPage, type GoalHistoryState } from './goalHistory.ts'

const stateLabels: Record<GoalHistoryState, string> = {
  all: 'All goals', active: 'Active', paused: 'Paused', satisfied: 'Satisfied', cancelled: 'Cancelled',
}

/** What a failed read of the goal list says: the cause, and that a list still shown is the earlier one (after a
 * failed reload or filter change it stays on screen and may not match the filter now selected). */
export function goalHistoryFailure(cause: string, listShown: boolean): string {
  return listShown
    ? `The goals could not be read again: ${cause} The list below is the one read before and may not match the filter; Reload goals tries again.`
    : `The goals could not be read: ${cause} Reload goals tries again.`
}

export function GoalHistory({ conversationId, scopeId, runId }: {
  conversationId: string; scopeId: string; runId?: string | undefined
}): ReactNode {
  const [page, setPage] = useState<(GoalHistoryPage & { filter: GoalHistoryState }) | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [state, setState] = useState<GoalHistoryState>('all')
  const request = useRef<AbortController | null>(null)
  const previous = useRef<(string | null)[]>([])
  const cursor = useRef<string | null>(null)
  // The parent keys this component by immutable scope. Closing/switching views
  // cancels pending reads; a response that ignores abort cannot replace the page.
  useEffect(() => () => request.current?.abort(), [])
  async function load(after: string | null, direction: 'next' | 'previous' | 'reset', filter = state) {
    request.current?.abort()
    const controller = new AbortController()
    request.current = controller
    setBusy(true)
    setError(null)
    try {
      const result = await loadGoalHistoryPage(goalHistoryPath(conversationId, runId, after, filter), scopeId, controller.signal)
      if (controller.signal.aborted || request.current !== controller) return
      if (direction === 'next') {
        previous.current.push(cursor.current)
        if (previous.current.length > 128) previous.current.shift()
      }
      if (direction === 'previous') previous.current.pop()
      if (direction === 'reset') previous.current = []
      cursor.current = after
      setPage({ ...result, filter })
    } catch (failure) {
      if (!controller.signal.aborted && request.current === controller)
        setError(failure instanceof Error && failure.message ? failure.message : 'The server did not answer.')
    } finally {
      if (request.current === controller) setBusy(false)
    }
  }
  // A failed or interrupted filter change leaves the last read visible. Its
  // cursors only belong to that filter, never to the newly requested state.
  const mismatched = page !== null && page.filter !== state
  const paged = !mismatched && (previous.current.length > 0 || Boolean(page?.nextCursor))
  return createElement('details', { className: 'goal-history', onToggle: (event) => {
    if ((event.currentTarget as HTMLDetailsElement).open) {
      if ((!page || mismatched) && !busy) void load(null, 'reset')
    } else {
      request.current?.abort()
      setBusy(false)
    }
  } },
  createElement('summary', null, 'Browse all goals'),
  createElement('p', null, 'Every goal saved for this conversation, with the recorded details of satisfied and cancelled ones. Browsing changes nothing.'),
  createElement('div', { className: 'goal-history-controls' },
    createElement('label', null, 'Show ',
      // A filter starts again at its first page; the page shown stays until the new one arrives.
      createElement('select', { value: state, onChange: (event: ChangeEvent<HTMLSelectElement>) => {
        const next = event.currentTarget.value as GoalHistoryState
        setState(next)
        void load(null, 'reset', next)
      } }, goalHistoryStates.map((value) => createElement('option', { key: value, value }, stateLabels[value])))),
    createElement('button', { type: 'button', disabled: busy, onClick: () => void load(null, 'reset') }, 'Reload goals'),
    busy ? createElement('span', { role: 'status' }, 'Loading goals…') : null),
  error ? createElement('p', { role: 'alert', className: 'error' }, goalHistoryFailure(error, page !== null)) : null,
  mismatched && createElement('p', { className: 'muted' }, `Showing the previous list (${stateLabels[page.filter]}).`),
  page ? createElement(GoalLedgerTree, { ledger: { focus: 'Saved goal history', goals: page.goals }, showFocus: false,
    emptyText: page.filter === 'all' ? 'No goals recorded.' : `No ${stateLabels[page.filter].toLowerCase()} goals.`,
    goalExtra: (goal) => goal.id ? createElement(GoalChanges, { key: goal.id, conversationId, scopeId, goalId: goal.id,
      label: goal.goalRef ?? goal.outcome }) : null }) : null,
  // One page needs no pager.
  paged ? createElement('div', { className: 'goal-history-controls' },
    createElement('button', { type: 'button', disabled: busy || !previous.current.length,
      onClick: () => void load(previous.current.at(-1) ?? null, 'previous') }, 'Previous goals'),
    createElement('button', { type: 'button', disabled: busy || !page?.nextCursor,
      onClick: () => void load(page!.nextCursor, 'next') }, 'Next goals')) : null)
}

/** One goal's saved revisions, read when opened: when it was recorded, and what each later observation changed. */
function GoalChanges({ conversationId, scopeId, goalId, label }: {
  conversationId: string; scopeId: string; goalId: string; label: string
}): ReactNode {
  const [revisions, setRevisions] = useState<GoalRevision[] | null>(null)
  const [next, setNext] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const request = useRef<AbortController | null>(null)
  useEffect(() => () => request.current?.abort(), [])
  async function load(after: string | null) {
    request.current?.abort()
    const controller = new AbortController()
    request.current = controller
    setBusy(true)
    setError(null)
    try {
      const page = await loadGoalRevisions(goalRevisionsPath(conversationId, goalId, after), scopeId, goalId, controller.signal)
      if (request.current !== controller) return
      setRevisions((current) => after && current ? [...current, ...page.revisions] : page.revisions)
      setNext(page.nextCursor)
    } catch (failure) {
      if (!controller.signal.aborted && request.current === controller)
        setError(failure instanceof Error && failure.message ? failure.message : 'The server did not answer.')
    } finally {
      if (request.current === controller) setBusy(false)
    }
  }
  return createElement('details', { className: 'goal-changes', onToggle: (event) => {
    if ((event.currentTarget as HTMLDetailsElement).open) {
      if (!revisions && !busy) void load(null)
    } else {
      request.current?.abort()
      setBusy(false)
    }
  } },
  createElement('summary', { 'aria-label': `Changes to ${label}` }, 'Changes'),
  error ? createElement('p', { role: 'alert', className: 'error' }, `The changes to ${label} could not be read: ${error} `,
    createElement('button', { type: 'button', onClick: () => void load(revisions ? next : null) }, 'Retry')) : null,
  revisions ? createElement('ol', null, revisions.map((revision, index) =>
    createElement('li', { key: revision.revision },
      createElement('time', { dateTime: revision.changedAt }, formatDateTime(revision.changedAt)),
      createElement('ul', null, describeGoalRevision(revisions[index - 1] ?? null, revision).map((change, changeIndex) =>
        createElement('li', { key: changeIndex }, change)))))) : null,
  busy ? createElement('p', { role: 'status' }, 'Loading changes…') : null,
  next && !busy && !error ? createElement('button', { type: 'button', onClick: () => void load(next) }, 'Later changes') : null)
}
