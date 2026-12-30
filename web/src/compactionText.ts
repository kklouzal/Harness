import { api } from './appApi.ts'
import { createContentLoader, type ContentLoader } from './contentLoader.ts'
import { isRecord } from './jsonValues.ts'

/** A summary as the agent works with it: the conversation's archive and recent parts, or the single tool results that were
 * summarized at one time. */
export type CompactionText = {
  archiveContent: string
  recentContent: string
  toolResults: { toolExecutionId: string; toolName: string; summary: string }[]
}

export function decodeCompactionText(row: Record<string, unknown>): { id: string; value: CompactionText } | null {
  const { id, archiveContent, recentContent, toolResults } = row
  if (typeof id !== 'string' || typeof archiveContent !== 'string' || typeof recentContent !== 'string' || !Array.isArray(toolResults)) return null
  const results: CompactionText['toolResults'] = []
  for (const result of toolResults as unknown[]) {
    if (!isRecord(result) || typeof result.toolExecutionId !== 'string' || typeof result.toolName !== 'string' || typeof result.summary !== 'string') return null
    results.push({ toolExecutionId: result.toolExecutionId, toolName: result.toolName, summary: result.summary })
  }
  return { id, value: { archiveContent, recentContent, toolResults: results } }
}

/** Reads a summary's text when its divider is opened; the lists name only its size. */
export const createCompactionTextLoader = (conversationId: string): ContentLoader<CompactionText> => createContentLoader({
  read: (ids, signal) => Promise.all(ids.map((id) => api<unknown>(
    `/api/conversations/${encodeURIComponent(conversationId)}/compactions/${encodeURIComponent(id)}`, { signal }))),
  decodeRow: decodeCompactionText,
})
