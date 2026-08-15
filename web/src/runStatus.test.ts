import assert from 'node:assert/strict'
import test from 'node:test'
import { conciseTerminalRunStatus } from './runStatus.ts'

test('concise run status preserves failures and cancellations without verbose timestamps or usage', () => {
  assert.equal(conciseTerminalRunStatus('failed', 'Provider disconnected.'), 'Run failed: Provider disconnected.')
  assert.equal(conciseTerminalRunStatus('failed', null), 'Run failed.')
  assert.equal(conciseTerminalRunStatus('cancelled', null), 'Run cancelled.')
  assert.equal(conciseTerminalRunStatus('succeeded', null), null)
  assert.equal(conciseTerminalRunStatus('running', null), null)
})
