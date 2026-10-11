import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeToolOutputRow, toolOutputBytes, toolOutputPath, withKnownToolOutput } from './toolOutput.ts'

test('the tool output path lists IDs comma-separated under the conversation', () => {
  assert.equal(toolOutputPath('c/1', ['a', 'b']), '/api/conversations/c%2F1/tool-executions/output?ids=a,b')
})

test('tool output rows need an ID and both streams (either may be empty)', () => {
  assert.deepEqual(decodeToolOutputRow({ id: 'a', stdout: 'out', stderr: '' }), { id: 'a', value: { stdout: 'out', stderr: '' } })
  for (const row of [{ id: 'a', stdout: 'out' }, { id: 'a', stderr: '' }, { stdout: '', stderr: '' }, { id: 'a', stdout: null, stderr: '' }])
    assert.equal(decodeToolOutputRow(row), null)
})

test('output sizes are the same for a row with its output and its listed form', () => {
  assert.deepEqual(toolOutputBytes({ stdout: 'café \u{1F600}', stderr: '→' }), { stdoutBytes: 10, stderrBytes: 3 })
  assert.deepEqual(toolOutputBytes({ stdoutBytes: 10, stderrBytes: 3 }), { stdoutBytes: 10, stderrBytes: 3 })
  assert.deepEqual(toolOutputBytes({ stdout: '', stderr: '' }), { stdoutBytes: 0, stderrBytes: 0 })
})

test('a row listed without output keeps known output only for the same status and sizes', () => {
  const known = { id: 't', status: 'succeeded', stdout: 'done →', stderr: 'warn' }
  const listed = { id: 't', status: 'succeeded', stdoutBytes: 8, stderrBytes: 4 }
  assert.deepEqual(withKnownToolOutput(known, listed),
    { id: 't', status: 'succeeded', stdout: 'done →', stderr: 'warn', stdoutBytes: undefined, stderrBytes: undefined })
  // A rewritten output (different size) or another status is not this output: read it again.
  const rewritten = { ...listed, stdoutBytes: 0 }
  assert.equal(withKnownToolOutput(known, rewritten), rewritten)
  const running = { ...known, status: 'running' }
  assert.equal(withKnownToolOutput(running, listed), listed)
  // An update carrying output is always taken; with nothing known the listed row stands.
  const refreshed = { ...known, stdout: 'newer' }
  assert.equal(withKnownToolOutput(known, refreshed), refreshed)
  assert.equal(withKnownToolOutput(undefined, listed), listed)
})
