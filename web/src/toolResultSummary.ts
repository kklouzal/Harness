import { isRecord } from './jsonValues.ts'

// A readable account of what a memory tool call did, shown above its raw result. Results are stored for years and
// their shapes changed over releases, so every field is optional here: a result this module does not understand has no
// summary (null) and the transcript shows the raw result alone, never a broken or half-filled one.

export type ToolResultSummary = {
  /** One sentence: what the call did and what came of it. */
  headline: string
  /** What it found, stored or listed, one line each (bounded). */
  items: string[]
  /** The result's own note (reduced coverage, "nothing has changed yet"), when it carries one. */
  note: string | null
}

const MAX_ITEMS = 12
const MAX_ITEM_LENGTH = 240

const text = (value: unknown): string | null => typeof value === 'string' && value.trim() ? value.trim() : null
const oneLine = (value: string): string => {
  const flat = value.replace(/\s+/g, ' ').trim()
  return flat.length <= MAX_ITEM_LENGTH ? flat : `${flat.slice(0, MAX_ITEM_LENGTH - 1)}…`
}
const count = (n: number, one: string, many = `${one}s`) => `${n.toLocaleString('en-US')} ${n === 1 ? one : many}`

function parse(json: string | null | undefined): Record<string, unknown> | null {
  if (!json) return null
  try {
    const value: unknown = JSON.parse(json)
    return isRecord(value) ? value : null
  } catch { return null }
}

/** A memory entry in any of the shapes results have used: title and path when listed, else its snippet or content. */
function entryLine(entry: unknown): string | null {
  if (typeof entry === 'string') return text(entry) && oneLine(entry)
  if (!isRecord(entry)) return null
  const title = text(entry.title), path = text(entry.path)
  const body = text(entry.snippet) ?? text(entry.content) ?? text(entry.text) ?? text(entry.markdown)
  const status = text(entry.curation_status)
  const head = title && path ? `${title} (${path})` : title ?? path
  const line = head && body ? `${head}: ${body}` : head ?? body
  return line ? oneLine(status && status !== 'curated' ? `${line} · ${status.replaceAll('_', ' ')}` : line) : null
}

const curationWords = (status: string | null) => status ? ` Curation: ${status.replaceAll('_', ' ')}.` : ''

/**
 * The summary of a finished `memory_search`, `memory_get`, `memory_list` or `memory_edit` call, from its arguments
 * (`argumentsJson`: the call's arguments when the row carries them as JSON) and its result; null for any other tool, a
 * result that is not JSON, or a shape without anything recognisable.
 */
export function toolResultSummary(toolName: string | null, argumentsJson: string | null | undefined, resultJson: string | null | undefined): ToolResultSummary | null {
  if (toolName === null || !toolName.startsWith('memory_')) return null
  const result = parse(resultJson)
  if (!result) return null
  const call = parse(argumentsJson)
  const note = text(result.note)
  switch (toolName) {
    case 'memory_search': {
      const rows = Array.isArray(result.results) ? result.results : Array.isArray(result.memories) ? result.memories : null
      if (!rows) return null
      const items = rows.map(entryLine).filter((line): line is string => line !== null)
      const query = text(call?.query)
      const about = query ? ` for “${oneLine(query)}”` : ''
      return {
        headline: rows.length === 0 ? `Searched memory${about}: nothing found.` : `Searched memory${about}: ${count(rows.length, 'result')}.`,
        items: items.slice(0, MAX_ITEMS), note,
      }
    }
    case 'memory_list': {
      const rows = Array.isArray(result.memories) ? result.memories : Array.isArray(result.results) ? result.results : null
      if (!rows) return null
      return {
        headline: rows.length === 0 ? 'Listed recent memory: none yet.' : `Listed recent memory: ${count(rows.length, 'entry', 'entries')}.`,
        items: rows.map(entryLine).filter((line): line is string => line !== null).slice(0, MAX_ITEMS), note,
      }
    }
    case 'memory_get': {
      if (typeof result.found !== 'boolean' && !isRecord(result.memory) && !isRecord(result.receipt)) return null
      const receipt = isRecord(result.receipt) ? result.receipt : null
      const memory = entryLine(result.memory)
      const pages = receipt && Array.isArray(receipt.pages) ? receipt.pages.map(entryLine).filter((line): line is string => line !== null) : []
      const receiptLine = receipt
        ? oneLine(`Request: ${text(receipt.action) ?? 'memory request'}${curationWords(text(receipt.curation_status)).trimEnd()}${
          text(receipt.outcome) ? ` Outcome: ${text(receipt.outcome)!.replaceAll('_', ' ')}.` : ''}${
          text(receipt.error) ? ` Error: ${text(receipt.error)!.replaceAll('_', ' ')}.` : ''}${
          receipt.recall_suppressed === true ? ' Recall of it is suppressed.' : ''}`)
        : null
      const found = result.found === true || memory !== null || receipt !== null
      return {
        headline: found ? 'Read a memory entry.' : 'Looked up a memory entry: not found.',
        items: [memory, receiptLine, ...pages.map((page) => `Page: ${page}`)].filter((line): line is string => line !== null).slice(0, MAX_ITEMS),
        note,
      }
    }
    case 'memory_edit': {
      const action = text(result.action) ?? text(call?.action)
      if (!action && result.queued === undefined) return null
      const verb = action === 'remember' ? 'Remember' : action === 'revise' ? 'Revise' : action === 'forget' ? 'Forget' : 'Memory'
      const state = result.saved === true || result.searchable_now === true ? 'saved and searchable now'
        : result.applied === false ? 'queued; nothing has changed until curation applies it'
          : result.queued === true ? 'queued' : 'recorded'
      const content = text(call?.content) ?? text(call?.text) ?? text(call?.memory)
      return {
        headline: `${verb} request ${state}.${curationWords(text(result.curation_status))}`,
        items: content ? [oneLine(content)] : [], note,
      }
    }
    default: return null
  }
}
