import assert from 'node:assert/strict'
import test from 'node:test'

import type { Message } from './appTypes.ts'
import { COMPOSER_MAX_LENGTH } from './appState.ts'
import { ApiError } from './appApi.ts'
import { branchPath, decodeBranch, filesDiffer, isBranchableConversation, isBranchableMessage } from './conversationBranch.ts'

const message = (fields: Partial<Message> = {}) => ({ id: 'message', conversationId: 'chat', runId: 'turn', role: 'user', content: 'Paint it teal',
  createdAt: '2026-01-02T03:04:05Z', ...fields }) as Message

test('settled messages of either side offer a branch', () => {
  assert.equal(isBranchableMessage(message(), null), true)
  assert.equal(isBranchableMessage(message({ role: 'assistant' }), 'later turn'), true)
  assert.equal(isBranchableMessage(message({ runId: null }), 'turn'), true)
  // The turn that still runs, and what a rewind hid.
  assert.equal(isBranchableMessage(message({ role: 'assistant' }), 'turn'), false)
  assert.equal(isBranchableMessage(message({ rewound: true }), null), false)
  // The composer takes a person's message back; a reply of any length stays in the history.
  assert.equal(isBranchableMessage(message({ content: 'x'.repeat(COMPOSER_MAX_LENGTH + 1) }), null), false)
  assert.equal(isBranchableMessage(message({ role: 'assistant', content: 'x'.repeat(COMPOSER_MAX_LENGTH + 1) }), null), true)
})

test('subagent transcripts offer none', () => {
  assert.equal(isBranchableConversation({ parentConversationId: null }), true)
  assert.equal(isBranchableConversation({ parentConversationId: 'chat' }), false)
})

test('only files that cannot be restored are a question; every other refusal is an error', () => {
  assert.equal(filesDiffer(new ApiError('The branch would start without model.bin.', 409, 'files_differ')), 'The branch would start without model.bin.')
  assert.equal(filesDiffer(new ApiError('That turn is still running.', 409, 'conversation_busy')), null)
  assert.equal(filesDiffer(new Error('files_differ')), null)
})

test('the answer is the new chat and, at a person\'s message, its text', () => {
  const conversation = { id: 'branch', ownerUserId: 'user', agentId: 'agent', title: 'Kettle (branch)', providerId: 'provider',
    providerName: 'Local', selectedModel: 'model', reasoningEffort: null, projectId: null, parentConversationId: null,
    branchedFrom: { id: 'chat', title: 'Kettle' } }
  const branch = decodeBranch({ conversation, draft: { content: 'Paint it teal' } }, 'agent')
  assert.deepEqual([branch.conversation.id, branch.conversation.branchedFrom, branch.draft], ['branch', { id: 'chat', title: 'Kettle' }, 'Paint it teal'])
  assert.equal(decodeBranch({ conversation, draft: null }, 'agent').draft, null)
  assert.throws(() => decodeBranch({ conversation, draft: { content: 1 } }, 'agent'), /Branch data is invalid/)
  assert.throws(() => decodeBranch({ conversation: { ...conversation, branchedFrom: { id: 'chat' } }, draft: null }, 'agent'), /Conversation data is invalid/)
  assert.equal(branchPath('a/b'), '/api/conversations/a%2Fb/branch')
})
