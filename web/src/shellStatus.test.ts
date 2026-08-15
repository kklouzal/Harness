import assert from 'node:assert/strict'
import test from 'node:test'
import { compactModelName, shellHealthLabel } from './shellStatus.ts'

test('compactModelName keeps the useful filename for long provider paths', () => {
  assert.equal(compactModelName('/models/gemma-4-E2B-it.gguf'), 'gemma-4-E2B-it.gguf')
  assert.equal(compactModelName('C:\\models\\local.gguf'), 'local.gguf')
  assert.equal(compactModelName('model-name'), 'model-name')
  assert.equal(compactModelName(null), 'checking')
})

test('shellHealthLabel prioritizes failures, then pending checks', () => {
  assert.equal(shellHealthLabel('ready', 'ready'), 'System ready')
  assert.equal(shellHealthLabel('checking', 'ready'), 'Checking system')
  assert.equal(shellHealthLabel('ready', 'unavailable'), 'System issue')
  assert.equal(shellHealthLabel('checking', 'unavailable'), 'System issue')
})
