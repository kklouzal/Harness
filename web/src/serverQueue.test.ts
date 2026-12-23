import assert from 'node:assert/strict'
import test from 'node:test'
import type { QueuedTurn } from './composerQueue.ts'
import { decodeQueueDeletion, decodeQueueResponse, decodeServerQueuedTurn, isConversationState } from './appState.ts'
import { applyQueueEdit, serverQueuePath, composeQueueList, idleContextActionBlocked, queueHoldExplanation, queueableTurn, sameServerQueue, serverQueuedAttachmentCount, withServerEntry, type ServerQueuedTurn } from './serverQueue.ts'

const file = (id: string) => ({ id, fileName: `${id}.txt`, kind: 'file', mediaType: 'text/plain', previewable: false, byteLength: 5,
  sha256: 'a'.repeat(64), workspacePath: `inbox/${id}/${id}.txt`, createdAt: '2026-11-11T10:00:00.000Z' })
const entry = (id: string, requestId: string, second: number, attachments: ReturnType<typeof file>[] = []): ServerQueuedTurn =>
  ({ id, requestId, queueVersion: 'a'.repeat(64), runId: 'run-1', content: `message ${id}`, attachments: attachments as ServerQueuedTurn['attachments'],
    createdAt: `2026-11-11T10:00:${String(second).padStart(2, '0')}.000Z` })
const local = (id: string, phase: QueuedTurn['phase'] = 'pending'): QueuedTurn => ({ id, content: `local ${id}`, phase })

test('the list shows the server\'s entries first, in their order, then this tab\'s own', () => {
  const server = [entry('entry-1', 'request-1', 1, [file('file-1')]), entry('entry-2', 'request-2', 2)]
  const own = [local('upload-waiting', 'failed'), local('answer')]
  const list = composeQueueList(server, own, 'entry-2', new Map([['entry-1', 'Deleting']]))
  assert.deepEqual(list, [
    { id: 'request-1', serverEntryId: 'entry-1', queueVersion: 'a'.repeat(64), content: 'message entry-1', attachmentIds: ['file-1'], phase: 'pending', busyLabel: 'Deleting' },
    { id: 'request-2', serverEntryId: 'entry-2', queueVersion: 'a'.repeat(64), content: 'message entry-2', phase: 'editing' },
    ...own,
  ])
  // With nothing on the server the tab's queue is the list itself (no new array, so nothing re-renders).
  assert.equal(composeQueueList([], own, null, new Map()), own)
})

test('a steering attempt\'s local copy stands in for its server entry, at the entry\'s place', () => {
  const server = [entry('entry-1', 'request-1', 1), entry('entry-2', 'request-2', 2)]
  const copy: QueuedTurn = { id: 'request-1', content: 'message entry-1', phase: 'failed', steerRunId: 'run-1', error: 'Could not steer.' }
  const list = composeQueueList(server, [copy, local('later')], null, new Map())
  assert.deepEqual(list.map((turn) => [turn.id, turn.serverEntryId ?? null, turn.phase]),
    [['request-1', null, 'failed'], ['request-2', 'entry-2', 'pending'], ['later', null, 'pending']])
})

test('an accepted or changed entry is merged in sending order until the next live state', () => {
  const first = entry('entry-1', 'request-1', 1), third = entry('entry-3', 'request-3', 3)
  assert.deepEqual(withServerEntry([first, third], entry('entry-2', 'request-2', 2)).map((item) => item.id), ['entry-1', 'entry-2', 'entry-3'])
  const edited = { ...first, content: 'edited' }
  assert.deepEqual(withServerEntry([first, third], edited), [edited, third])
  // Server times drop trailing zeros, so "…00.5Z" is before "…00.51Z" although its text sorts after it.
  const half = { ...first, createdAt: '2026-10-24T00:00:00.5Z' }, later = { ...third, createdAt: '2026-10-24T00:00:00.51Z' }
  assert.deepEqual(withServerEntry([later], half), [half, later])
  // An unchanged queue is recognised (the live state is re-sent for unrelated changes); any visible difference is not.
  assert.equal(sameServerQueue([first, third], [{ ...first }, { ...third, createdAt: third.createdAt }]), true)
  assert.equal(sameServerQueue([first, third], [first]), false)
  assert.equal(sameServerQueue([first], [edited]), false)
  assert.equal(sameServerQueue([first], [{ ...first, runId: 'run-2' }]), false)
  assert.equal(sameServerQueue([entry('a', 'ra', 1, [file('f1')])], [entry('a', 'ra', 1, [file('f2')])]), false)
  assert.equal(serverQueuedAttachmentCount([entry('a', 'ra', 1, [file('f1'), file('f2')]), entry('b', 'rb', 2, [file('f3')])]), 3)
})

test('only plain messages are queueable', () => {
  assert.equal(queueableTurn({}), true)
  assert.equal(queueableTurn({ answerToQuestionId: 'question-1' }), false)
  assert.equal(queueableTurn({ resumeRunId: 'run-old' }), false)
})

test('the live state\'s queue and the queue routes\' answers are validated', () => {
  const state = (queuedTurns: unknown) => ({ conversationId: 'conversation-1', agentId: 'agent-1', messages: [], runs: [], reasoningMessages: [],
    toolExecutions: [], execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null, queuedTurns })
  const waiting = entry('entry-1', 'request-1', 1, [file('file-1')])
  assert.equal(isConversationState(state([waiting]), 'conversation-1'), true)
  // Absent when nothing waits; never an empty list, a duplicate, an empty text or more files than a turn takes.
  const { queuedTurns: _none, ...without } = state(null)
  assert.equal(isConversationState(without, 'conversation-1'), true)
  for (const invalid of [[], [waiting, waiting], [{ ...waiting, content: '' }], [{ ...waiting, attachments: Array.from({ length: 7 }, (_, n) => file(`f${n}`)) }],
    [{ ...waiting, runId: undefined }], [{ ...waiting, createdAt: 'yesterday' }]])
    assert.equal(isConversationState(state(invalid), 'conversation-1'), false, JSON.stringify(invalid).slice(0, 80))
  // A held queue names why it is held, and only a queue can be held.
  assert.equal(isConversationState({ ...state([waiting]), queueHold: 'question' }, 'conversation-1'), true)
  assert.equal(isConversationState({ ...state([waiting]), queueHold: 'stopped' }, 'conversation-1'), true)
  assert.equal(isConversationState({ ...state([waiting]), queueHold: 'paused' }, 'conversation-1'), false)
  assert.equal(isConversationState({ ...without, queueHold: 'question' }, 'conversation-1'), false)

  assert.deepEqual(decodeQueueResponse({ disposition: 'queued', entry: waiting }), { disposition: 'queued', entry: waiting })
  assert.deepEqual(decodeQueueResponse({ disposition: 'turn', turn: { message: {}, run: {} } }), { disposition: 'turn', turn: { message: {}, run: {} } })
  assert.throws(() => decodeQueueResponse({ disposition: 'queued' }))
  assert.throws(() => decodeQueueResponse({ disposition: 'steered' }))
  assert.equal(decodeServerQueuedTurn(waiting), waiting)
  assert.throws(() => decodeServerQueuedTurn({ ...waiting, id: '' }))
  assert.deepEqual(decodeQueueDeletion({ attachmentIds: ['file-1'] }, ['file-1']), ['file-1'])
  assert.deepEqual(decodeQueueDeletion({ attachmentIds: [] }, []), [])
  for (const bad of [{}, { attachmentIds: ['other'] }, { attachmentIds: ['file-1', 'file-1'] }])
    assert.throws(() => decodeQueueDeletion(bad, ['file-1']), /could not be verified/)
  for (const version of [undefined, '', 'A'.repeat(64), 'a'.repeat(63), 42, null])
    assert.throws(() => decodeServerQueuedTurn({ ...waiting, queueVersion: version }), /invalid entry/)
  assert.equal(isConversationState(state([waiting, { ...waiting, id: 'other' }]), 'conversation-1'), false)
})

test('a held queue says what it waits for and what sends it', () => {
  assert.match(queueHoldExplanation('question'), /^Queued messages wait for your answer/)
  assert.match(queueHoldExplanation('question'), /Answer or dismiss the question, and they are sent in order/)
  assert.match(queueHoldExplanation('stopped'), /the work before them was stopped/)
  assert.match(queueHoldExplanation('stopped'), /sent in order after the next message you send/)
})

test('Clear context and Compact say why they wait, and a held queue is no reason', () => {
  const idle = { working: false, compacting: false, queued: false }
  assert.equal(idleContextActionBlocked(idle), null)
  assert.match(idleContextActionBlocked({ ...idle, working: true, queued: true })!, /agent is working/)
  assert.match(idleContextActionBlocked({ ...idle, compacting: true })!, /being compacted/)
  assert.match(idleContextActionBlocked({ ...idle, queued: true })!, /wait to be sent/)
  // The hold text names what still works while the queue is held.
  assert.match(queueHoldExplanation('stopped'), /edit and send again counts.*Clear context and Compact leave them queued/)
})

test('conditional changes identify the observed row and a late save cannot undo a later snapshot', () => {
  const original = entry('entry/1', 'request-1', 1)
  const reviewed = composeQueueList([original], [], null, new Map())[0]!
  assert.equal(serverQueuePath('conversation/x', reviewed),
    '/api/conversations/conversation%2Fx/queue/entry%2F1?expectedQueueVersion=' + original.queueVersion)
  assert.throws(() => serverQueuePath('conversation/x', local('request-1')))
  const saved = { ...original, content: 'mine', queueVersion: 'b'.repeat(64) }
  const changed = { ...original, content: 'theirs', queueVersion: 'c'.repeat(64) }
  assert.deepEqual(applyQueueEdit([original], reviewed, saved), [saved])
  assert.deepEqual(applyQueueEdit([{ ...original, runId: 'later' }], reviewed, saved), [{ ...saved, runId: 'later' }])
  assert.deepEqual(applyQueueEdit([changed], reviewed, saved), [changed])
  assert.deepEqual(applyQueueEdit([], reviewed, saved), [])
  assert.equal(sameServerQueue([original], [{ ...original, queueVersion: changed.queueVersion }]), false)
  assert.equal(sameServerQueue([original], [{ ...original, skills: [{ id: 'id', title: 'Title', origin: 'user' }] }]), false)
})
