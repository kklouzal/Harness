import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import {
  canCancelExecJob,
  decodeExecJobDetail,
  execJobDetailPath,
  execJobDetailRequestMatches,
  execJobDetailRevision,
  reconcileExecJobs,
  RuntimeInspector,
  requestExecJobCancellation,
  safeExecJobRelativePath,
  type ExecJob,
} from './execJobs.ts'
import { execJobsPath } from './conversationPaths.ts'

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

test('output detail validates optional availability without inventing legacy values', () => {
  const detail = { ...job('job-a', 'succeeded', '2026-01-01T00:00:00Z'),
    stdoutTail: '', stderrTail: '', stdoutTruncated: false, stderrTruncated: false }
  assert.strictEqual(decodeExecJobDetail(detail), detail)
  assert.equal(Object.hasOwn(decodeExecJobDetail(detail), 'stdoutTailAvailable'), false)
  assert.equal(decodeExecJobDetail({ ...detail, stdoutTailAvailable: null, stdoutTailError: null }).stdoutTailAvailable, null)
  for (const available of [false, true])
    assert.equal(decodeExecJobDetail({ ...detail, stdoutTailAvailable: available }).stdoutTailAvailable, available)
  for (const stream of ['stdout', 'stderr']) {
    for (const invalid of [undefined, 0, '', 'false', {}, []])
      assert.throws(() => decodeExecJobDetail({ ...detail, [`${stream}TailAvailable`]: invalid }), /availability is invalid/)
    for (const invalid of [undefined, 0, false, {}, []])
      assert.throws(() => decodeExecJobDetail({ ...detail, [`${stream}TailError`]: invalid }), /availability is invalid/)
    assert.throws(() => decodeExecJobDetail({ ...detail, [`${stream}TailAvailable`]: true,
      [`${stream}TailError`]: 'cannot read' }), /availability is invalid/)
    assert.throws(() => decodeExecJobDetail({ ...detail, [`${stream}Tail`]: null }), /output metadata is invalid/)
  }
})

test('runtime output warns on unreadable tails and distinguishes legacy unknown from valid empty', () => {
  const selected = job('job-a', 'succeeded', '2026-01-01T00:00:00Z')
  const base = { ...selected, stdoutTail: 'untrusted stale text', stderrTail: '', stdoutTruncated: false, stderrTruncated: false }
  const render = (detail: typeof base & { stdoutTailAvailable?: boolean | null; stdoutTailError?: string | null }) =>
    renderToStaticMarkup(createElement(RuntimeInspector, {
      open: true, conversationId: 'conversation-a', jobs: [selected], interactiveSessions: [], selectedJobId: selected.id,
      detail, detailLoading: false, error: null, cancellingJobId: null, onToggle() {}, onSelect() {}, onCancel() {},
    }))
  const unavailable = render({ ...base, stdoutTailAvailable: false, stdoutTailError: 'Owned output file could not be read.' })
  assert.match(unavailable, /stdout tail unavailable.*Owned output file could not be read/)
  assert.match(unavailable, /not proof of empty output/)
  assert.doesNotMatch(unavailable, /untrusted stale text|No stdout output/)
  assert.match(render({ ...base, stdoutTail: '' }), /stdout tail availability was not reported/)
  assert.doesNotMatch(render({ ...base, stdoutTail: '' }), /No stdout output/)
  assert.match(render({ ...base, stdoutTail: '', stdoutTailAvailable: true }), /No stdout output/)
})

test('Cancel is disabled while another job is being cancelled or settled', () => {
  // createExecJobActions runs one cancel or settle at a time and ignores any other.
  const selected = job('job-b', 'running', '2026-01-01T00:00:00Z')
  const render = (cancellingJobId: string | null) => renderToStaticMarkup(createElement(RuntimeInspector, {
    open: true, conversationId: 'conversation-a', jobs: [job('job-a', 'running', '2026-01-01T00:00:00Z'), selected],
    interactiveSessions: [], selectedJobId: selected.id, detail: null, detailLoading: false, error: null, cancellingJobId,
    onToggle() {}, onSelect() {}, onCancel() {},
  }))
  assert.match(render(null), /aria-label="Job details"/)
  assert.match(render(null), /Back to jobs/)
  const cancel = (markup: string) => /<button[^>]*class="danger-button"[^>]*>[^<]*<\/button>/.exec(markup)?.[0] ?? ''
  assert.doesNotMatch(cancel(render(null)), /disabled/)
  assert.match(cancel(render('job-a')), /disabled=""[^>]*>Cancel</)
  assert.match(cancel(render('job-b')), /disabled=""[^>]*>Cancelling…</)
})

test('job byte counts use the shared compact byte format', () => {
  // byteCount.compactByteCount, as everywhere else: whole KiB from 10 KiB, GiB above 1 GiB.
  const selected = { ...job('job-a', 'succeeded', '2026-01-01T00:00:00Z'), stdoutBytes: 12_595, stderrBytes: 1_610_612_736 }
  const markup = renderToStaticMarkup(createElement(RuntimeInspector, {
    open: true, conversationId: 'conversation-a', jobs: [selected], interactiveSessions: [], selectedJobId: selected.id,
    detail: null, detailLoading: false, error: null, cancellingJobId: null, onToggle() {}, onSelect() {}, onCancel() {},
  }))
  assert.match(markup, /12 KiB out · 1\.50 GiB err/)
  assert.match(markup, /12 KiB stdout · 1\.50 GiB stderr/)
})

test('the collapsed Runtime toggle name begins with its visible text', async () => {
  const { createElement } = await import('react')
  const { renderToStaticMarkup } = await import('react-dom/server')
  const { RuntimeInspector } = await import('./execJobs.ts')
  const html = renderToStaticMarkup(createElement(RuntimeInspector, {
    open: false, conversationId: null, jobs: [], interactiveSessions: [], selectedJobId: null, detail: null,
    detailLoading: false, error: null, cancellingJobId: null, onToggle() {}, onSelect() {}, onCancel() {},
  }))
  const button = /<button[^>]*aria-label="([^"]*)"[^>]*>(.*?)<\/button>/.exec(html)
  assert.ok(button)
  const visible = button[2]!.replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').trim()
  assert.equal(visible, 'Runtime 0')
  // axe label-content-name-mismatch / WCAG 2.5.3: the accessible name contains the visible label.
  assert.ok(button[1]!.toLowerCase().startsWith(visible.toLowerCase()), `${button[1]} vs ${visible}`)
})

test('a job on a device names its node; a job on Harness does not', () => {
  const render = (nodeLabel: string | null) => renderToStaticMarkup(createElement(RuntimeInspector, {
    open: true, conversationId: 'conversation-a', jobs: [{ ...job('job-a', 'running', '2026-01-01T00:00:00Z'), nodeLabel }], interactiveSessions: [],
    selectedJobId: 'job-a', detail: null, detailLoading: false, error: null, cancellingJobId: null, onToggle: () => {}, onSelect: () => {}, onCancel: () => {},
  }))
  assert.match(render('dev-01'), /Node<\/dt><dd>dev-01/)
  assert.doesNotMatch(render(null), /Node<\/dt>/)
})
