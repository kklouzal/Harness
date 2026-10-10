import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import type { ExecJob, ExecJobScheduling } from './appTypes.ts'
import { decodeExecJobScheduling, decodeExecJobsScheduling, execJobReadiness, ExecJobSchedulingDecodeError } from './execJobScheduling.ts'
import { reconcileExecJobs, RuntimeInspector } from './execJobs.ts'
import { createExecJobActions } from './execJobActions.ts'

const stamp = '2026-10-06T01:00:00Z'
const capacity = { finiteRunning: 2, finiteLimit: 2, serviceRunning: 2, serviceLimit: 2,
  serviceOutstanding: 2, queued: 1, queuedLimit: 64, ownerOutstanding: 5, ownerLimit: 16 }
const queued: ExecJob = { id: 'job-a', command: 'python3 -m http.server', status: 'queued',
  createdAt: stamp, startedAt: null, completedAt: null, exitCode: null, error: null,
  stdoutBytes: 0, stderrBytes: 0, stdoutPath: null, stderrPath: null }
const scheduling: ExecJobScheduling = { lane: 'finite', state: 'queued', started: false, serviceReady: null,
  readiness: 'not_started', waitingReason: 'finite_capacity', capacity }

test('legacy job observations remain valid; real optional scheduling is validated', () => {
  assert.equal(decodeExecJobScheduling(queued), queued)
  const observed = { ...queued, scheduling }
  assert.equal(decodeExecJobScheduling(observed), observed)
  assert.deepEqual(decodeExecJobsScheduling([queued, observed]), [queued, observed])
  assert.throws(() => decodeExecJobsScheduling({}), ExecJobSchedulingDecodeError)
})

test('invalid readiness, lifecycle and capacity observations fail instead of inventing health', () => {
  for (const invalid of [{ ...scheduling, serviceReady: true }, { ...scheduling, started: true },
    { ...scheduling, waitingReason: null }, { ...scheduling, state: 'ready' },
    { ...scheduling, capacity: { ...capacity, finiteRunning: -1 } },
    { ...scheduling, capacity: { ...capacity, serviceLimit: 0 } },
    { ...scheduling, capacity: { ...capacity, queued: Number.POSITIVE_INFINITY } }]) {
    assert.throws(() => decodeExecJobScheduling({ ...queued, scheduling: invalid }), ExecJobSchedulingDecodeError)
  }
  const dispatched = { ...queued, status: 'running' as const, startedAt: stamp,
    scheduling: { ...scheduling, state: 'dispatched' as const, started: true, readiness: 'application_check_required' as const, waitingReason: null } }
  assert.doesNotThrow(() => decodeExecJobScheduling(dispatched))
  assert.match(execJobReadiness(dispatched), /verify the application endpoint separately/)
})

test('older admitted counts can exceed lowered limits without being silently clamped', () => {
  const observed = { ...queued, scheduling: { ...scheduling, capacity: { ...capacity, finiteRunning: 4, ownerOutstanding: 20 } } }
  assert.equal(decodeExecJobScheduling(observed).scheduling?.capacity.finiteRunning, 4)
})

test('runtime inspector shows real lane limits and says queued is not readiness', () => {
  const observed = { ...queued, scheduling }
  const markup = renderToStaticMarkup(createElement(RuntimeInspector, {
    open: true, conversationId: 'conversation-a', jobs: [observed], interactiveSessions: [],
    selectedJobId: observed.id, detail: null, detailLoading: false, error: null, cancellingJobId: null,
    onToggle() {}, onSelect() {}, onCancel() {},
  }))
  assert.match(markup, /Queued; not started/)
  assert.match(markup, /2 \/ 2 running/)
  assert.match(markup, /1 \/ 64 waiting/)
  assert.match(markup, /finite capacity/)
})

test('acknowledged cancellation retains its valid receipt before malformed scheduling; POST is never replayed', async () => {
  let writes = 0
  let error: string | null = null
  let jobs = [queued]
  const deferred: Array<(current: ExecJob[]) => ExecJob[]> = []
  const { cancelExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null,
    setExecJobNotice() {}, setCancellingExecJobId() {}, setExecJobError(value: string | null) { error = value },
    selectedConversationIdRef: { current: 'conversation-a' },
    setExecJobs(update: (current: ExecJob[]) => ExecJob[]) { deferred.push(update) },
    async api<T>(path: string, init?: RequestInit) {
      // Only the cancellation POST: no extra read, settlement or replay.
      assert.equal(init?.method, 'POST')
      assert.match(path, /\/cancel$/)
      writes++
      return { ...queued, status: 'cancelled', completedAt: stamp,
        scheduling: { ...scheduling, capacity: { ...capacity, queued: -1 } } } as T
    },
  })
  await cancelExecJob(queued)
  for (const update of deferred) jobs = update(jobs)
  assert.equal(writes, 1)
  assert.equal(jobs[0].status, 'cancelled')
  assert.equal(jobs[0].scheduling, undefined)
  assert.match(error ?? '', /Cancellation was acknowledged/)
})

test('actual settlement handler keeps its confirmed acknowledgment when canonical refresh fails and never replays the write', async () => {
  let writes = 0, reads = 0
  let error = '', notice = ''
  const { settleExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null,
    setCancellingExecJobId() {}, setExecJobError(value: string | null) { error = value ?? '' },
    setExecJobNotice(value: { text: string } | null) { notice = value?.text ?? '' },
    selectedConversationIdRef: { current: 'conversation-a' },
    setExecJobs() { throw new Error('Failed read must not fabricate a job snapshot') },
    async api<T>(_path: string, init?: RequestInit) {
      if (init?.method === 'POST') { writes++; return { jobId: queued.id, settlementConfirmed: true } as T }
      reads++; throw new Error('Controlled refresh failure')
    },
  })
  await settleExecJob(queued)
  assert.equal(writes, 1)
  assert.equal(reads, 1)
  assert.match(notice, /Process settlement confirmed/)
  assert.match(error, /confirmed.*Controlled refresh failure/)
})

test('a stale terminal observation cannot revoke durable process-settlement proof', () => {
  const terminal: ExecJob = { ...queued, status: 'cancelled', startedAt: stamp, completedAt: stamp,
    scheduling: { ...scheduling, state: 'terminal', started: true, readiness: 'terminal', waitingReason: null,
      leaseHeld: false, settlement: 'confirmed' } }
  const late = { ...terminal, scheduling: { ...terminal.scheduling!, leaseHeld: true, settlement: 'unconfirmed' as const } }
  const result = reconcileExecJobs([terminal], [late])[0]
  assert.equal(result.scheduling?.settlement, 'confirmed')
  assert.equal(result.scheduling?.leaseHeld, false)
})
