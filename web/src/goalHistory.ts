import { validGoalReferences } from './goalReferences.ts'
import { api } from './appApi.ts'
import type { GoalLedgerGoal } from './appTypes.ts'

export type GoalHistoryPage = { scopeId: string; goals: GoalLedgerGoal[]; nextCursor: string | null }

export function goalHistoryPath(conversationId: string, runId?: string, cursor?: string | null): string {
  const query = new URLSearchParams({ limit: '25' })
  if (runId) query.set('runId', runId)
  if (cursor) query.set('after', cursor)
  return `/api/conversations/${encodeURIComponent(conversationId)}/goals?${query}`
}

export async function loadGoalHistoryPage(path: string, scopeId: string, signal: AbortSignal,
  request: (path: string, init: RequestInit) => Promise<unknown> = api): Promise<GoalHistoryPage> {
  const value = await request(path, { signal })
  signal.throwIfAborted()
  const record = (item: unknown): item is Record<string, unknown> =>
    item !== null && typeof item === 'object' && !Array.isArray(item)
  const states = new Set(['active', 'paused', 'satisfied', 'cancelled'])
  const kinds = new Set(['constraint', 'acceptance', 'progress', 'blocker', 'question', 'dependency'])
  const id = (text: unknown): text is string => typeof text === 'string' &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(text)
  const seen = new Set<string>()
  if (!record(value) || value.scopeId !== scopeId || !Array.isArray(value.goals) || value.goals.length > 50 ||
      !(value.nextCursor === null || typeof value.nextCursor === 'string' && value.nextCursor.length <= 512) ||
      new TextEncoder().encode(JSON.stringify(value)).length > 525_312 ||
      !value.goals.every((goal) => {
        if (!record(goal) || !validGoalReferences(goal) || !id(goal.id) || seen.has(goal.id) || typeof goal.outcome !== 'string' ||
            !goal.outcome.trim() || typeof goal.state !== 'string' || !states.has(goal.state) ||
            !(goal.parentId == null || id(goal.parentId)) ||
            !(goal.supportPending === undefined || typeof goal.supportPending === 'boolean') ||
            !Array.isArray(goal.details) || !goal.details.every((detail) => record(detail) && id(detail.id) &&
              typeof detail.kind === 'string' && kinds.has(detail.kind) &&
              typeof detail.text === 'string' && detail.text.trim().length > 0)) return false
        seen.add(goal.id)
        return true
      })) throw new Error('Goal history changed scope or returned an invalid page. Reload the conversation.')
  const page = value as GoalHistoryPage
  const parents = new Map(page.goals.map((goal) => [goal.id!, goal.parentId]))
  for (const goal of page.goals) {
    const branch = new Set<string>()
    let current = goal.id
    while (current && parents.has(current)) {
      if (branch.has(current)) throw new Error('Goal history contains a cyclic hierarchy.')
      branch.add(current)
      current = parents.get(current) ?? undefined
    }
  }
  return page
}
