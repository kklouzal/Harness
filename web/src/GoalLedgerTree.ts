import { createElement, Fragment, type ReactNode } from 'react'
import type { ConversationGoalLedger, GoalLedgerGoal } from './appTypes.ts'

/** The conversation's working view (`showFocus`), or one page of saved goals (Browse all goals), where
 * a parent, constraint or related goal that is not listed is on another page and `emptyText` names the filter. */
export function GoalLedgerTree({ ledger, showFocus = true, emptyText = 'No goals recorded.', goalExtra }: {
  ledger: NonNullable<ConversationGoalLedger['ledger']>; showFocus?: boolean; emptyText?: string
  /** Rendered under a goal's details, before its child goals (Browse all goals: its saved changes). */
  goalExtra?: (goal: GoalLedgerGoal) => ReactNode
}): ReactNode {
  const elsewhere = showFocus ? 'outside this working view' : 'not on this page'
  const goals = ledger.goals
  // The focus sentence is shown only when it says more than the goal marked "Current focus" below it: the observer
  // usually repeats that goal's outcome, and the inspector's closed summary already shows the sentence.
  const sameText = (left: string, right: string) => left.trim().toLowerCase() === right.trim().toLowerCase()
  const primary = goals.find((goal) => Boolean(goal.id) && goal.id === ledger.primaryGoalId)
  const focusSaysMore = showFocus && (!primary || !sameText(primary.outcome, ledger.focus))
  const ids = new Set(goals.map((goal) => goal.id).filter(Boolean))
  const goalRefs = new Set(goals.map((goal) => goal.goalRef).filter(Boolean))
  const detailRefs = new Set(goals.flatMap((goal) => goal.details.map((detail) => detail.detailRef)).filter(Boolean))
  const children = new Map<string, GoalLedgerGoal[]>()
  const roots: GoalLedgerGoal[] = []
  for (const goal of goals) {
    if (goal.parentId && ids.has(goal.parentId)) {
      const siblings = children.get(goal.parentId) ?? []
      siblings.push(goal)
      children.set(goal.parentId, siblings)
    } else roots.push(goal)
  }
  const render = (goal: GoalLedgerGoal, index: number): ReactNode => {
    const branch = goal.id ? children.get(goal.id) ?? [] : []
    const focus = Boolean(goal.id) && goal.id === ledger.primaryGoalId
    const heading = [
      createElement('span', { key: 'state', className: `goal-state ${goal.state}` }, goal.state), ' ',
      createElement('strong', { key: 'outcome' }, goal.goalRef ? `${goal.goalRef}: ${goal.outcome}` : goal.outcome),
      focus ? ' ' : null, focus ? createElement('small', { key: 'focus' }, 'Current focus') : null,
    ]
    const content = createElement(Fragment, null,
      goal.supportPending ? createElement('p', { className: 'goal-support-review' },
        'Supporting evidence changed; this goal needs review.') : null,
      goal.parentId && !ids.has(goal.parentId) ? createElement('small', null,
        goal.parentRef ? `Parent ${goal.parentRef} is ${elsewhere}.` : `Parent goal is ${elsewhere}.`) : null,
      goal.constraintRefs?.length ? createElement('p', null, `Bound constraints: ${goal.constraintRefs.join(', ')}`,
        goal.constraintRefs.some((reference) => !detailRefs.has(reference)) ? ` (constraints ${elsewhere} are not shown)` : null) : null,
      goal.details.length ? createElement('ul', null, goal.details.map((detail, detailIndex) =>
        createElement('li', { key: detail.id ?? `${detail.kind}-${detailIndex}` },
          // The labels are styled inline; real spaces keep them separate words in text and speech. The
          // reference keeps its case (d4), as in "Bound constraints" and in what the agent is told.
          detail.detailRef ? createElement('span', { className: 'goal-ref' }, detail.detailRef) : null, detail.detailRef ? ' ' : null,
          createElement('span', null, detail.kind), ' ', detail.text,
          detail.relatedGoalRef ? ` (related goal: ${detail.relatedGoalRef}${goalRefs.has(detail.relatedGoalRef) ? '' : `, ${elsewhere}`})` : null,
          detail.supportPending ? ' ' : null,
          detail.supportPending ? createElement('small', { className: 'goal-support-review' }, 'Supporting evidence needs review.') : null))) : null,
      goalExtra?.(goal) ?? null,
      branch.length ? createElement('ol', null, branch.map(render)) : null,
    )
    return createElement('li', { key: goal.id ?? `${goal.outcome}-${index}`, 'data-goal-id': goal.id },
      branch.length ? createElement('details', { open: goal.state === 'active' },
        createElement('summary', null, ...heading), content)
        : createElement(Fragment, null, createElement('div', null, ...heading), content))
  }
  return createElement(Fragment, null,
    focusSaysMore ? createElement('p', null, createElement('strong', null, 'Current focus'), ' ', ledger.focus) : null,
    goals.length ? createElement('ol', null, roots.map(render))
      : createElement('p', null, emptyText),
    ledger.version === 3 && goals.some((goal) => goal.parentRef) ? createElement('p', null,
      'Child goals inherit their ancestors’ constraints.') : null,
    // The working view lists closed goals as outcome records; canonical history keeps their details.
    showFocus && ledger.version === 3 && goals.some((goal) => goal.state === 'satisfied' || goal.state === 'cancelled')
      ? createElement('p', null, 'Satisfied and cancelled goals show their outcome only; Browse all goals lists their recorded details.') : null,
    ledger.historyAvailable ? createElement('p', null, 'Additional goals are available in goal history.') : null,
  )
}
