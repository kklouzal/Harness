import { createElement, type ReactElement, type ReactNode } from 'react'
import { insertCompactionBoundaries, orderedTranscriptItemsWithReasoning, type SequencedCompaction, type SequencedRunError, type SequencedMessage, type SequencedReasoning, type SequencedTool } from './transcript.ts'

export type TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction> =
  | { kind: 'message'; key: string; message: Message }
  | { kind: 'tool-group'; key: string; tools: Tool[] }
  | { kind: 'reasoning'; key: string; reasoning: Reasoning }
  | { kind: 'failure'; key: string; run: FailedRun }
  | { kind: 'compaction'; key: string; compaction: Compaction }

export function prepareTranscript<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedRunError = SequencedRunError,
  Compaction extends SequencedCompaction = SequencedCompaction,
>(
  messages: Message[],
  tools: Tool[],
  reasoning: Reasoning[] = [],
  failedRuns: FailedRun[] = [],
  compactions: Compaction[] = [],
  /** No older history exists than what is given. */
  complete = true,
): TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>[] {
  const items = insertCompactionBoundaries(
    orderedTranscriptItemsWithReasoning(messages, tools, reasoning, failedRuns),
    compactions,
    complete,
  )
  // One pass: a provider turn's tools share the row created at the group's first item.
  const rows: TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>[] = []
  const toolGroups = new Map<string, Tool[]>()
  for (const item of items) {
    switch (item.kind) {
      case 'tool': {
        const tool = item.tool
        const key = tool.providerTurnId
          ? `${tool.runId}:${tool.providerTurnId}`
          : `${tool.runId}:execution:${tool.id}`
        const group = toolGroups.get(key)
        if (group) group.push(tool)
        else {
          const tools = [tool]
          toolGroups.set(key, tools)
          rows.push({ kind: 'tool-group', key: `tool-group:${key}`, tools })
        }
        break
      }
      case 'message': rows.push({ kind: 'message', key: `message:${item.message.id}`, message: item.message }); break
      case 'reasoning': rows.push({ kind: 'reasoning', key: `reasoning:${item.reasoning.id}`, reasoning: item.reasoning }); break
      case 'failure': rows.push({ kind: 'failure', key: `failure:${item.run.id}`, run: item.run }); break
      case 'compaction': rows.push({ kind: 'compaction', key: `compaction:${item.compaction.id}`, compaction: item.compaction }); break
    }
  }
  return rows
}

/** Reusable row elements by row key, valid while the caller's renderers and their inputs
 * are unchanged; the caller replaces the cache whenever any renderer input changes. */
export type TranscriptElementCache = Map<string, { item: unknown; element: ReactElement }>

const sameTools = (left: unknown, right: readonly unknown[]) => Array.isArray(left) &&
  left.length === right.length && left.every((tool, index) => tool === right[index])

export type TranscriptInterleave = {
  leading?: readonly ReactElement[]
  before: ReadonlyMap<string, readonly ReactElement[]>
  after: ReadonlyMap<string, readonly ReactElement[]>
  trailing?: readonly ReactElement[]
}

/** Render only the prepared rows supplied; omitted history never constructs rich content.
 * With `elements`, a row whose data objects are the ones it was last rendered with reuses
 * that element, so React skips the row entirely: moving the history window, or preparing
 * the rows again after unrelated data changed, renders only new or changed rows.
 * Consecutive rows `isRewound` reports (hidden by a files-and-conversation rewind) render
 * inside one collapsed group with the summaries between them, which is itself a keyed history row. */
export function renderTranscript<Message, Tool, Reasoning, FailedRun, Compaction>(
  rows: TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>[],
  renderMessage: (message: Message) => ReactNode,
  renderToolGroup: (tools: Tool[]) => ReactNode,
  renderReasoning: (reasoning: Reasoning) => ReactNode = () => null,
  renderFailure: (run: FailedRun) => ReactNode = () => null,
  renderCompaction: (compaction: Compaction) => ReactNode = () => null,
  elements?: TranscriptElementCache,
  isRewound: (row: TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>) => boolean = () => false,
  /** Extra content shown with a row and part of it (a caller changing this replaces `elements`). */
  decorate?: (key: string) => { before: ReactNode; after: ReactNode } | null,
  /** Rendered first in the history, with its own transcript key. */
  leading?: ReactElement | null,
  /** Keyed history entries of their own (each with a transcript key) shown before or after a row, first, or last: not part
   * of the row, so changing them renders no row again. */
  interleave?: TranscriptInterleave | null,
): ReactNode {
  const rendered = rows.map((row) => {
    const item = row.kind === 'message' ? row.message : row.kind === 'tool-group' ? row.tools
      : row.kind === 'reasoning' ? row.reasoning : row.kind === 'failure' ? row.run : row.compaction
    const cached = elements?.get(row.key)
    if (cached && (row.kind === 'tool-group' ? sameTools(cached.item, row.tools) : cached.item === item))
      return cached.element
    const decoration = decorate?.(row.key)
    const element = createElement(
      'div',
      { key: row.key, 'data-transcript-key': row.key },
      decoration?.before,
      row.kind === 'message' ? renderMessage(row.message)
        : row.kind === 'tool-group' ? renderToolGroup(row.tools)
          : row.kind === 'reasoning' ? renderReasoning(row.reasoning)
            : row.kind === 'failure' ? renderFailure(row.run) : renderCompaction(row.compaction),
      decoration?.after,
    )
    elements?.set(row.key, { item, element })
    return element
  })
  const history: ReactElement[] = leading ? [leading] : []
  if (interleave?.leading) history.push(...interleave.leading)
  const withInterleaved = (index: number): ReactElement[] => {
    const key = rows[index]!.key
    const before = interleave?.before.get(key), after = interleave?.after.get(key)
    return before || after ? [...before ?? [], rendered[index]!, ...after ?? []] : [rendered[index]!]
  }
  for (let index = 0; index < rows.length;) {
    if (!isRewound(rows[index]!)) {
      history.push(...withInterleaved(index))
      index++
      continue
    }
    const start = index
    for (let next = index; next < rows.length; next++) {
      if (isRewound(rows[next]!)) index = next + 1
      else if (rows[next]!.kind !== 'compaction') break
    }
    const key = `rewound:${rows[start]!.key}`
    const count = index - start
    const children: ReactElement[] = []
    for (let at = start; at < index; at++) children.push(...withInterleaved(at))
    history.push(createElement(
      'details',
      { key, 'data-transcript-key': key, className: 'rewound-history' },
      createElement('summary', null, 'Rewound', createElement('span', null, `${count} ${count === 1 ? 'item' : 'items'}`)),
      ...children,
    ))
  }
  if (interleave?.trailing) history.push(...interleave.trailing)
  return createElement('div', { className: 'chat-history', 'data-transcript-history': true, role: 'log' }, history)
}

type RewindableRow =
  | { kind: 'message'; message: { rewound?: boolean; runId: string | null; runSequence: number | null } }
  | { kind: 'tool-group'; tools: readonly { rewound?: boolean }[] }
  | { kind: 'reasoning'; reasoning: { rewound?: boolean } }
  | { kind: 'failure'; run: { id: string } }
  | { kind: 'compaction' }

/** The runs a rewind hid whole: their turn-opening user message is hidden. Runs carry no flag of their own. */
export function rewoundRunIds(rows: readonly RewindableRow[]): ReadonlySet<string> {
  const ids = new Set<string>()
  for (const row of rows)
    if (row.kind === 'message' && row.message.rewound === true && row.message.runId !== null && row.message.runSequence === 0)
      ids.add(row.message.runId)
  return ids
}

/** Rows a rewind (or an edit and resend) hid stay in the transcript, collapsed; a hidden run's failure card goes with
 * them, so the turns before and after it collapse into one group. */
export const isRewoundRow = (row: RewindableRow, rewoundRuns: ReadonlySet<string>): boolean => row.kind === 'message' ? row.message.rewound === true
  : row.kind === 'tool-group' ? row.tools.every((tool) => tool.rewound === true)
    : row.kind === 'reasoning' ? row.reasoning.rewound === true
      : row.kind === 'failure' && rewoundRuns.has(row.run.id)
