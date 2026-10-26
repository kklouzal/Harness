/** One rendered row of a file tool's unified diff. Numbers are 1-based; null where a row has none. */
export type FileDiffLine = {
  kind: 'hunk' | 'context' | 'add' | 'remove' | 'note'
  oldLine: number | null
  newLine: number | null
  text: string
}

export type FileDiff = { lines: FileDiffLine[]; added: number; removed: number; truncated: boolean }

const DIFF_TOOLS = new Set(['file_edit', 'file_create'])
// A count is omitted when it is 1 (git's form); file tool diffs always carry both.
const HUNK = /^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@/

/**
 * The `diff` of a file_edit or replacing file_create result (hunks-only unified text plus
 * counts; docs/execution.md), or null when the tool is another one, the result is not that
 * JSON, or it carries no diff. Malformed rows are kept as notes rather than dropped.
 */
export function fileToolDiff(toolName: string | null, resultJson: string): FileDiff | null {
  if (toolName === null || !DIFF_TOOLS.has(toolName)) return null
  let value: unknown
  try { value = JSON.parse(resultJson) } catch { return null }
  if (value === null || typeof value !== 'object' || Array.isArray(value)) return null
  const diff = (value as Record<string, unknown>).diff
  if (diff === null || typeof diff !== 'object' || Array.isArray(diff)) return null
  const { unified, added, removed, truncated } = diff as Record<string, unknown>
  if (typeof unified !== 'string' || !Number.isInteger(added) || !Number.isInteger(removed)
    || typeof truncated !== 'boolean') return null
  return { lines: parseUnifiedHunks(unified), added: added as number, removed: removed as number, truncated }
}

/** Rows of unified hunks (from the first `@@` line on); anything else becomes a note row. */
export function parseUnifiedHunks(unified: string): FileDiffLine[] {
  const rows = unified.split('\n')
  if (rows.at(-1) === '') rows.pop()
  const lines: FileDiffLine[] = []
  let oldLine = 0
  let newLine = 0
  for (const row of rows) {
    const hunk = HUNK.exec(row)
    if (hunk) {
      // A zero-length side names the line before it; the next row of that side is never shown.
      oldLine = Number(hunk[1]) + (hunk[2] === '0' ? 1 : 0)
      newLine = Number(hunk[3]) + (hunk[4] === '0' ? 1 : 0)
      lines.push({ kind: 'hunk', oldLine: null, newLine: null, text: row })
    } else if (row.startsWith(' ')) lines.push({ kind: 'context', oldLine: oldLine++, newLine: newLine++, text: row })
    else if (row.startsWith('-')) lines.push({ kind: 'remove', oldLine: oldLine++, newLine: null, text: row })
    else if (row.startsWith('+')) lines.push({ kind: 'add', oldLine: null, newLine: newLine++, text: row })
    else lines.push({ kind: 'note', oldLine: null, newLine: null, text: row })
  }
  return lines
}
