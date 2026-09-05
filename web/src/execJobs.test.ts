import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import {
  canCancelExecJob,
  execJobDetailPath,
  execJobDetailRequestMatches,
  execJobDetailRevision,
  execJobsPath,
  reconcileExecJobs,
  RuntimeInspector,
  requestExecJobCancellation,
  safeExecJobRelativePath,
  type ExecJob,
} from './execJobs.ts'

const job = (id: string, status: ExecJob['status'], createdAt: string): ExecJob => ({
  id,
  command: `run ${id}`,
  status,
  createdAt,
  startedAt: null,
  completedAt: null,
  exitCode: null,
  error: null,
  stdoutBytes: 0,
  stderrBytes: 0,
  stdoutPath: null,
  stderrPath: null,
})

test('only active background jobs can be cancelled', () => {
  assert.equal(canCancelExecJob('queued'), true)
  assert.equal(canCancelExecJob('running'), true)
  for (const status of ['succeeded', 'failed', 'timed_out', 'cancelled', 'execution_failed', 'interrupted'] as const) {
    assert.equal(canCancelExecJob(status), false)
  }
})

test('job snapshots reconcile by id and keep newest jobs first', () => {
  assert.deepEqual(
    reconcileExecJobs(
      [job('older', 'running', '2026-01-01T00:00:00Z')],
      [job('older', 'succeeded', '2026-01-01T00:00:00Z'), job('newer', 'queued', '2026-01-02T00:00:00Z')],
    ).map(({ id, status }) => ({ id, status })),
    [{ id: 'newer', status: 'queued' }, { id: 'older', status: 'succeeded' }],
  )
})

test('detail request identity rejects stale job, revision, and conversation responses', () => {
  const current = { conversationId: 'conversation-a', jobId: 'job-a', revision: 'running:10' }
  assert.equal(execJobDetailRequestMatches(current, current), true)
  assert.equal(execJobDetailRequestMatches({ ...current, conversationId: 'conversation-b' }, current), false)
  assert.equal(execJobDetailRequestMatches({ ...current, jobId: 'job-b' }, current), false)
  assert.equal(execJobDetailRequestMatches({ ...current, revision: 'succeeded:20' }, current), false)
  assert.equal(execJobDetailRequestMatches(current, null), false)
})

test('detail revision changes with durable output or lifecycle metadata', () => {
  const running = { ...job('job-a', 'running', '2026-01-01T00:00:00Z'), stdoutBytes: 10 }
  assert.notEqual(execJobDetailRevision(running), execJobDetailRevision({ ...running, stdoutBytes: 20 }))
  assert.notEqual(execJobDetailRevision(running), execJobDetailRevision({ ...running, status: 'succeeded' }))
})

test('REST helpers use conversation-scoped paths and POST cancellation', async () => {
  assert.equal(execJobsPath('conversation-a'), '/api/conversations/conversation-a/exec-jobs')
  assert.equal(execJobsPath('../conversation/a'), '/api/conversations/..%2Fconversation%2Fa/exec-jobs')
  assert.equal(execJobDetailPath('../conversation/a', '../job/a'),
    '/api/conversations/..%2Fconversation%2Fa/exec-jobs/..%2Fjob%2Fa')
  let observed: [string, RequestInit] | null = null
  await requestExecJobCancellation(async (path, init) => {
    observed = [path, init]
    return true
  }, 'conversation-a', 'job-a')
  assert.deepEqual(observed, [
    '/api/conversations/conversation-a/exec-jobs/job-a/cancel',
    { method: 'POST' },
  ])
})

test('job output paths render only as safe relative metadata', () => {
  assert.equal(safeExecJobRelativePath('.harness/exec-jobs/conversation/job/stdout.log'), '.harness/exec-jobs/conversation/job/stdout.log')
  for (const unsafe of ['/tmp/stdout.log', '../stdout.log', 'jobs/../stdout.log', 'C:/stdout.log', 'jobs\\stdout.log']) {
    assert.equal(safeExecJobRelativePath(unsafe), null)
  }
})

test('runtime inspector exposes every concurrent terminal and active count', () => {
  const session = (sessionId: string, command: string) => ({
    sessionId,
    agentId: 'agent-a',
    runId: 'run-a',
    command,
    status: 'running' as const,
    exitCode: null,
    outputBytes: 0,
    rows: 24,
    columns: 80,
    startedAt: '2026-01-01T00:00:00Z',
    completedAt: null,
    error: null,
  })
  const markup = renderToStaticMarkup(createElement(RuntimeInspector, {
    open: true,
    conversationId: 'conversation-a',
    jobs: [],
    interactiveSessions: [session('session-a', 'python3'), session('session-b', 'bash')],
    selectedJobId: null,
    detail: null,
    detailLoading: false,
    error: null,
    cancellingJobId: null,
    onToggle: () => {},
    onSelect: () => {},
    onCancel: () => {},
  }))

  assert.match(markup, /Interactive terminals · 2 active/)
  assert.match(markup, /Terminal<\/dt><dd>1 of 2/)
  assert.match(markup, /Terminal<\/dt><dd>2 of 2/)
  assert.match(markup, /session-a/)
  assert.match(markup, /session-b/)
})
