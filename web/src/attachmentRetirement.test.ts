import test from 'node:test'
import assert from 'node:assert/strict'
import { ApiError, api } from './appApi.ts'
import { stagedAttachmentRetirementConfirmed } from './attachmentRetirement.ts'

const id = '00000000-0000-4000-8000-000000000001'
const receipt = { attachmentId: id, stagedRetired: true, cleanupPending: true, errorCode: 'capture_unconfirmed' }

test('confirmed canonical retirement remains distinct from physical cleanup and unknown COMMIT', () => {
  assert.equal(stagedAttachmentRetirementConfirmed(new ApiError('Pending', 503, null, receipt), id), true)
  assert.equal(stagedAttachmentRetirementConfirmed(new ApiError('Pending', 503, null,
    { ...receipt, errorCode: undefined, retirementUnconfirmed: false }), id), true)
})

for (const patch of [{ stagedRetired: false }, { stagedRetired: 'true' }, { cleanupPending: false },
  { attachmentId: 'different' }, { errorCode: 'unknown' }, { retirementUnconfirmed: true },
  { retirementUnconfirmed: null }]) test('uncertainty never removes the attachment: ' + JSON.stringify(patch), () => {
  assert.equal(stagedAttachmentRetirementConfirmed(new ApiError('Pending', 503, null, { ...receipt, ...patch }), id), false)
})

test('unrelated status, generic failures and inherited receipts are not authority', () => {
  for (const error of [new Error('Pending'), new ApiError('Pending', 500, null, receipt),
    new ApiError('Pending', 503, null, Object.create(receipt))])
    assert.equal(stagedAttachmentRetirementConfirmed(error, id), false)
})

test('actual HTTP helper retains the structured failure receipt without accepting it as success', async () => {
  const original = globalThis.fetch
  globalThis.fetch = async () => Response.json(receipt, { status: 503 })
  try {
    await assert.rejects(api<void>('/fixture', { method: 'DELETE' }), error =>
      stagedAttachmentRetirementConfirmed(error, id))
  } finally { globalThis.fetch = original }
})
