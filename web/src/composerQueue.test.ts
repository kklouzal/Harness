import assert from 'node:assert/strict'
import test from 'node:test'
import {
  appendQueuedTurn,
  composerActionLabel,
  dispatchableHead,
  hasActiveRun,
  insertAnswer,
  removeDispatchedHead,
  removeLocalQueuedTurn,
  restoreEditingQueuedTurn,
  queuedTurnPreview,
  shouldWaitForTerminalAfterConflict,
  transitionQueuedTurn,
  updateQueuedTurn,
  type QueuedTurn,
} from './composerQueue.ts'

const queued = (id: string, phase: QueuedTurn['phase'] = 'pending'): QueuedTurn => ({
  id,
  content: `message ${id}`,
  phase,
})

const terminalRun = { id: 'run-finished', status: 'succeeded' as const }

test('a waiting turn resumes after its run completes even when another run is newer', () => {
  const waiting: QueuedTurn[] = [{
    ...queued('first', 'waiting-for-terminal'), retryAfterRunId: 'run-awaited',
  }]
  const awaited = { id: 'run-awaited', status: 'succeeded' as const }
  const newer = { id: 'run-from-another-tab', status: 'succeeded' as const }
  assert.equal(dispatchableHead(waiting, {
    activeRun: false, latestRun: newer, runs: [awaited, newer],
  })?.id, 'first')
  assert.equal(dispatchableHead(waiting, {
    activeRun: true, latestRun: { ...newer, status: 'running' },
    runs: [awaited, { ...newer, status: 'running' }],
  }), null)
  // A bounded snapshot that omits the awaited run is not completion evidence.
  assert.equal(dispatchableHead(waiting, {
    activeRun: false, latestRun: newer, runs: [newer],
  }), null)
  // The loaded history window is: it lists every active run, so a run missing from it is older and has ended.
  assert.equal(dispatchableHead(waiting, {
    activeRun: false, latestRun: newer, runs: [newer], olderRunsOmitted: true,
  })?.id, 'first')
  assert.equal(dispatchableHead(waiting, {
    activeRun: true, latestRun: { ...newer, status: 'running' }, runs: [{ ...newer, status: 'running' }], olderRunsOmitted: true,
  }), null)
})

test('queued turns append and dispatch strictly FIFO', () => {
  const queue = appendQueuedTurn(appendQueuedTurn([], queued('first')), queued('second'))
  assert.equal(dispatchableHead(queue, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  })?.id, 'first')
  assert.deepEqual(removeDispatchedHead(queue, 'second'), queue)
  assert.deepEqual(removeDispatchedHead(queue, 'first').map((turn) => turn.id), ['second'])
})

test('during a run a message and an answer go to the server at once; one that continues a chosen context waits for the run to end', () => {
  const observation = {
    activeRun: true,
    runs: [{ id: 'run-active', status: 'running' as const }],
    latestRun: { id: 'run-active', status: 'running' as const },
  }
  assert.equal(dispatchableHead([queued('first'), queued('second')], observation)?.id, 'first')
  assert.equal(dispatchableHead([{ ...queued('answer'), answerToQuestionId: 'question-1' }, queued('second')], observation)?.id, 'answer')
  assert.equal(dispatchableHead([{ ...queued('resume'), resumeRunId: 'run-old' }], observation), null)
  // One the server could not hold (queue_unavailable, a wake with priority) waits for the run it was told to wait for.
  assert.equal(dispatchableHead([{ ...queued('first', 'waiting-for-terminal'), retryAfterRunId: 'run-active' }], observation), null)
  assert.equal(dispatchableHead([queued('failed', 'failed'), queued('second')], observation), null)
})

test('an answer goes before the messages this tab still holds, but not before the one being sent', () => {
  const answer = { ...queued('answer'), answerToQuestionId: 'question-1' }
  assert.deepEqual(insertAnswer([], answer), [answer])
  assert.deepEqual(insertAnswer([queued('failed', 'failed'), queued('next')], answer).map((turn) => turn.id), ['answer', 'failed', 'next'])
  assert.deepEqual(insertAnswer([queued('now', 'dispatching'), queued('next')], answer).map((turn) => turn.id), ['now', 'answer', 'next'])
})

test('an in-place queue edit holds its FIFO position until the edit is saved', () => {
  const editing = { ...queued('first'), phase: 'editing' as const }
  const queue = [editing, queued('second')]
  assert.equal(dispatchableHead(queue, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  }), null)
  const saved = updateQueuedTurn(queue, 'first', (turn) =>
    transitionQueuedTurn({ ...turn, content: 'edited first' }, 'pending'))
  assert.deepEqual(saved.map((turn) => turn.id), ['first', 'second'])
  assert.equal(dispatchableHead(saved, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  })?.content, 'edited first')
})

test('409 race waits while the raced run is active, then dispatches when that run is terminal', () => {
  const waiting = updateQueuedTurn(
    [queued('first'), queued('second')],
    'first',
    (turn) => ({
      ...turn,
      phase: 'waiting-for-terminal',
      retryAfterRunId: 'run-raced',
    }),
  )
  assert.equal(dispatchableHead(waiting, {
    activeRun: true,
    runs: [{ id: 'run-raced', status: 'running' }],
    latestRun: { id: 'run-raced', status: 'running' },
  }), null)
  for (const status of ['succeeded', 'failed', 'cancelled'] as const) {
    assert.equal(dispatchableHead(waiting, {
      activeRun: false,
      runs: [{ id: 'run-raced', status }],
      latestRun: { id: 'run-raced', status },
    })?.id, 'first')
  }
})

test('a hidden internal wake conflict waits for a newer run to finish', () => {
  const waiting: QueuedTurn[] = [{
    ...queued('first', 'waiting-for-terminal'),
    retryAfterRunId: 'run-before-wake',
    waitForInternalWake: true,
  }]
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    runs: [{ id: 'run-before-wake', status: 'succeeded' }],
    latestRun: { id: 'run-before-wake', status: 'succeeded' },
  }), null)
  assert.equal(dispatchableHead(waiting, {
    activeRun: true,
    runs: [{ id: 'hidden-wake', status: 'running' }],
    latestRun: { id: 'hidden-wake', status: 'running' },
  }), null)
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    runs: [{ id: 'hidden-wake', status: 'succeeded' }],
    latestRun: { id: 'hidden-wake', status: 'succeeded' },
  })?.id, 'first')
  assert.equal(dispatchableHead([{
    ...waiting[0], retryAfterRunId: null,
  }], {
    activeRun: false,
    runs: [{ id: 'first-hidden-wake', status: 'failed' }],
    latestRun: { id: 'first-hidden-wake', status: 'failed' },
  })?.id, 'first')
})

test('an internal wake wait survives edit cancellation and clears on a new send', () => {
  const editing: QueuedTurn = {
    ...queued('first', 'editing'),
    retryAfterRunId: null,
    waitForInternalWake: true,
  }
  assert.deepEqual(restoreEditingQueuedTurn(editing), {
    ...queued('first', 'waiting-for-terminal'),
    retryAfterRunId: null,
    waitForInternalWake: true,
  })
  assert.deepEqual(transitionQueuedTurn(editing, 'pending'), queued('first'))
})

test('an editing row can recover the exact state Cancel edit must restore', () => {
  assert.deepEqual(restoreEditingQueuedTurn({
    id: 'pending', content: 'one', phase: 'editing',
  }), { id: 'pending', content: 'one', phase: 'pending' })
  assert.deepEqual(restoreEditingQueuedTurn({
    id: 'waiting', content: 'two', phase: 'editing', retryAfterRunId: 'run-1',
  }), {
    id: 'waiting', content: 'two', phase: 'waiting-for-terminal',
    retryAfterRunId: 'run-1',
  })
  assert.deepEqual(restoreEditingQueuedTurn({
    id: 'failed', content: 'three', phase: 'editing', error: 'retry me',
  }), {
    id: 'failed', content: 'three', phase: 'failed', error: 'retry me',
  })
})

test('waiting head does not dispatch without the recorded raced run in a safe terminal state', () => {
  const waiting = [{
    ...queued('first', 'waiting-for-terminal'),
    retryAfterRunId: 'run-raced',
  }]
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    runs: [],
    latestRun: null,
  }), null)
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    runs: [{ id: 'run-raced', status: 'queued' }],
    latestRun: { id: 'run-raced', status: 'queued' },
  }), null)
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    runs: [{ id: 'run-unrelated', status: 'failed' }],
    latestRun: { id: 'run-unrelated', status: 'failed' },
  }), null)
  assert.equal(dispatchableHead([{ ...waiting[0], retryAfterRunId: null }], {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  }), null)
})

test('409 refresh identifies whether an observed active run must finish', () => {
  const active = { id: 'run-active', status: 'running' as const }
  assert.equal(hasActiveRun([terminalRun, active]), true)
  assert.deepEqual(shouldWaitForTerminalAfterConflict([terminalRun, active], active), {
    wait: true,
    retryAfterRunId: 'run-active',
  })
  assert.deepEqual(shouldWaitForTerminalAfterConflict([terminalRun], terminalRun), {
    wait: false,
    retryAfterRunId: null,
  })
})

test('non-conflict failure blocks overtaking until explicit recovery', () => {
  const queue = [queued('first', 'failed'), queued('second')]
  assert.equal(dispatchableHead(queue, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  }), null)
  const recovered = updateQueuedTurn(queue, 'first', (turn) => ({ ...turn, phase: 'pending' }))
  assert.equal(dispatchableHead(recovered, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  })?.id, 'first')
})

test('local discard removes waiting head and exposes the next turn for FIFO dispatch', () => {
  const queue = [queued('first'), queued('second'), queued('third')]
  const remaining = removeLocalQueuedTurn(queue, 'first')
  assert.deepEqual(remaining.map((turn) => turn.id), ['second', 'third'])
  assert.equal(dispatchableHead(remaining, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  })?.id, 'second')
})

test('local discard removes a non-head waiting turn without perturbing the head', () => {
  const head = queued('first', 'dispatching')
  const queue = [head, queued('second'), queued('third')]
  const remaining = removeLocalQueuedTurn(queue, 'second')
  assert.strictEqual(remaining[0], head)
  assert.deepEqual(remaining.map((turn) => turn.id), ['first', 'third'])
})

test('local discard protects dispatching turns and ignores stale item identities', () => {
  const queue = [queued('first', 'dispatching'), queued('second')]
  assert.strictEqual(removeLocalQueuedTurn(queue, 'first'), queue)
  assert.strictEqual(removeLocalQueuedTurn(queue, 'turn-from-another-conversation'), queue)
})

test('failed head remains retryable and locally discardable without overtaking', () => {
  const queue = [queued('first', 'failed'), queued('second')]
  const retried = updateQueuedTurn(queue, 'first', (turn) => transitionQueuedTurn(turn, 'pending'))
  assert.equal(dispatchableHead(retried, {
    activeRun: false,
    runs: [terminalRun],
    latestRun: terminalRun,
  })?.id, 'first')
  assert.deepEqual(removeLocalQueuedTurn(queue, 'first').map((turn) => turn.id), ['second'])
})

test('queue transitions clear stale failure and conflict metadata', () => {
  const failed: QueuedTurn = {
    ...queued('first', 'failed'),
    retryAfterRunId: 'run-old',
    steerRunId: 'run-steer',
    error: 'old failure',
  }
  assert.deepEqual(transitionQueuedTurn(failed, 'pending'), queued('first'))
  assert.deepEqual(
    transitionQueuedTurn(
      failed, 'failed', undefined, 'still ambiguous', 'run-steer'),
    {
      ...queued('first', 'failed'),
      steerRunId: 'run-steer',
      error: 'still ambiguous',
    },
  )
  assert.deepEqual(
    transitionQueuedTurn(failed, 'waiting-for-terminal', 'run-new'),
    { ...queued('first', 'waiting-for-terminal'), retryAfterRunId: 'run-new' },
  )
})

test('queue preview normalizes whitespace and bounds rendered content', () => {
  assert.equal(queuedTurnPreview('  first\n\nsecond  '), 'first second')
  assert.equal(queuedTurnPreview('abcdefgh', 5), 'abcd…')
})

test('composer action is stable Send or Queue based on dispatch state', () => {
  assert.equal(composerActionLabel(false, 0), 'Send')
  assert.equal(composerActionLabel(true, 0), 'Queue')
  assert.equal(composerActionLabel(false, 2), 'Queue')
})
