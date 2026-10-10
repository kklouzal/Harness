import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import { ApiError } from './appApi.ts'
import { isRecord } from './jsonValues.ts'
import type { ExecJob, ExecJobScheduling } from './appTypes.ts'
import { decodeExecJobScheduling, decodeExecJobsScheduling, execJobReadiness, ExecJobSchedulingDecodeError } from './execJobScheduling.ts'
import { reconcileExecJobs, requestExecJobCancellation, requestExecJobSettlement, RuntimeInspector } from './execJobs.ts'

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
  const source = readFileSync(new URL('./ChatWorkspace.tsx', import.meta.url), 'utf8')
  const start = source.indexOf('  async function cancelExecJob(')
  const end = source.indexOf('\n  return (', start)
  assert.ok(start >= 0 && end > start)
  const identifiers = ['selectedConversationId', 'cancellingExecJobId', 'setCancellingExecJobId', 'setExecJobError',
    'requestExecJobCancellation', 'api', 'selectedConversationIdRef', 'setExecJobs', 'reconcileExecJobs',
    'decodeExecJobScheduling', 'ExecJobSchedulingDecodeError', 'ApiError', 'execJobDetailPath', 'setExecJobNotice', 'requestExecJobSettlement', 'isRecord']
  const js = stripTypeScriptTypes(`function make({${identifiers.join(',')}}) {${source.slice(start, end)}\n return cancelExecJob }`, { mode: 'strip' })
  const make = new Function(js + '\nreturn make;')() as (environment: Record<string, unknown>) => (job: ExecJob) => Promise<void>
  let writes = 0
  let error: string | null = null
  let jobs = [queued]
  const deferred: Array<(current: ExecJob[]) => ExecJob[]> = []
  const cancel = make({ selectedConversationId: 'conversation-a', cancellingExecJobId: null,
    setExecJobNotice() {}, requestExecJobSettlement() { throw new Error('No settlement call expected') },
    setCancellingExecJobId() {}, setExecJobError(value: string | null) { error = value },
    requestExecJobCancellation, selectedConversationIdRef: { current: 'conversation-a' },
    setExecJobs(update: (current: ExecJob[]) => ExecJob[]) { deferred.push(update) }, reconcileExecJobs,
    decodeExecJobScheduling, ExecJobSchedulingDecodeError, ApiError,
    execJobDetailPath() { throw new Error('No extra request or replay expected') },
    async api() {
      writes++
      return { ...queued, status: 'cancelled', completedAt: stamp,
        scheduling: { ...scheduling, capacity: { ...capacity, queued: -1 } } }
    },
  })
  await cancel(queued)
  for (const update of deferred) jobs = update(jobs)
  assert.equal(writes, 1)
  assert.equal(jobs[0].status, 'cancelled')
  assert.equal(jobs[0].scheduling, undefined)
  assert.match(error ?? '', /Cancellation was acknowledged/)
})

test('actual settlement handler keeps its confirmed acknowledgment when canonical refresh fails and never replays the write', async () => {
  const source = readFileSync(new URL('./ChatWorkspace.tsx', import.meta.url), 'utf8')
  const start = source.indexOf('  async function settleExecJob(')
  const end = source.indexOf('\n  return (', start)
  const identifiers = ['selectedConversationId', 'cancellingExecJobId', 'setCancellingExecJobId', 'setExecJobError',
    'setExecJobNotice', 'requestExecJobSettlement', 'api', 'selectedConversationIdRef', 'isRecord',
    'decodeExecJobScheduling', 'execJobDetailPath', 'ExecJobSchedulingDecodeError', 'setExecJobs', 'reconcileExecJobs']
  const js = stripTypeScriptTypes(`function make({${identifiers.join(',')}}) {${source.slice(start, end)}\n return settleExecJob }`, { mode: 'strip' })
  const make = new Function(js + '\nreturn make;')() as (environment: Record<string, unknown>) => (job: ExecJob) => Promise<void>
  let writes = 0, reads = 0
  let error = '', notice = ''
  const settle = make({ selectedConversationId: 'conversation-a', cancellingExecJobId: null,
    setCancellingExecJobId() {}, setExecJobError(value: string | null) { error = value ?? '' },
    setExecJobNotice(value: { text: string } | null) { notice = value?.text ?? '' }, requestExecJobSettlement,
    selectedConversationIdRef: { current: 'conversation-a' }, isRecord, decodeExecJobScheduling,
    execJobDetailPath: () => '/fixture/detail', ExecJobSchedulingDecodeError, reconcileExecJobs,
    setExecJobs() { throw new Error('Failed read must not fabricate a job snapshot') },
    async api(_path: string, init?: RequestInit) {
      if (init?.method === 'POST') { writes++; return { jobId: queued.id, settlementConfirmed: true } }
      reads++; throw new Error('Controlled refresh failure')
    },
  })
  await settle(queued)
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
