import assert from 'node:assert/strict'
import test from 'node:test'
import type { Message } from './appTypes.ts'
import { renderedMessageEqual } from './transcriptMessageEquality.ts'

const attachment = { id: 'a1', fileName: 'notes.txt', mediaType: 'text/plain', kind: 'file' as const, previewable: false,
  byteLength: 5, sha256: 'a'.repeat(64), workspacePath: '/workspace/notes.txt', createdAt: '2026-10-01T00:00:00Z' }
const message: Message = { id: 'm1', conversationId: 'c1', runId: 'r1', runSequence: 0, role: 'assistant',
  content: '**done**', createdAt: '2026-10-01T00:00:01Z', attachments: [attachment], completionTokens: 12 }
const copy = (): Message => JSON.parse(JSON.stringify(message)) as Message

test('a re-decoded identical message is equal, so its markdown is not re-parsed', () => {
  assert.equal(renderedMessageEqual(message, copy()), true)
  // Not displayed by the row itself (usage is compared separately).
  assert.equal(renderedMessageEqual(message, { ...copy(), completionTokens: 99, runSequence: 3 }), true)
})

test('every displayed field change re-renders the row', () => {
  for (const change of [{ id: 'm2' }, { role: 'user' as const }, { content: '**changed**' }, { createdAt: '2026-10-01T00:00:02Z' },
    { attachments: [] }, { attachments: undefined }, { attachments: [{ ...attachment, fileName: 'other.txt' }] },
    { attachments: [{ ...attachment, workspacePath: '/workspace/moved.txt' }] }, { attachments: [attachment, attachment] }])
    assert.equal(renderedMessageEqual(message, { ...copy(), ...change }), false, JSON.stringify(change))
})
