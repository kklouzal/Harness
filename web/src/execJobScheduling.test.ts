import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import type { ExecJob, ExecJobScheduling } from './appTypes.ts'
import { decodeExecJobScheduling, decodeExecJobsScheduling, execJobReadiness, ExecJobSchedulingDecodeError } from './execJobScheduling.ts'
import { reconcileExecJobs, RuntimeInspector } from './execJobs.ts'
import { createExecJobActions, execJobNoticeForSelection, type ExecJobAction, type ExecJobNotice } from './execJobActions.ts'
import { AcknowledgedResponseError, ApiError } from './appApi.ts'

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
  const { cancelExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null, execJobActionRef: { current: null },
    setCancellingExecJobId() {}, setExecJobNotice(value) { error = value?.error ?? null },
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
  assert.match(error ?? '', /cancellation was accepted.*do not cancel it again/)
})

test('actual settlement handler keeps its confirmed acknowledgment when canonical refresh fails and never replays the write', async () => {
  let writes = 0, reads = 0
  let error = '', notice = ''
  const { settleExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null, execJobActionRef: { current: null },
    setCancellingExecJobId() {},
    setExecJobNotice(value) { error = value?.error ?? ''; notice = value?.text ?? '' },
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
  assert.match(error, /confirmed stopped.*Controlled refresh failure/)
})

test('cancellation conflict reports canonical refresh failures and rejects a different job without repeating the write', async () => {
  for (const wrongIdentity of [false, true]) {
    let writes = 0, reads = 0, error = '', applied = false, busy: string | null = null
    const { cancelExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null, execJobActionRef: { current: null },
      selectedConversationIdRef: { current: 'conversation-a' },
      setCancellingExecJobId(value) { busy = value },
      setExecJobNotice(value) { error = value?.error ?? '' },
      setExecJobs() { applied = true },
      async api<T>(_path: string, init?: RequestInit) {
        if (init?.method === 'POST') { writes++; throw new ApiError('Already terminal.', 409) }
        reads++
        if (wrongIdentity) return { ...queued, id: 'other-job', status: 'cancelled', completedAt: stamp } as T
        throw new Error('Controlled refresh failure')
      },
    })
    await cancelExecJob(queued)
    assert.equal(writes, 1)
    assert.equal(reads, 1)
    assert.equal(applied, false)
    assert.equal(busy, null)
    assert.match(error, /had already ended.*final state could not be read/)
    assert.match(error, /not cancelled a second time/)
    if (!wrongIdentity) assert.match(error, /Controlled refresh failure/)
  }
})

test('successful canonical cancellation-conflict refresh clears the pending error and preserves the returned job', async () => {
  const durable: ExecJob = { ...queued, status: 'succeeded', completedAt: stamp, exitCode: 0 }
  let jobs = [queued], error: string | null = null, notice = '', writes = 0, reads = 0
  const { cancelExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null, execJobActionRef: { current: null },
    selectedConversationIdRef: { current: 'conversation-a' }, setCancellingExecJobId() {},
    setExecJobNotice(value) { error = value?.error ?? null; notice = value?.text ?? '' },
    setExecJobs(update) { jobs = update(jobs) },
    async api<T>(_path: string, init?: RequestInit) {
      if (init?.method === 'POST') { writes++; throw new ApiError('Already terminal.', 409) }
      reads++; return durable as T
    },
  })
  await cancelExecJob(queued)
  assert.equal(writes, 1)
  assert.equal(reads, 1)
  assert.equal(error, null)
  assert.equal(jobs[0], durable)
  assert.match(notice, /already ended; its final state is shown/)
})

for (const reply of ['another job', 'a still-active job', 'an interrupted body']) test(`cancellation acknowledgment for ${reply} is not applied`, async () => {
  let writes = 0, error = '', applied = false
  const { cancelExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null, execJobActionRef: { current: null },
    selectedConversationIdRef: { current: 'conversation-a' }, setCancellingExecJobId() {},
    setExecJobNotice(value) { error = value?.error ?? '' }, setExecJobs() { applied = true },
    async api<T>(_path: string, init?: RequestInit) {
      assert.equal(init?.method, 'POST')
      writes++
      if (reply === 'an interrupted body') throw new AcknowledgedResponseError(200, new Error('Disconnected'))
      if (reply === 'a still-active job') return queued as T
      return { ...queued, id: 'other-job', status: 'cancelled', completedAt: stamp } as T
    },
  })
  await cancelExecJob(queued)
  assert.equal(writes, 1)
  assert.equal(applied, false)
  assert.match(error, /cancellation was accepted.*reply about this job could not be read/)
  assert.match(error, /do not cancel it again/)
})

test('late cancellation-conflict refresh failures do not modify the next conversation', async () => {
  const selected = { current: 'conversation-a' }
  let rejectRefresh: ((reason: Error) => void) | undefined
  let error = '', writes = 0
  const { cancelExecJob } = createExecJobActions({ selectedConversationId: 'conversation-a', cancellingExecJobId: null, execJobActionRef: { current: null },
    selectedConversationIdRef: selected, setCancellingExecJobId() {},
    setExecJobNotice(value) { error = value?.error ?? '' }, setExecJobs() { throw new Error('Late state must not apply') },
    async api<T>(_path: string, init?: RequestInit) {
      if (init?.method === 'POST') { writes++; throw new ApiError('Already terminal.', 409) }
      return new Promise<T>((_resolve, reject) => { rejectRefresh = reject })
    },
  })
  const pending = cancelExecJob(queued)
  await new Promise<void>((resolve) => setImmediate(resolve))
  assert.ok(rejectRefresh)
  selected.current = 'conversation-b'
  error = 'The next conversation error.'
  rejectRefresh(new Error('Controlled late failure'))
  await pending
  assert.equal(writes, 1)
  assert.equal(error, 'The next conversation error.')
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


test('navigation away and back retires old POSTs and refreshes even for a new attempt on the same job', async () => {
  for (const phase of ['cancel', 'cancel-conflict', 'settle', 'settle-refresh']) {
    const selection = { current: 'a' }
    const action: { current: ExecJobAction | null } = { current: null }
    const notices: (ExecJobNotice | null)[] = []
    const busy: (string | null)[] = []
    const pending = Promise.withResolvers<unknown>()
    const next = Promise.withResolvers<unknown>()
    let writes = 0
    let updates = 0
    const actions = createExecJobActions({
      selectedConversationId: 'a', selectedConversationIdRef: selection, execJobActionRef: action, cancellingExecJobId: null,
      setExecJobNotice(value) { notices.push(value) }, setCancellingExecJobId(value) { busy.push(value) },
      setExecJobs() { updates++ },
      async api<T>(_path: string, init?: RequestInit) {
        if (init?.method !== 'POST') return pending.promise as Promise<T>
        if (++writes > 1) return next.promise as Promise<T>
        if (phase === 'cancel-conflict') throw new ApiError('Already ended.', 409)
        if (phase === 'settle-refresh') return { jobId: queued.id, settlementConfirmed: true } as T
        return pending.promise as Promise<T>
      },
    })
    const first = phase.startsWith('settle') ? actions.settleExecJob(queued) : actions.cancelExecJob(queued)
    await new Promise<void>(resolve => setImmediate(resolve))
    selection.current = 'b'
    action.current = null
    selection.current = 'a'
    const second = actions.cancelExecJob(queued)
    await actions.settleExecJob(queued)
    const before = notices.length
    if (phase === 'cancel' || phase === 'settle-refresh') pending.resolve({ ...queued, status: 'cancelled', completedAt: stamp })
    else pending.reject(new Error('obsolete failure'))
    await first
    assert.equal(writes, 2, phase)
    assert.equal(updates, 0, phase)
    assert.equal(notices.length, before, phase)
    assert.deepEqual(busy, [queued.id, queued.id], phase)
    next.reject(new Error('current failure'))
    await second
    assert.deepEqual(notices.at(-1), { conversationId: 'a', jobId: queued.id, error: 'current failure' })
    assert.deepEqual(busy, [queued.id, queued.id, null])
  }
})

test('settlement shows progress during the POST only and scopes the failure to the correct job', async () => {
  for (const rejection of [false, true]) {
    const response = Promise.withResolvers<unknown>()
    const notices: (ExecJobNotice | null)[] = []
    const actions = createExecJobActions({
      selectedConversationId: 'a', selectedConversationIdRef: { current: 'a' }, execJobActionRef: { current: null },
      cancellingExecJobId: null, setCancellingExecJobId() {}, setExecJobNotice(value) { notices.push(value) },
      setExecJobs() { assert.fail('failed settlement cannot supply a job') },
      api<T>() { return response.promise as Promise<T> },
    })
    const pending = actions.settleExecJob(queued)
    assert.match(notices.at(-1)?.text ?? '', /^Checking/)
    if (rejection) response.reject(new ApiError('Capacity still held', 409))
    else response.resolve({ jobId: 'different-job', settlementConfirmed: true })
    await pending
    const result = notices.at(-1)!
    assert.equal(result.text, undefined)
    assert.match(result.error ?? '', rejection ? /Capacity still held/ : /without confirming/)
    assert.equal(execJobNoticeForSelection(result, 'a', queued.id, [queued]), result)
    assert.equal(execJobNoticeForSelection(result, 'a', 'different-job', [queued]), null)
    assert.equal(execJobNoticeForSelection(result, 'b', queued.id, [queued]), null)
    assert.match(execJobNoticeForSelection(result, 'a', null, [])?.error ?? '', /Job job-a .*no longer listed/)
  }
})
