import assert from 'node:assert/strict'
import test from 'node:test'
import { reconcileToolExecutions, toolBubblePresentation, toolGroupPresentation } from './appState.ts'
import type { ExecJob } from './appTypes.ts'
import { backgroundMovePath, isMovedCommand, mayMoveToBackground, withMovedCommandJobs, type MovedCommand } from './backgroundCommand.ts'

const running: MovedCommand = { status: 'running', exitCode: null, completedAt: null }
const failed: MovedCommand = { status: 'failed', exitCode: 2, completedAt: '2026-12-29T10:05:00.000Z' }
const tool = { id: 'call', providerToolName: 'exec', command: 'make', status: 'succeeded', exitCode: 0, requestedAt: '2026-12-29T10:00:00.000Z',
  startedAt: '2026-12-29T10:00:00.000Z', completedAt: '2026-12-29T10:01:00.000Z', stdout: 'receipt', stderr: '' }

test('a moved command shows how it stands in the background and not that its call succeeded', () => {
  const moved = toolBubblePresentation({ ...tool, background: running })
  assert.equal(moved.summary, 'exec · running in the background · make')
  assert.equal(moved.ariaLabel, 'exec tool running in the background')
  assert.equal(toolBubblePresentation({ ...tool, background: { ...running, status: 'queued' } }).summary, 'exec · waiting to start in the background · make')
  const ended = toolBubblePresentation({ ...tool, background: failed })
  assert.match(ended.summary, /^exec · failed in the background · exit 2 · 5 min 00 s · make$/)
  assert.equal(toolGroupPresentation([{ status: 'succeeded', background: running }, { status: 'succeeded' }]).summary,
    '2 tool requests completed · 1 running in the background')
  assert.equal(toolGroupPresentation([{ status: 'succeeded', background: failed }]).summary, '1 tool request completed')
})

test('a late snapshot never takes back the known end of a moved command', () => {
  const [ended] = reconcileToolExecutions([{ ...tool, background: failed }], [{ ...tool, background: running }])
  assert.deepEqual(ended!.background, failed)
  const [started] = reconcileToolExecutions<typeof tool & { background?: MovedCommand }>([{ ...tool, status: 'running' }], [{ ...tool, background: running }])
  assert.deepEqual(started!.background, running)
  assert.equal('background' in reconcileToolExecutions([tool], [tool])[0]!, false)
})

test('a call outside the live snapshot learns the end of its command from its job', () => {
  const calls = [{ id: 'call', background: running }, { id: 'other' }]
  const job = { id: 'call', status: 'failed', exitCode: 2, completedAt: failed.completedAt } as ExecJob
  assert.deepEqual(withMovedCommandJobs(calls, [job]), [{ id: 'call', background: failed }, { id: 'other' }])
  // Nothing to learn returns the same rows, so nothing renders again.
  assert.equal(withMovedCommandJobs(calls, []), calls)
  assert.equal(withMovedCommandJobs(calls, [{ ...job, status: 'running', exitCode: null, completedAt: null }]), calls)
  const known = [{ id: 'call', background: failed }]
  assert.equal(withMovedCommandJobs(known, [job]), known)
})

test('the server is asked only about running calls of a kind that can move', () => {
  for (const name of ['exec', 'ssh', 'image_generate', 'image_edit', 'video_generate', 'github__search']) {
    assert.equal(mayMoveToBackground({ providerToolName: name, status: 'running' }), true, name)
    assert.equal(mayMoveToBackground({ providerToolName: name, status: 'succeeded' }), false, name)
  }
  for (const name of ['exec_interactive', 'playwright_page', 'generate_audio', null])
    assert.equal(mayMoveToBackground({ providerToolName: name, status: 'running' }), false, String(name))
})

test('the background state of a call is validated', () => {
  assert.equal(isMovedCommand(running), true)
  assert.equal(isMovedCommand(failed), true)
  for (const invalid of [null, {}, { ...running, status: 'moved' }, { ...running, exitCode: 1.5 }, { ...running, completedAt: 'soon' }])
    assert.equal(isMovedCommand(invalid), false)
  assert.equal(backgroundMovePath('a/b', 'c d'), '/api/conversations/a%2Fb/tool-executions/c%20d/background')
})
