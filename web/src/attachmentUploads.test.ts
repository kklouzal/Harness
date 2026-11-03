import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { confirmedAttachmentPublicationId, decodeUploadedAttachment, decodeUploadInventory, uploadedAttachmentId } from './attachmentUploads.ts'

const conversation = '10000000-0000-4000-8000-000000000001'
const id = '10000000-0000-4000-8000-000000000002'
const other = '10000000-0000-4000-8000-000000000003'
const location = `/api/conversations/${conversation}/attachments/${id}`
const attachment = (identity = id) => ({ id: identity, fileName: 'same-name.txt', kind: 'file', mediaType: 'text/plain', previewable: false,
  byteLength: 3, sha256: 'a'.repeat(64), workspacePath: `inbox/${identity}/same-name.txt`, createdAt: '2026-10-25T12:00:00Z' })

test('upload Location identity must be an exact relative resource under the captured conversation', () => {
  assert.equal(uploadedAttachmentId(location, conversation), id)
  assert.equal(uploadedAttachmentId(location.toUpperCase(), conversation), id)
  for (const invalid of [null, '', location + '?download=true', location + '#fragment', location + '/',
    `https://external.invalid${location}`, location.replace(conversation, other), location.replace(id, 'not-an-id')])
    assert.equal(uploadedAttachmentId(invalid, conversation), null)
})

test('upload descriptors correlate only by authoritative ID, never identical names/hash/size', () => {
  const own = attachment()
  const unrelated = attachment(other)
  assert.deepEqual(decodeUploadedAttachment(own, id), own)
  assert.throws(() => decodeUploadedAttachment(unrelated, id), /acknowledged attachment/)
  const rows = decodeUploadInventory([unrelated, own])
  assert.equal(rows.find(row => row.id === id)?.workspacePath, own.workspacePath)
  assert.equal(rows.find(row => row.id === 'absent'), undefined)
  for (const invalid of [{}, { ...own, byteLength: 256 * 1024 * 1024 + 1 }, { ...own, createdAt: 'invalid' }])
    assert.throws(() => decodeUploadedAttachment(invalid, id))
  assert.throws(() => decodeUploadInventory([own, {}]), /attachments/)
})

test('only the explicit503 full-publication proof provides a recoverable ID while retaining the original failure', () => {
  const details = { attachmentId: id, workspacePath: 'inbox/owned', publicationConfirmed: true, publicationUnconfirmed: false }
  const failure = new ApiError('Original retirement warning.', 503, null, details)
  assert.equal(confirmedAttachmentPublicationId(failure), id)
  assert.equal(failure.message, 'Original retirement warning.')
  for (const invalid of [new Error(id), new ApiError('Failure', 502, null, details),
    new ApiError('Failure', 503, null, { ...details, publicationConfirmed: false, publicationUnconfirmed: true }),
    new ApiError('Failure', 503, null, { ...details, publicationUnconfirmed: true }),
    new ApiError('Failure', 503, null, { ...details, attachmentId: 'invalid' }),
    new ApiError('Failure', 503, null, { attachmentId: id })])
    assert.equal(confirmedAttachmentPublicationId(invalid), null)
})
