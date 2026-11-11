import { hasServerText, isRecord } from './jsonValues.ts'
import { hasGoalParentCycle, validGoalReferences } from './goalReferences.ts'
import { api } from './appApi.ts'
import type { GoalLedgerGoal } from './appTypes.ts'

export type GoalHistoryPage = { scopeId: string; goals: GoalLedgerGoal[]; nextCursor: string | null }

/** The list route's `state` values; `all` is its default and is not sent. */
export const goalHistoryStates = ['all', 'active', 'paused', 'satisfied', 'cancelled'] as const
export type GoalHistoryState = typeof goalHistoryStates[number]

export function goalHistoryPath(conversationId: string, runId?: string, cursor?: string | null, state: GoalHistoryState = 'all'): string {
  const query = new URLSearchParams({ limit: '25' })
  if (state !== 'all') query.set('state', state)
  if (runId) query.set('runId', runId)
  if (cursor) query.set('after', cursor)
  return `/api/conversations/${encodeURIComponent(conversationId)}/goals?${query}`
}

export async function loadGoalHistoryPage(path: string, scopeId: string, signal: AbortSignal,
  request: (path: string, init: RequestInit) => Promise<unknown> = api): Promise<GoalHistoryPage> {
  const value = await request(path, { signal })
  signal.throwIfAborted()
  const states = new Set(['active', 'paused', 'satisfied', 'cancelled'])
  const kinds = new Set(['constraint', 'acceptance', 'progress', 'blocker', 'question', 'dependency'])
  const id = (text: unknown): text is string => typeof text === 'string' &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(text)
  const seen = new Set<string>()
  if (!isRecord(value) || value.scopeId !== scopeId || !Array.isArray(value.goals) || value.goals.length > 50 ||
      !(value.nextCursor === null || typeof value.nextCursor === 'string' && value.nextCursor.length <= 512) ||
      new TextEncoder().encode(JSON.stringify(value)).length > 525_312 ||
      !value.goals.every((goal) => {
        if (!isRecord(goal) || !validGoalReferences(goal) || !id(goal.id) || seen.has(goal.id) || typeof goal.outcome !== 'string' ||
            !hasServerText(goal.outcome) || typeof goal.state !== 'string' || !states.has(goal.state) ||
            !(goal.parentId == null || id(goal.parentId)) ||
            !(goal.supportPending === undefined || typeof goal.supportPending === 'boolean') ||
            !Array.isArray(goal.details) || !goal.details.every((detail) => isRecord(detail) && id(detail.id) &&
              typeof detail.kind === 'string' && kinds.has(detail.kind) &&
              typeof detail.text === 'string' && hasServerText(detail.text))) return false
        seen.add(goal.id)
        return true
      })) throw new Error('Goal history changed scope or returned an invalid page. Reload the conversation.')
  const page = value as GoalHistoryPage
  const parents = new Map(page.goals.map((goal) => [goal.id!, goal.parentId]))
  if (hasGoalParentCycle(parents)) throw new Error('Goal history contains a cyclic hierarchy.')

  return page
}
