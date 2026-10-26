import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeReasoningContentRow, mergeReasoningMessages, reasoningContentPath } from './reasoningContent.ts'
import type { ReasoningMessage } from './appTypes.ts'

test('the reasoning content path lists IDs comma-separated under the conversation', () => {
  assert.equal(reasoningContentPath('c/1', ['a', 'b']), '/api/conversations/c%2F1/reasoning-messages/content?ids=a,b')
})

test('reasoning content rows need an ID and nonempty text', () => {
  assert.deepEqual(decodeReasoningContentRow({ id: 'a', content: 'x' }), { id: 'a', value: 'x' })
  for (const row of [{ id: 'a', content: '' }, { id: 'a' }, { content: 'x' }, { id: 1, content: 'x' }])
    assert.equal(decodeReasoningContentRow(row), null)
})

const row = (id: string, at: number, content?: string): ReasoningMessage => ({
  id, conversationId: 'c', runId: 'run', runSequence: at, createdAt: `2026-01-01T00:00:0${at}Z`,
  ...(content === undefined ? { contentBytes: 10 } : { content }),
})

test('merging rows read without text never drops known text and keeps known rows', () => {
  const known = row('a', 1, 'snapshot text')
  const merged = mergeReasoningMessages([known, row('b', 2)], [row('a', 1), row('c', 3, 'new text'), row('b', 2, 'b text')])
  assert.equal(merged[0], known)
  assert.deepEqual(merged.map((item) => [item.id, item.content]), [['a', 'snapshot text'], ['b', 'b text'], ['c', 'new text']])
  const reordered = mergeReasoningMessages([row('c', 3)], [row('a', 1)])
  assert.deepEqual(reordered.map((item) => item.id), ['a', 'c'])
})

test('a rewind flag reaches a row whose text is already known', () => {
  const known = row('a', 1, 'snapshot text')
  const [rewound] = mergeReasoningMessages([known], [{ ...row('a', 1), rewound: true }])
  assert.deepEqual(rewound, { ...known, rewound: true })
  assert.equal(mergeReasoningMessages([known], [row('a', 1)])[0], known)
})
