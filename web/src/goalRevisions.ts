import { api } from './appApi.ts'
import { hasServerText, isRecord } from './jsonValues.ts'

// One goal's saved revisions (GET /api/conversations/{id}/goals/{goalId}/history), oldest first. The
// route returns each revision's stored goal; only the fields a person reads are decoded here.
type RevisionDetail = { id: string; kind: string; text: string; retracted: boolean }
export type GoalRevision = { revision: string; changedAt: string; outcome: string; state: string; details: RevisionDetail[] }
export type GoalRevisionPage = { revisions: GoalRevision[]; nextCursor: string | null }

export function goalRevisionsPath(conversationId: string, goalId: string, cursor?: string | null): string {
  const query = new URLSearchParams({ limit: '50' })
  if (cursor) query.set('after', cursor)
  return `/api/conversations/${encodeURIComponent(conversationId)}/goals/${encodeURIComponent(goalId)}/history?${query}`
}

const states = new Set(['active', 'paused', 'satisfied', 'cancelled'])
const invalid = () => new Error('Goal changes returned an invalid page. Reload the conversation.')

export async function loadGoalRevisions(path: string, scopeId: string, goalId: string, signal: AbortSignal,
  request: (path: string, init: RequestInit) => Promise<unknown> = api): Promise<GoalRevisionPage> {
  const value = await request(path, { signal })
  signal.throwIfAborted()
  if (!isRecord(value) || value.scopeId !== scopeId || value.goalId !== goalId || !Array.isArray(value.revisions) ||
      value.revisions.length > 50 || !(value.nextCursor === null || typeof value.nextCursor === 'string' && value.nextCursor.length <= 512))
    throw invalid()
  const revisions = value.revisions.map((item): GoalRevision => {
    const goal = isRecord(item) ? item.goal : null
    if (!isRecord(item) || typeof item.revision !== 'string' || !/^[1-9][0-9]{0,18}$/.test(item.revision) ||
        typeof item.changedAt !== 'string' || !Number.isFinite(Date.parse(item.changedAt)) || !isRecord(goal) ||
        typeof goal.outcome !== 'string' || !hasServerText(goal.outcome) || typeof goal.state !== 'string' ||
        !states.has(goal.state) || !Array.isArray(goal.details)) throw invalid()
    return { revision: item.revision, changedAt: item.changedAt, outcome: goal.outcome, state: goal.state,
      details: goal.details.map((detail): RevisionDetail => {
        if (!isRecord(detail) || typeof detail.id !== 'string' || typeof detail.kind !== 'string' ||
            typeof detail.text !== 'string' || typeof detail.retracted !== 'boolean') throw invalid()
        return { id: detail.id, kind: detail.kind, text: detail.text, retracted: detail.retracted }
      }) }
  })
  return { revisions, nextCursor: value.nextCursor }
}

/** What a person would notice between two consecutive revisions of one goal; `previous` is null for the
 * first one shown. A revision can change only evidence bookkeeping, which has no visible difference. */
export function describeGoalRevision(previous: GoalRevision | null, current: GoalRevision): string[] {
  if (!previous) return [`${current.state}: ${current.outcome}`]
  const changes: string[] = []
  if (previous.state !== current.state) changes.push(`State: ${previous.state} → ${current.state}`)
  if (previous.outcome !== current.outcome) changes.push(`Outcome reworded: ${current.outcome}`)
  const before = new Map(previous.details.map((detail) => [detail.id, detail]))
  for (const detail of current.details) {
    const earlier = before.get(detail.id)
    if (!earlier || earlier.retracted && !detail.retracted) { if (!detail.retracted) changes.push(`Added ${detail.kind}: ${detail.text}`) }
    else if (!earlier.retracted && detail.retracted) changes.push(`Withdrew ${detail.kind}: ${earlier.text}`)
    else if (!detail.retracted && (earlier.text !== detail.text || earlier.kind !== detail.kind)) changes.push(`Changed ${detail.kind}: ${detail.text}`)
  }
  return changes.length ? changes : ['Supporting evidence or references changed; the goal reads the same.']
}
