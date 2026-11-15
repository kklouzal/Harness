import assert from 'node:assert/strict'
import test from 'node:test'

import {
  MEMORY_EDIT_MAX_LENGTH, decodeMemoryEdits, memoryEditPages, memoryEditStatusLabel, memoryEditsPath, pageEditPrefix, submitMemoryEdit,
  validateMemoryEdit, type MemoryEdit,
} from './memoryEdits.ts'

const agent = '11111111-1111-4111-8111-111111111111'
const edit: MemoryEdit = { id: '22222222-2222-4222-8222-222222222222', action: 'remember', snippet: 'Neo is a beagle.', truncated: false,
  status: 'pending', outcome: null, pagePaths: [], error: null, createdAt: '2026-11-10T00:00:00Z', updatedAt: '2026-11-10T00:00:00Z' }

test('memory requests decode the server list and reject malformed entries', () => {
  assert.deepEqual(decodeMemoryEdits({ edits: [edit] }), [edit])
  assert.deepEqual(decodeMemoryEdits({ edits: [] }), [])
  for (const invalid of [null, {}, { edits: [{ ...edit, id: 'x' }] }, { edits: [{ ...edit, action: 'delete' }] },
    { edits: [{ ...edit, status: 'done' }] }, { edits: [{ ...edit, pagePaths: [1] }] }, { edits: [{ ...edit, createdAt: 'soon' }] },
    { edits: [{ ...edit, truncated: 'no' }] }])
    assert.throws(() => decodeMemoryEdits(invalid), /Memory requests are invalid/, JSON.stringify(invalid))
})

test('request text is trimmed and bounded in Unicode scalars, as the server counts it', () => {
  assert.deepEqual(validateMemoryEdit('  Neo is a beagle.  '), { content: 'Neo is a beagle.' })
  assert.ok('error' in validateMemoryEdit('   '))
  assert.deepEqual(validateMemoryEdit('😀'.repeat(MEMORY_EDIT_MAX_LENGTH)), { content: '😀'.repeat(MEMORY_EDIT_MAX_LENGTH) })
  const tooLong = validateMemoryEdit('😀'.repeat(MEMORY_EDIT_MAX_LENGTH + 1))
  assert.ok('error' in tooLong && /32,768 characters \(it has 32,769\)/.test(tooLong.error))
  // A page-scoped request is sent with its page's name in front, and the limit is on what is sent.
  assert.deepEqual(validateMemoryEdit(' fix it ', 'On the page “a”: '), { content: 'On the page “a”: fix it' })
  const withPrefix = validateMemoryEdit('x'.repeat(MEMORY_EDIT_MAX_LENGTH - 3), '1234')
  assert.ok('error' in withPrefix && /32,764 characters \(it has 32,765\)/.test(withPrefix.error))
})

test('a request is posted once; its acknowledgement precedes receipt validation', async () => {
  const calls: { path: string; init: RequestInit | undefined }[] = []
  let acknowledged = 0
  const request = async <T,>(path: string, init?: RequestInit) => { calls.push({ path, init }); return { id: edit.id } as T }
  await submitMemoryEdit(request, agent, 'forget', 'the old password hint', () => { acknowledged++ })
  assert.equal(calls.length, 1)
  assert.equal(calls[0]!.path, memoryEditsPath(agent))
  assert.equal(calls[0]!.init?.method, 'POST')
  assert.deepEqual(JSON.parse(calls[0]!.init!.body as string), { action: 'forget', content: 'the old password hint' })
  assert.equal(acknowledged, 1)

  // A malformed receipt is reported after the acknowledgement, so the caller never sends the request again.
  const order: string[] = []
  await assert.rejects(submitMemoryEdit(async <T,>() => { order.push('reply'); return {} as T }, agent, 'remember', 'x', () => order.push('acknowledged')),
    /do not send it again/)
  assert.deepEqual(order, ['reply', 'acknowledged'])
  // A refused request is never acknowledged.
  let refused = 0
  await assert.rejects(submitMemoryEdit(async () => { throw new Error('Memory wiki not found.') }, agent, 'remember', 'x', () => { refused++ }), /not found/)
  assert.equal(refused, 0)
})

test('what became of a request reads in words, never as a stored code', () => {
  assert.equal(memoryEditStatusLabel(edit), 'Waiting for the curator')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated', outcome: 'updated' }), 'Updated')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated', outcome: 'removed' }), 'Removed')
  assert.equal(memoryEditStatusLabel({ ...edit, error: 'provider_unavailable' }), 'Waiting to retry (provider unavailable)')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'processing' }), 'Curating now')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'failed', error: 'wiki_validation_failed' }), 'Failed: wiki edit failed validation')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'failed' }), 'Failed')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated', outcome: 'applied' }), 'Applied')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated', outcome: 'already_represented' }), 'Already in the Wiki')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated', outcome: 'not_retained' }), 'Not kept')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated', outcome: 'some_new_outcome' }), 'some new outcome')
  assert.equal(memoryEditStatusLabel({ ...edit, status: 'curated' }), 'Curated')
})

test('only valid Wiki paths of an outcome can be opened, and a page request names its page', () => {
  assert.deepEqual(memoryEditPages({ ...edit, pagePaths: ['pets/neo', '../etc', 'Not A Path', 'people/kevin'] }), ['pets/neo', 'people/kevin'])
  assert.equal(pageEditPrefix('systems/database', 'Database'), 'On the Wiki page "Database" (systems/database): ')
})
