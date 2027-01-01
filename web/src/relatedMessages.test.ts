import assert from 'node:assert/strict'
import test from 'node:test'
import { relatedMessagesPath } from './relatedMessages.ts'

test('related messages are asked for with the text and the messages already listed', () => {
  const url = new URL(relatedMessagesPath(' fuse & pump ', ['a1', 'b2']), 'http://harness')
  assert.equal(url.pathname, '/api/conversations/message-search/related')
  assert.equal(url.searchParams.get('q'), 'fuse & pump')
  assert.deepEqual(url.searchParams.getAll('shown'), ['a1', 'b2'])
  assert.equal(relatedMessagesPath('pump', []), '/api/conversations/message-search/related?q=pump')
})
