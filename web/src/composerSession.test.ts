import assert from 'node:assert/strict'
import test from 'node:test'
import {
  AMBIGUOUS_EDIT_ERROR,
  AMBIGUOUS_DISPATCH_ERROR,
  COMPOSER_SESSION_KEY,
  createTurnRequest,
  decodeComposerSession,
  encodeComposerSession,
  normalizeComposerSession,
  recoverComposerSession,
  recoverQueueEdit,
} from './composerSession.ts'

test('turn requests reuse the stable queued-turn identity', () => {
  assert.deepEqual(
    createTurnRequest({ id: 'queued-turn-stable', content: 'retry me exactly' }),
    { content: 'retry me exactly', requestId: 'queued-turn-stable' },
  )
})

test('attachment-only turns retain their ordered IDs across reload and dispatch', () => {
  const encoded = encodeComposerSession({
    drafts: {}, conversations: { c: { agentId: 'a', title: 'Files' } },
    queues: { c: [{ id: 'turn', content: '', attachmentIds: ['file-one', 'file-two'], phase: 'pending' }] },
  })
  const turn = decodeComposerSession(encoded).queues.c[0]
  assert.deepEqual(turn.attachmentIds, ['file-one', 'file-two'])
  assert.deepEqual(createTurnRequest(turn), {
    content: '', requestId: 'turn', attachmentIds: ['file-one', 'file-two'],
  })
})

const state = {
  drafts: { c1: 'draft' },
  conversations: { c1: { agentId: 'a1', title: 'One' } },
  queues: { c1: [
    { id: 'one', content: 'first', phase: 'pending' as const },
    { id: 'two', content: 'second', phase: 'waiting-for-terminal' as const, retryAfterRunId: 'run-1' },
    { id: 'three', content: 'third', phase: 'failed' as const, error: 'failed before reload' },
    { id: 'four', content: 'after wake', phase: 'waiting-for-terminal' as const,
      retryAfterRunId: null, waitForInternalWake: true },
  ] },
}

test('composer session round-trips drafts, FIFO identity, phases, and retry target', () => {
  assert.deepEqual(decodeComposerSession(encodeComposerSession(state)), state)
})

test('a queued message survives a reload whatever the length of its failure reason', () => {
  const turn = { id: 'turn', content: 'Keep this message', phase: 'failed' as const, error: 'x'.repeat(5_000) }
  const saved = encodeComposerSession({ drafts: {}, queues: { chat: [turn] }, conversations: {} })
  assert.deepEqual(decodeComposerSession(saved).queues.chat, [{ ...turn, error: 'x'.repeat(1_000) }])
})

test('queued question answers retain their question identity across reload', () => {
  const state = {
    drafts: {},
    conversations: { c1: { agentId: 'a1', title: 'Questions' } },
    queues: { c1: [{
      id: 'answer-one', content: 'Production', answerToQuestionId: 'question-one',
      phase: 'pending' as const,
    }] },
  }
  assert.deepEqual(decodeComposerSession(encodeComposerSession(state)), state)

  const invalid = decodeComposerSession(JSON.stringify({
    version: 2, drafts: {}, conversations: {}, queues: {
      c1: [{ id: 'answer-one', content: 'Production', answerToQuestionId: '', phase: 'pending' }],
    },
  }))
  assert.deepEqual(invalid, { drafts: {}, queues: {}, conversations: {} })
})

test('corrupt and unsupported records fail closed', () => {
  assert.deepEqual(decodeComposerSession('{'), { drafts: {}, queues: {}, conversations: {} })
  assert.deepEqual(decodeComposerSession('{"version":3,"drafts":{"c":"lost"}}'), { drafts: {}, queues: {}, conversations: {} })
  assert.deepEqual(decodeComposerSession(JSON.stringify({
    version: 2,
    drafts: { '\ud800': 'invalid conversation key' },
    queues: { valid: [{ id: '\ud800', content: 'invalid queue item key', phase: 'pending' }] },
    conversations: {},
  })), { drafts: {}, queues: {}, conversations: {} })
})

test('prototype-named persisted IDs remain own data without losing valid sibling work', () => {
  const decoded = decodeComposerSession(`{
    "version":2,"drafts":{"keep":"retained draft"},
    "queues":{
      "constructor":[{"id":"one","content":"first","phase":"pending"}],
      "__proto__":[{"id":"two","content":"second","phase":"pending"}]
    },
    "conversations":{"__proto__":{"agentId":"agent","title":"Recovered"}}
  }`)
  assert.equal(decoded.drafts.keep, 'retained draft')
  assert.equal(Object.getPrototypeOf(decoded.queues), Object.prototype)
  assert.equal(Object.hasOwn(decoded.queues, '__proto__'), true)
  assert.equal(decoded.queues.constructor[0]?.id, 'one')
  assert.equal(decoded.queues.__proto__[0]?.id, 'two')
  assert.equal(Object.hasOwn(decoded.conversations, 'constructor'), false)
  assert.equal(Object.getPrototypeOf(decoded.conversations), Object.prototype)
  assert.equal(Object.hasOwn(decoded.conversations, '__proto__'), true)
  assert.equal(decoded.conversations.__proto__.title, 'Recovered')
  assert.deepEqual(decodeComposerSession(encodeComposerSession(decoded)), decoded)
})

test('invalid entries and phases are ignored without discarding valid siblings', () => {
  const oversized = 'x'.repeat(20_001)
  const decoded = decodeComposerSession(JSON.stringify({ version: 1,
    drafts: { ok: 'draft', tooLong: oversized, wrong: 7 },
    queues: { ok: [
      { id: 'bad-phase', content: 'x', phase: 'unknown' },
      { id: 'blank', content: '  ', phase: 'pending' },
      { id: 'long', content: oversized, phase: 'pending' },
      { id: 'valid', content: 'keep', phase: 'pending' },
    ] },
  }))
  assert.deepEqual(decoded, { drafts: { ok: 'draft' }, queues: { ok: [{ id: 'valid', content: 'keep', phase: 'pending' }] }, conversations: {} })
})

test('ambiguous dispatching head becomes explicit failure and preserves FIFO', () => {
  const decoded = decodeComposerSession(JSON.stringify({ version: 1, drafts: {}, queues: { c1: [
    {
      id: 'stable-one', content: 'possibly sent', phase: 'dispatching',
      steerRunId: 'run-steer',
    },
    { id: 'stable-two', content: 'next', phase: 'pending' },
  ] } }))
  assert.deepEqual(decoded.queues.c1.map(({ id, content, phase }) => ({ id, content, phase })), [
    { id: 'stable-one', content: 'possibly sent', phase: 'failed' },
    { id: 'stable-two', content: 'next', phase: 'pending' },
  ])
  assert.equal(decoded.queues.c1[0].error, AMBIGUOUS_DISPATCH_ERROR)
  assert.equal(decoded.queues.c1[0].steerRunId, 'run-steer')
})

test('a reload preserves an unfinished queue edit without making it dispatchable', () => {
  const state = decodeComposerSession(JSON.stringify({
    version: 2,
    drafts: { conversation: 'unsaved edit text' },
    queues: {
      conversation: [
        { id: 'first', content: 'original', phase: 'editing' },
        { id: 'second', content: 'later', phase: 'pending' },
      ],
    },
    conversations: {},
  }))
  assert.equal(state.queues.conversation[0]?.phase, 'editing')
  assert.deepEqual(state.queues.conversation.map((turn) => turn.id), ['first', 'second'])
  assert.equal(state.drafts.conversation, 'unsaved edit text')
})

test('reload fails a second impossible simultaneous edit closed', () => {
  const state = decodeComposerSession(JSON.stringify({
    version: 2,
    drafts: {},
    queues: {
      first: [{ id: 'one', content: 'one', phase: 'editing' }],
      second: [{ id: 'two', content: 'two', phase: 'editing' }],
    },
    conversations: {},
  }))
  assert.equal(state.queues.first[0]?.phase, 'editing')
  assert.equal(state.queues.second[0]?.phase, 'failed')
  assert.equal(state.queues.second[0]?.error, AMBIGUOUS_EDIT_ERROR)
})

test('the stable deployed key reads and upgrades v1 drafts and FIFO queues', () => {
  const v1 = JSON.stringify({ version: 1, drafts: { c1: 'draft' }, queues: { c1: [
    { id: 'one', content: 'first', phase: 'pending' },
    { id: 'two', content: 'second', phase: 'waiting-for-terminal', retryAfterRunId: 'run-1' },
  ] } })
  const calls: string[] = []
  const storage = {
    getItem(key: string) { calls.push(`get:${key}`); return key === COMPOSER_SESSION_KEY ? v1 : null },
    setItem(key: string, value: string) { calls.push(`set:${key}:${value}`) },
    removeItem(key: string) { calls.push(`remove:${key}`) },
  }
  const decoded = recoverComposerSession(storage)
  assert.deepEqual(decoded, {
    drafts: { c1: 'draft' },
    queues: { c1: [
      { id: 'one', content: 'first', phase: 'pending' },
      { id: 'two', content: 'second', phase: 'waiting-for-terminal', retryAfterRunId: 'run-1' },
    ] },
    conversations: {},
  })
  assert.deepEqual(calls, [`get:${COMPOSER_SESSION_KEY}`])
  assert.equal(JSON.parse(encodeComposerSession(decoded)).version, 2)
})

test('v2 metadata validation preserves valid siblings', () => {
  const decoded = decodeComposerSession(JSON.stringify({ version: 2, drafts: { good: 'draft' }, queues: {}, conversations: {
    good: { agentId: 'agent', title: 'Current title' }, bad: { agentId: '', title: 'Bad' }, corrupt: 7,
  } }))
  assert.deepEqual(decoded.conversations, { good: { agentId: 'agent', title: 'Current title' } })
})

test('decode prunes stale metadata that has neither a nonblank draft nor a queue', () => {
  const decoded = decodeComposerSession(JSON.stringify({
    version: 2,
    drafts: { blank: '  ' },
    queues: {},
    conversations: { blank: { agentId: 'agent', title: 'Blank' }, stale: { agentId: 'agent', title: 'Stale' } },
  }))
  assert.deepEqual(decoded.conversations, {})
})

test('metadata normalization deterministically retains only conversations with genuine unsent work', () => {
  const normalized = normalizeComposerSession({
    drafts: { blank: '  ', draft: 'keep', queued: '' },
    queues: { blank: [], queued: [{ id: 'q', content: 'queued', phase: 'pending' }] },
    conversations: {
      blank: { agentId: 'old', title: 'Blank' },
      draft: { agentId: 'old', title: 'Old draft title' },
      queued: { agentId: 'old', title: 'Old queued title' },
      loadedOnly: { agentId: 'old', title: 'Loaded only' },
    },
  }, [
    { id: 'draft', agentId: 'current', title: 'Current draft title' },
    { id: 'loadedOnly', agentId: 'current', title: 'Must not persist' },
  ])

  assert.deepEqual(normalized.conversations, {
    draft: { agentId: 'current', title: 'Current draft title' },
    queued: { agentId: 'old', title: 'Old queued title' },
  })
  assert.deepEqual(JSON.parse(encodeComposerSession(normalized)).conversations, normalized.conversations)
})

test('question answer identity survives recovery and dispatch', () => {
  const encoded = encodeComposerSession({
    drafts: {}, conversations: { c: { agentId: 'a', title: 'Question' } },
    queues: { c: [{ id: 'answer', content: 'Yes', answerToQuestionId: 'question', phase: 'pending' }] },
  })
  assert.deepEqual(createTurnRequest(decodeComposerSession(encoded).queues.c[0]), {
    content: 'Yes', requestId: 'answer', answerToQuestionId: 'question',
  })
})

test('occurrence follow-up preserves its explicit run selection across recovery and dispatch', () => {
  const encoded = encodeComposerSession({
    drafts: {}, conversations: { c: { agentId: 'a', title: 'Schedule' } },
    queues: { c: [{ id: 'follow-up', content: 'Continue', resumeRunId: 'occurrence-run', phase: 'pending' }] },
  })
  assert.deepEqual(createTurnRequest(decodeComposerSession(encoded).queues.c[0]), {
    content: 'Continue', requestId: 'follow-up', resumeRunId: 'occurrence-run',
  })
})

test('a turn whose send a reload interrupted is sent again: its id is the request ID, so nothing is admitted twice', () => {
  const decoded = decodeComposerSession(JSON.stringify({ version: 2, drafts: {}, queues: { c1: [
    { id: 'stable-one', content: 'possibly sent', phase: 'dispatching', attachmentIds: ['file-1'], retryAfterRunId: 'run-1' },
    { id: 'stable-two', content: 'next', phase: 'pending' },
  ] } }))
  assert.deepEqual(decoded.queues.c1, [
    { id: 'stable-one', content: 'possibly sent', attachmentIds: ['file-1'], phase: 'pending' },
    { id: 'stable-two', content: 'next', phase: 'pending' },
  ])
})

test('a server edit survives reload separately from dispatchable work', () => {
  const serverEdit = { conversationId: 'chat', original: { id: 'request', content: 'original', phase: 'pending' as const,
    serverEntryId: 'entry', queueVersion: 'a'.repeat(64), attachmentIds: ['file'] } }
  const saved = encodeComposerSession({ drafts: { chat: 'my edit' }, conversations: {}, queues: {}, serverEdit })
  const decoded = decodeComposerSession(saved)
  assert.deepEqual(recoverQueueEdit(decoded), serverEdit)
  assert.equal(decoded.drafts.chat, 'my edit')
  assert.deepEqual(decoded.queues, {})
  assert.equal(recoverQueueEdit(decodeComposerSession(saved.replace('a'.repeat(64), 'bad'))), null)
})

test('a server-origin steering attempt retains its exact condition and request ID across reload', () => {
  const turn = { id: 'same', content: 'steer', phase: 'dispatching' as const, steerRunId: 'run', queueVersion: 'b'.repeat(64) }
  const saved = encodeComposerSession({ drafts: {}, conversations: {}, queues: { chat: [turn] } })
  assert.deepEqual(decodeComposerSession(saved).queues.chat, [{ ...turn, phase: 'failed', error: AMBIGUOUS_DISPATCH_ERROR }])
  assert.deepEqual(decodeComposerSession(saved.replace('b'.repeat(64), 'bad')).queues, {})
})
