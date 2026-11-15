// The owner's memory requests from the Wiki view (server: MemoryWikiEndpoints edits): the same
// explicit queue the agent's memory_edit tool writes to. A request is queued, then curated.
import { isRecord, isUuid } from './jsonValues.ts'
import { maintenanceFailureLabel } from './wikiMaintenanceLabels.ts'
import { wikiPath } from './wikiNavigation.ts'

export type MemoryEditAction = 'remember' | 'revise' | 'forget'
export type MemoryEdit = {
  id: string
  action: MemoryEditAction
  snippet: string
  truncated: boolean
  status: 'pending' | 'processing' | 'curated' | 'failed'
  outcome: string | null
  pagePaths: string[]
  error: string | null
  createdAt: string
  updatedAt: string
}

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

/** The server's bound, in Unicode scalar values after trimming. */
export const MEMORY_EDIT_MAX_LENGTH = 32_768

export const memoryEditActions: readonly { action: MemoryEditAction; label: string; verb: string; placeholder: string }[] = [
  { action: 'remember', label: 'Remember', verb: 'Remember this', placeholder: 'A fact, preference or decision to keep…' },
  { action: 'revise', label: 'Correct', verb: 'Send correction', placeholder: 'What is wrong and what is right instead…' },
  { action: 'forget', label: 'Forget', verb: 'Forget this', placeholder: 'What to remove from memory…' },
]

const actions = new Set(['remember', 'revise', 'forget'])
const statuses = new Set(['pending', 'processing', 'curated', 'failed'])
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))

export function memoryEditsPath(agentId: string): string {
  return `/api/agents/${encodeURIComponent(agentId)}/memory-wiki/edits`
}

export function decodeMemoryEdits(value: unknown): MemoryEdit[] {
  if (!isRecord(value) || !Array.isArray(value.edits) || value.edits.length > 100) throw new Error('Memory requests are invalid.')
  for (const edit of value.edits)
    if (!isRecord(edit) || !isUuid(edit.id) || !actions.has(edit.action as string) || typeof edit.snippet !== 'string' ||
        typeof edit.truncated !== 'boolean' || !statuses.has(edit.status as string) ||
        !(edit.outcome === null || typeof edit.outcome === 'string') ||
        !Array.isArray(edit.pagePaths) || edit.pagePaths.length > 8 || !edit.pagePaths.every((path) => typeof path === 'string') ||
        !(edit.error === null || typeof edit.error === 'string') || !timestamp(edit.createdAt) || !timestamp(edit.updatedAt))
      throw new Error('Memory requests are invalid.')
  return value.edits as MemoryEdit[]
}

/** The request text as the server will store it, or why it cannot be sent. */
export function validateMemoryEdit(content: string, prefix = ''): { content: string } | { error: string } {
  const trimmed = content.trim()
  if (!trimmed) return { error: 'Write what to remember, correct or forget.' }
  let length = 0, prefixLength = 0
  for (const _ of trimmed) length += 1
  for (const _ of prefix) prefixLength += 1
  const limit = MEMORY_EDIT_MAX_LENGTH - prefixLength
  if (length > limit) return { error: `Shorten the request to ${limit.toLocaleString()} characters (it has ${length.toLocaleString()}).` }
  return { content: prefix + trimmed }
}

/** Queues one request. `acknowledged` runs once the server accepted it, before the reply is checked, so a
 * malformed reply is never a reason to send the request again. */
export async function submitMemoryEdit(request: Request, agentId: string, action: MemoryEditAction, content: string, acknowledged: () => void): Promise<void> {
  const result = await request<unknown>(memoryEditsPath(agentId), {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ action, content }),
  })
  acknowledged()
  if (!isRecord(result) || !isUuid(result.id)) throw new Error('The request was queued, but its receipt was invalid. Refresh the list; do not send it again.')
}

const outcomes: Record<string, string> = {
  applied: 'Applied',
  updated: 'Updated',
  removed: 'Removed',
  already_represented: 'Already in the Wiki',
  not_retained: 'Not kept',
}

/** What became of a request, in words. */
export function memoryEditStatusLabel(edit: MemoryEdit): string {
  switch (edit.status) {
    case 'pending': return edit.error ? `Waiting to retry (${maintenanceFailureLabel(edit.error)})` : 'Waiting for the curator'
    case 'processing': return 'Curating now'
    case 'failed': return `Failed${edit.error ? `: ${maintenanceFailureLabel(edit.error)}` : ''}`
    case 'curated': return edit.outcome === null ? 'Curated' : outcomes[edit.outcome] ?? edit.outcome.replaceAll('_', ' ')
  }
}

/** The pages an outcome names that can be opened (valid Wiki paths only). */
export function memoryEditPages(edit: MemoryEdit): string[] {
  return edit.pagePaths.filter(wikiPath)
}

/** A request about one page starts by naming it, so the curator routes it there. */
export function pageEditPrefix(path: string, title: string): string {
  return `On the Wiki page "${title}" (${path}): `
}
