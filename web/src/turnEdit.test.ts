import assert from 'node:assert/strict'
import test from 'node:test'
import type { Message } from './appTypes.ts'
import { beginTurnEdit, isEditableTurnMessage, turnEditNotice, turnEditPath, turnEditRequest } from './turnEdit.ts'

const message = (id: string, createdAt: string, extra: Partial<Message> = {}): Message => ({
  id, conversationId: 'conversation-1', runId: `run-${id}`, runSequence: 0, role: 'user', content: `text ${id}`, createdAt, ...extra,
})

test('only a visible turn-opening user message is editable', () => {
  assert.equal(isEditableTurnMessage(message('a', '2026-10-26T10:00:00Z')), true)
  assert.equal(isEditableTurnMessage(message('a', '2026-10-26T10:00:00Z', { role: 'assistant' })), false)
  assert.equal(isEditableTurnMessage(message('a', '2026-10-26T10:00:00Z', { runSequence: 3 })), false)
  assert.equal(isEditableTurnMessage(message('a', '2026-10-26T10:00:00Z', { runId: null, runSequence: null })), false)
  assert.equal(isEditableTurnMessage(message('a', '2026-10-26T10:00:00Z', { rewound: true })), false)
})

test('an edit counts the visible turns it hides and builds its request', () => {
  const first = message('a', '2026-10-26T10:00:00Z', { attachments: [] })
  const transcript = [
    first,
    message('reply-a', '2026-10-26T10:00:05Z', { role: 'assistant', runId: 'run-a', runSequence: 1 }),
    message('b', '2026-10-26T10:01:00Z'),
    message('hidden', '2026-10-26T10:01:30Z', { rewound: true }),
    message('c', '2026-10-26T10:02:00Z'),
  ]
  const edit = beginTurnEdit({ ...first, runId: 'run-a' }, transcript, 'draft before', 'request-1', true)
  assert.equal(edit.hiddenTurns, 3)
  assert.equal(edit.previousDraft, 'draft before')
  assert.equal(edit.coding, true)
  assert.deepEqual(turnEditRequest(edit, 'edited'), { runId: 'run-a', content: 'edited', requestId: 'request-1' })
  assert.equal(turnEditPath('conversation 1'), '/api/conversations/conversation%201/edit-turn')
  const last = beginTurnEdit({ ...transcript[4]!, runId: 'run-c' }, transcript, '', 'request-2', false)
  assert.equal(last.coding, false)
  assert.equal(last.hiddenTurns, 1)
})

test('later turns are counted by instant, not by timestamp text', () => {
  // The server trims fractional zeros: '…:00Z' sorts after '…:00.5Z' as text, and '.1Z' after '.12Z'.
  const edited = message('b', '2026-10-26T10:00:00.1Z')
  const transcript = [message('a', '2026-10-26T10:00:00Z'), edited, message('c', '2026-10-26T10:00:00.12Z'),
    message('d', '2026-10-26T10:00:00.5Z')]
  assert.equal(beginTurnEdit({ ...edited, runId: 'run-b' }, transcript.slice(1), '', 'request-3', false).hiddenTurns, 3)
  assert.equal(beginTurnEdit({ ...edited, runId: 'run-b' }, transcript, '', 'request-3', false).hiddenTurns, 3)
  assert.equal(beginTurnEdit({ ...transcript[0]!, runId: 'run-a' }, transcript, '', 'request-4', false).hiddenTurns, 4)
})

test('the edit notice says what is hidden and whether files are restored', () => {
  const edit = beginTurnEdit({ ...message('a', '2026-10-26T10:00:00Z'), runId: 'run-a' },
    [message('a', '2026-10-26T10:00:00Z'), message('b', '2026-10-26T10:01:00Z')], '', 'request-1', null)
  assert.match(turnEditNotice(edit), /its reply and the 1 later turn \(they stay collapsed/)
  assert.match(turnEditNotice(edit), /In a coding conversation the files are also restored/)
  assert.match(turnEditNotice({ ...edit, coding: true }), /This project's files are restored to how they were before this message\./)
  // A held queue follows the edited turn, and a pending rewind is replaced by it: the banner says both, and neither otherwise.
  assert.doesNotMatch(turnEditNotice(edit), /queued|pending rewind/)
  assert.match(turnEditNotice(edit, { heldMessages: 1 }), /The queued message is sent after it\./)
  assert.match(turnEditNotice(edit, { heldMessages: 3, replacesRewind: 4 }), /The 3 queued messages are sent after it\. This replaces the pending rewind to checkpoint #4\./)
  assert.doesNotMatch(turnEditNotice(edit, { heldMessages: 0, replacesRewind: null }), /queued|pending rewind/)
  assert.doesNotMatch(turnEditNotice({ ...edit, coding: false }), /files/)
  assert.match(turnEditNotice({ ...edit, hiddenTurns: 1, coding: false, attachments: 2 }),
    /^Sending hides this message and the reply to it .*Its 2 attached files are not sent again\.$/)
})

test('sent edits migrate from a separate account slot and stay bound to an empty draft', async () => {
  const { decodeTurnEdit, TURN_EDIT_KEY } = await import('./turnEdit.ts')
  const { COMPOSER_SESSION_KEY, recoverComposerSession, encodeComposerSession } = await import('./composerSession.ts')
  const edit = beginTurnEdit(message('a', '2026-10-26T10:00:00Z') as Message & { runId: string }, [], 'draft before', 'request-1', null)
  const values = new Map<string, string>()
  const storage = { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) },
    removeItem: (key: string) => { values.delete(key) } }
  assert.equal(recoverComposerSession(storage).sentEdit, undefined)
  values.set(COMPOSER_SESSION_KEY, JSON.stringify({ version: 2, drafts: {}, queues: {}, conversations: {} }))
  values.set(TURN_EDIT_KEY, JSON.stringify(edit))
  assert.deepEqual(recoverComposerSession(storage).sentEdit, edit)
  const previousSkills = [{ id: '10000000-0000-4000-8000-000000000001', title: 'Remember', origin: 'user' as const }]
  const saved = { ...edit, previousSkills }
  values.set(COMPOSER_SESSION_KEY, encodeComposerSession({ drafts: {}, queues: {}, conversations: {}, sentEdit: saved }))
  assert.deepEqual(recoverComposerSession(storage).sentEdit, saved)
  values.set(COMPOSER_SESSION_KEY, encodeComposerSession({ drafts: {}, queues: {}, conversations: {} }))
  assert.equal(recoverComposerSession(storage).sentEdit, undefined, 'a stale legacy record cannot revive a removed edit')
  for (const damaged of ['', null, [], { conversationId: 'c' }, { ...edit, hiddenTurns: 0 }, { ...edit, previousSkills: [{}] },
    { ...edit, previousDraft: 'x'.repeat(20_001) }, { ...edit, createdAt: 'yesterday' },
    { ...edit, coding: 'yes' }]) assert.equal(decodeTurnEdit(damaged), null)
  for (const malformed of ['{', 'null', '[]', '{"conversationId":"c"}']) {
    values.set(COMPOSER_SESSION_KEY, JSON.stringify({ version: 2, drafts: { ordinary: 'retained' } }))
    values.set(TURN_EDIT_KEY, malformed)
    const recovered = recoverComposerSession(storage)
    assert.equal(recovered.sentEdit, undefined)
    assert.equal(recovered.drafts.ordinary, 'retained')
  }
  assert.throws(() => recoverComposerSession({ ...storage, getItem() { throw new Error('blocked') } }), /blocked/)
})
