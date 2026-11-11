import assert from 'node:assert/strict'
import test from 'node:test'
import { conciseTerminalRunStatus, reconcileRuns } from './runStatus.ts'

test('delayed REST responses never regress newer live run lifecycle observations', () => {
  const base = { id: 'run', createdAt: '2026-09-05T00:00:00Z' }
  for (const status of ['running', 'succeeded', 'failed', 'cancelled'] as const) {
    const current = { ...base, status }
    assert.deepEqual(reconcileRuns([current], [{ ...base, status: 'queued' }]), [current])
    if (status !== 'running') {
      assert.deepEqual(reconcileRuns([current], [{ ...base, status: 'running' }]), [current])
    }
  }
})

test('run reconciliation advances state and retains stable chronological ordering', () => {
  const old = { id: 'old', createdAt: '2026-09-04T00:00:00Z', status: 'running' as const }
  const next = { id: 'next', createdAt: '2026-09-05T00:00:00Z', status: 'queued' as const }
  const completed = { ...old, status: 'succeeded' as const, totalTokens: 42 }
  assert.deepEqual(reconcileRuns([next, old], [completed]), [completed, next])
  assert.deepEqual(reconcileRuns([completed], [{ ...completed, totalTokens: 43 }]),
    [{ ...completed, totalTokens: 43 }])
})

test('concise run status preserves failures and cancellations without verbose timestamps or usage', () => {
  assert.equal(conciseTerminalRunStatus('failed', 'Provider disconnected.'), 'Run failed: Provider disconnected.')
  assert.equal(conciseTerminalRunStatus('failed', null), 'Run failed.')
  assert.equal(conciseTerminalRunStatus('cancelled', null), 'Run cancelled.')
  // A run stopped by something other than the person says what stopped it.
  assert.equal(conciseTerminalRunStatus('cancelled', 'Stopped because the learned skill "Validate a zebra archive" this run was using was deleted from the Skill Library. Send a message to continue without it.'),
    'Run cancelled: Stopped because the learned skill "Validate a zebra archive" this run was using was deleted from the Skill Library. Send a message to continue without it.')
  assert.equal(conciseTerminalRunStatus('succeeded', null), null)
  assert.equal(conciseTerminalRunStatus('running', null), null)
})

test('the status line above the transcript carries one line of a failure; the transcript card has the rest', () => {
  assert.equal(conciseTerminalRunStatus('failed', 'HTTP 500\n  at stack line 1\n  at stack line 2'),
    'Run failed: HTTP 500 (the transcript has the full error)')
  const long = 'x'.repeat(300)
  assert.equal(conciseTerminalRunStatus('failed', long), `Run failed: ${'x'.repeat(199)}… (the transcript has the full error)`)
  assert.equal(conciseTerminalRunStatus('failed', '  Provider disconnected.  '), 'Run failed: Provider disconnected.')
})
