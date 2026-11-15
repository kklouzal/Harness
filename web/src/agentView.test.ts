import assert from 'node:assert/strict'
import test from 'node:test'
import { AGENT_SYSTEM_PROMPT_MAX_BYTES, agentDraftIsDirty, agentNameTaken, agentPromptPreview, agentSystemPromptBytes, parseAgentPronouns, parseAgentStepLimit } from './agentView.ts'

test('agent prompt previews make empty and multiline prompts quick to scan', () => {
  assert.equal(agentPromptPreview('   \n  '), 'No system prompt')
  assert.equal(agentPromptPreview('Be concise.\n\n  Verify facts.'), 'Be concise. Verify facts.')
})

test('agent prompt previews stay bounded without splitting the ellipsis budget', () => {
  assert.equal(agentPromptPreview('123456789', 6), '12345…')
  assert.equal(agentPromptPreview('12345', 6), '12345')
  assert.equal(agentPromptPreview('long', 1), '…')
})

test('agent draft dirtiness compares every persisted editable field exactly', () => {
  const saved = { name: 'Researcher', systemPrompt: 'Verify every claim.', stepLimit: null, pronouns: ['she', 'her'] }
  assert.equal(agentDraftIsDirty(saved, { ...saved }), false)
  assert.equal(agentDraftIsDirty(saved, { ...saved, name: 'Research lead' }), true)
  assert.equal(agentDraftIsDirty(saved, { ...saved, systemPrompt: 'Verify every claim.\n' }), true)
  assert.equal(agentDraftIsDirty(saved, { ...saved, stepLimit: 40 }), true)
  assert.equal(agentDraftIsDirty({ ...saved, stepLimit: 40 }, { ...saved, stepLimit: 40 }), false)
  assert.equal(agentDraftIsDirty(saved, { ...saved, pronouns: ['she', 'her'] }), false)
  assert.equal(agentDraftIsDirty(saved, { ...saved, pronouns: ['her', 'she'] }), true)
  assert.equal(agentDraftIsDirty(saved, { ...saved, pronouns: ['she'] }), true)
})

test('agent pronouns drop blank entries, trim the rest and keep at most three distinct words', () => {
  assert.deepEqual(parseAgentPronouns(['', '  ', '']), { value: [] })
  assert.deepEqual(parseAgentPronouns([' she', '', 'her ']), { value: ['she', 'her'] })
  assert.deepEqual(parseAgentPronouns(['e\u0301l', 'xem’s', 'fae-r']), { value: ['\u00e9l', 'xem’s', 'fae-r'] })
  assert.deepEqual(parseAgentPronouns(['a'.repeat(20)]), { value: ['a'.repeat(20)] })
  for (const invalid of [['a', 'b', 'c', 'd'], ['a'.repeat(21)], ['he2'], ['s he'], ['-'], ['he!'], ['he', 'HE']])
    assert.ok('error' in parseAgentPronouns(invalid), invalid.join('/'))
})

test('agent step limits are blank for unlimited or a whole number from 1 to 10000', () => {
  assert.deepEqual(parseAgentStepLimit(''), { value: null })
  assert.deepEqual(parseAgentStepLimit('  '), { value: null })
  assert.deepEqual(parseAgentStepLimit('1'), { value: 1 })
  assert.deepEqual(parseAgentStepLimit(' 250 '), { value: 250 })
  assert.deepEqual(parseAgentStepLimit('10000'), { value: 10000 })
  for (const invalid of ['0', '10001', '2.5', '-3', '1e3', 'ten', '0x10'])
    assert.ok('error' in parseAgentStepLimit(invalid), invalid)
})


test('agent prompt limit counts UTF-8 bytes rather than characters or UTF-16 units', () => {
  assert.equal(AGENT_SYSTEM_PROMPT_MAX_BYTES, 49152)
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

test('a name is taken when another agent has it after trimming, whatever its case', () => {
  const agents = [{ id: 'a', name: 'Claudia' }, { id: 'b', name: 'Research helper' }]
  assert.equal(agentNameTaken(agents, ' claudia ', null), true)
  assert.equal(agentNameTaken(agents, 'Claudia', 'a'), false)
  assert.equal(agentNameTaken(agents, 'Claudia', 'b'), true)
  assert.equal(agentNameTaken(agents, 'Claudia 2', null), false)
  assert.equal(agentNameTaken(agents, '   ', null), false)
})
