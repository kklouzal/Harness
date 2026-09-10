import assert from 'node:assert/strict'
import test from 'node:test'
import type { ExecJob, ExecJobStatus } from './appTypes.ts'
import { reconcileExecJobs } from './execJobState.ts'

const job = (status: ExecJobStatus, id = 'job', createdAt = '2026-09-09T10:00:00Z'): ExecJob => ({
  id, status, createdAt, command: 'test', startedAt: null, completedAt: null,
  exitCode: null, error: null, stdoutBytes: 0, stderrBytes: 0, stdoutPath: null, stderrPath: null,
})
for (const status of ['succeeded', 'failed', 'timed_out', 'cancelled', 'execution_failed', 'interrupted'] as const)
  test(`stale running/queued snapshots do not resurrect ${status} jobs`, () => {
    const terminal = job(status)
    assert.equal(reconcileExecJobs([terminal], [job('running'), job('queued')])[0], terminal)
  })
test('running cannot regress to queued while same-phase metadata can refresh', () => {
  const running = job('running')
  assert.equal(reconcileExecJobs([running], [job('queued')])[0], running)
  const refreshed = { ...running, stdoutBytes: 42 }
  assert.equal(reconcileExecJobs([running], [refreshed])[0], refreshed)
})
test('jobs are ordered newest first at full timestamp precision', () => {
  const older = job('queued', 'z', '2026-09-09T10:00:00Z')
  const newer = job('queued', 'a', '2026-09-09T10:00:00.01Z')
  assert.deepEqual(reconcileExecJobs([older], [newer]).map((x) => x.id), ['a', 'z'])
})
