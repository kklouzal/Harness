import assert from 'node:assert/strict'
import test from 'node:test'
import { agentPromptPreview } from './agentView.ts'

test('agent prompt previews make empty and multiline prompts quick to scan', () => {
  assert.equal(agentPromptPreview('   \n  '), 'No system prompt')
  assert.equal(agentPromptPreview('Be concise.\n\n  Verify facts.'), 'Be concise. Verify facts.')
})

test('agent prompt previews stay bounded without splitting the ellipsis budget', () => {
  assert.equal(agentPromptPreview('123456789', 6), '12345…')
  assert.equal(agentPromptPreview('12345', 6), '12345')
  assert.equal(agentPromptPreview('long', 1), '…')
})
