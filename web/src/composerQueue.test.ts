import assert from 'node:assert/strict'
import test from 'node:test'
import {
  appendQueuedTurn,
  composerActionLabel,
  dispatchableHead,
  hasActiveRun,
  removeDispatchedHead,
  removeFailedHead,
  removeLocalQueuedTurn,
  queuedTurnPreview,
  shouldWaitForTerminalAfterConflict,
  updateQueuedTurn,
  type QueuedTurn,
} from './composerQueue.ts'

const queued = (id: string, phase: QueuedTurn['phase'] = 'pending'): QueuedTurn => ({
  id,
  content: `message ${id}`,
  phase,
})

const terminalRun = { id: 'run-finished', status: 'succeeded' as const }

test('queued turns append and dispatch strictly FIFO', () => {
  const queue = appendQueuedTurn(appendQueuedTurn([], queued('first')), queued('second'))
  assert.equal(dispatchableHead(queue, {
    activeRun: false,
    startingRun: false,
    latestRun: terminalRun,
  })?.id, 'first')
  assert.deepEqual(removeDispatchedHead(queue, 'second'), queue)
  assert.deepEqual(removeDispatchedHead(queue, 'first').map((turn) => turn.id), ['second'])
})

test('active or starting run prevents premature dispatch', () => {
  const queue = [queued('first')]
  assert.equal(dispatchableHead(queue, {
    activeRun: true,
    startingRun: false,
    latestRun: { id: 'run-active', status: 'running' },
  }), null)
  assert.equal(dispatchableHead(queue, {
    activeRun: false,
    startingRun: true,
    latestRun: terminalRun,
  }), null)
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
    startingRun: false,
    latestRun: { id: 'run-raced', status: 'running' },
  }), null)
  for (const status of ['succeeded', 'failed', 'cancelled'] as const) {
    assert.equal(dispatchableHead(waiting, {
      activeRun: false,
      startingRun: false,
      latestRun: { id: 'run-raced', status },
    })?.id, 'first')
  }
})

test('waiting head does not dispatch without the recorded raced run in a safe terminal state', () => {
  const waiting = [{
    ...queued('first', 'waiting-for-terminal'),
    retryAfterRunId: 'run-raced',
  }]
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    startingRun: false,
    latestRun: null,
  }), null)
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    startingRun: false,
    latestRun: { id: 'run-raced', status: 'queued' },
  }), null)
  assert.equal(dispatchableHead(waiting, {
    activeRun: false,
    startingRun: false,
    latestRun: { id: 'run-unrelated', status: 'failed' },
  }), null)
  assert.equal(dispatchableHead([{ ...waiting[0], retryAfterRunId: null }], {
    activeRun: false,
    startingRun: false,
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
    startingRun: false,
    latestRun: terminalRun,
  }), null)
  const recovered = updateQueuedTurn(queue, 'first', (turn) => ({ ...turn, phase: 'pending' }))
  assert.equal(dispatchableHead(recovered, {
    activeRun: false,
    startingRun: false,
    latestRun: terminalRun,
  })?.id, 'first')
})

test('discard removes only the matching failed head and preserves later FIFO order', () => {
  const queue = [queued('failed-head', 'failed'), queued('second'), queued('third')]
  const discarded = removeFailedHead(queue, 'failed-head')
  assert.deepEqual(discarded.map((turn) => turn.id), ['second', 'third'])
  assert.equal(dispatchableHead(discarded, {
    activeRun: false,
    startingRun: false,
    latestRun: terminalRun,
  })?.id, 'second')
  assert.equal(dispatchableHead(discarded, {
    activeRun: true,
    startingRun: false,
    latestRun: { id: 'run-active', status: 'running' },
  }), null)
})

test('discard leaves the queue unchanged for a wrong id, non-head, or non-failed head', () => {
  const failedHead = [queued('first', 'failed'), queued('second', 'failed')]
  assert.strictEqual(removeFailedHead(failedHead, 'missing'), failedHead)
  assert.strictEqual(removeFailedHead(failedHead, 'second'), failedHead)

  const pendingHead = [queued('first'), queued('second', 'failed')]
  assert.strictEqual(removeFailedHead(pendingHead, 'first'), pendingHead)
})

test('local discard removes waiting head and exposes the next turn for FIFO dispatch', () => {
  const queue = [queued('first'), queued('second'), queued('third')]
  const remaining = removeLocalQueuedTurn(queue, 'first')
  assert.deepEqual(remaining.map((turn) => turn.id), ['second', 'third'])
  assert.equal(dispatchableHead(remaining, {
    activeRun: false,
    startingRun: false,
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
  const retried = updateQueuedTurn(queue, 'first', (turn) => ({ ...turn, phase: 'pending', error: undefined }))
  assert.equal(dispatchableHead(retried, {
    activeRun: false,
    startingRun: false,
    latestRun: terminalRun,
  })?.id, 'first')
  assert.deepEqual(removeLocalQueuedTurn(queue, 'first').map((turn) => turn.id), ['second'])
})

test('queue preview normalizes whitespace and bounds rendered content', () => {
  assert.equal(queuedTurnPreview('  first\n\nsecond  '), 'first second')
  assert.equal(queuedTurnPreview('abcdefgh', 5), 'abcd…')
})

test('composer action is stable Send or Queue based on dispatch state', () => {
  assert.equal(composerActionLabel(false, false, 0), 'Send')
  assert.equal(composerActionLabel(true, false, 0), 'Queue')
  assert.equal(composerActionLabel(false, true, 0), 'Queue')
  assert.equal(composerActionLabel(false, false, 2), 'Queue')
})
