import assert from 'node:assert/strict'
import test from 'node:test'
import { AGENT_SYSTEM_PROMPT_MAX_BYTES, agentDraftIsDirty, agentPromptPreview, agentSystemPromptBytes } from './agentView.ts'

test('agent prompt previews make empty and multiline prompts quick to scan', () => {
  assert.equal(agentPromptPreview('   \n  '), 'No system prompt')
  assert.equal(agentPromptPreview('Be concise.\n\n  Verify facts.'), 'Be concise. Verify facts.')
})

test('agent prompt previews stay bounded without splitting the ellipsis budget', () => {
  assert.equal(agentPromptPreview('123456789', 6), '12345…')
  assert.equal(agentPromptPreview('12345', 6), '12345')
  assert.equal(agentPromptPreview('long', 1), '…')
})

test('agent draft dirtiness compares both persisted editable fields exactly', () => {
  const saved = { name: 'Researcher', systemPrompt: 'Verify every claim.' }
  assert.equal(agentDraftIsDirty(saved, { ...saved }), false)
  assert.equal(agentDraftIsDirty(saved, { ...saved, name: 'Research lead' }), true)
  assert.equal(agentDraftIsDirty(saved, { ...saved, systemPrompt: 'Verify every claim.\n' }), true)
})


test('agent prompt limit counts UTF-8 bytes rather than characters or UTF-16 units', () => {
  assert.equal(AGENT_SYSTEM_PROMPT_MAX_BYTES, 32768)
  assert.equal(agentSystemPromptBytes(''), 0)
  for (const [character, bytes] of [['a', 1], ['é', 2], ['界', 3], ['😀', 4]] as const) {
    const count = Math.floor(AGENT_SYSTEM_PROMPT_MAX_BYTES / bytes)
    const prompt = character.repeat(count) + 'a'.repeat(AGENT_SYSTEM_PROMPT_MAX_BYTES % bytes)
    assert.equal(agentSystemPromptBytes(prompt), AGENT_SYSTEM_PROMPT_MAX_BYTES)
    assert.equal(agentSystemPromptBytes(prompt + 'a'), AGENT_SYSTEM_PROMPT_MAX_BYTES + 1)
  }
  assert.equal(agentSystemPromptBytes('e\u0301'), 3)
  assert.equal(agentSystemPromptBytes('\ud800'), 3)
  assert.equal(agentSystemPromptBytes('\n'), 1)
})
