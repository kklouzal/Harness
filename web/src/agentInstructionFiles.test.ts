import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeInstructionFiles, instructionAudience, instructionFilesPath, instructionSizeText } from './agentInstructionFiles.ts'

const file = (overrides: Record<string, unknown> = {}) => ({ name: 'AGENTS.md', conversations: true, members: true, sizeBytes: 12, omittedBytes: 0,
  modifiedAt: '2026-11-10T12:00:00+00:00', content: 'agents rules\n', problem: null, ...overrides })
const view = (files: unknown[] = [file()], overrides: Record<string, unknown> = {}) =>
  ({ available: true, workspacePath: '/workspaces/11111111-1111-4111-8111-111111111111', deliveryLimitBytes: 32768, files, ...overrides })

test('instruction files decode as the server sends them', () => {
  assert.equal(instructionFilesPath('a b'), '/api/agents/a%20b/instruction-files')
  assert.deepEqual(decodeInstructionFiles(view()).files, [file()])
  assert.deepEqual(decodeInstructionFiles(view([])).files, [])
  assert.equal(decodeInstructionFiles(view([], { available: false })).available, false)
  const problem = { name: 'AGENTS.md', conversations: true, members: true, sizeBytes: null, omittedBytes: null, modifiedAt: null, content: null,
    problem: 'it is not valid UTF-8 text' }
  assert.deepEqual(decodeInstructionFiles(view([problem])).files, [problem])
  const pair = [file({ name: 'CLAUDE.md', members: false }), file({ name: 'SUBAGENTS.md', conversations: false, modifiedAt: null })]
  assert.deepEqual(decodeInstructionFiles(view(pair)).files, pair)
})

test('a response that is not the instruction files shape is refused, never shown', () => {
  const bad: unknown[] = [
    null, [], view([], { available: 'yes' }), view([], { workspacePath: 'workspaces' }), view([], { deliveryLimitBytes: 0 }),
    view([file()], { available: false }), view([file(), file({ name: 'CLAUDE.md' }), file({ name: 'SUBAGENTS.md' })]),
    view([file({ name: 'README.md' })]), view([file({ conversations: false, members: false })]),
    view([file({ name: 'SUBAGENTS.md' })]), view([file({ content: null })]), view([file({ problem: 'broken' })]),
    view([file({ problem: '' , content: null })]), view([file({ content: 'x'.repeat(32769) })]), view([file({ sizeBytes: -1 })]),
    view([file({ sizeBytes: 1.5 })]), view([file({ omittedBytes: 13 })]), view([file({ modifiedAt: 'yesterday' })]),
    view([file(), file({ name: 'SUBAGENTS.md', conversations: false })]),
    view([file({ members: false }), file({ members: false, name: 'CLAUDE.md' })]),
    view([file({ members: false }), file({ members: false })]),
  ]
  for (const value of bad) assert.throws(() => decodeInstructionFiles(value), /Reload the page/, JSON.stringify(value))
})

test('each file says who receives it and how much of it is delivered', () => {
  const [both] = decodeInstructionFiles(view()).files
  assert.equal(instructionAudience(both), 'Conversations and subagent members')
  assert.equal(instructionSizeText(both), '12 bytes, delivered whole')
  const [root, member] = decodeInstructionFiles(view([file({ members: false, sizeBytes: 40000, omittedBytes: 7232 }),
    file({ name: 'SUBAGENTS.md', conversations: false, sizeBytes: 0, content: '' })])).files
  assert.equal(instructionAudience(root), 'Conversations (subagent members get SUBAGENTS.md instead)')
  assert.equal(instructionSizeText(root),
    '40,000 bytes: the first 32,768 bytes are delivered; the agent is told 7,232 bytes were left out and can read them with file_read')
  assert.equal(instructionAudience(member), 'Subagent members only')
  assert.equal(instructionSizeText(member), 'Empty file')
  assert.equal(instructionSizeText(decodeInstructionFiles(view([file({ sizeBytes: 1, content: 'x' })])).files[0]), '1 byte, delivered whole')
  assert.equal(instructionSizeText(decodeInstructionFiles(view([file({ content: null, problem: 'it is a symbolic link', sizeBytes: null, omittedBytes: null, modifiedAt: null })])).files[0]), '')
})
