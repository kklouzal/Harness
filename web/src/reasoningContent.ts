import { sortByTimestampThenId } from './timestampOrder.ts'
import type { ContentRowDecoder } from './contentLoader.ts'
import type { ReasoningMessage } from './appTypes.ts'

/** The reasoning-content read path for `ids` (comma-separated UUIDs; no escaping needed). */
export const reasoningContentPath = (conversationId: string, ids: readonly string[]) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/reasoning-messages/content?ids=${ids.map(encodeURIComponent).join(',')}`

/** `{ id, content }` with nonempty text. */
export const decodeReasoningContentRow: ContentRowDecoder<string> = (row) =>
  typeof row.id === 'string' && typeof row.content === 'string' && row.content.length > 0
    ? { id: row.id, value: row.content }
    : null

/**
 * Rows merged by ID in (createdAt, id) order. Rows are insert-only, so a row whose text is
 * known keeps it: a later copy read without its text never drops it. Only a rewind's
 * `rewound` flag can change afterwards, and the update carries it.
 */
export function mergeReasoningMessages(current: ReasoningMessage[], updates: ReasoningMessage[]): ReasoningMessage[] {
  const merged = new Map(current.map((row) => [row.id, row]))
  for (const row of updates) {
    const known = merged.get(row.id)
    if (known?.content === undefined) merged.set(row.id, row)
    else if (known.rewound !== row.rewound) {
      const { rewound: _previous, ...text } = known
      merged.set(row.id, row.rewound ? { ...text, rewound: true } : text)
    }
  }
  return sortByTimestampThenId(merged.values(), (row) => row.createdAt, (row) => row.id)
}
