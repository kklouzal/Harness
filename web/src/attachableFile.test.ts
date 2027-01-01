import assert from 'node:assert/strict'
import { test } from 'node:test'
import { attachableFileOf, bringsAttachableFile } from './attachableFile.ts'

const transfer = (data: Record<string, string>) => ({ types: Object.keys(data), getData: (type: string) => data[type] ?? '' }) as unknown as DataTransfer
const ours = 'application/x-harness-file'

test('a drag brings a file of the chat only when it names one, by its attachment or its tool call', () => {
  assert.deepEqual(attachableFileOf(transfer({ [ours]: '{"attachmentId":"a"}' })), { attachmentId: 'a' })
  assert.deepEqual(attachableFileOf(transfer({ [ours]: '{"toolExecutionId":"t"}' })), { toolExecutionId: 't' })
  for (const data of ['', 'x', 'null', '{}', '{"attachmentId":1}']) assert.equal(attachableFileOf(transfer({ [ours]: data })), null, data)
})

test('links, text and pictures that are not files of the chat bring none', () => {
  const link = transfer({ 'text/uri-list': 'https://example.com/', 'text/html': '<img>', Files: '' })
  assert.equal(bringsAttachableFile(link), false)
  assert.equal(attachableFileOf(link), null)
  assert.equal(bringsAttachableFile(transfer({ [ours]: '{}' })), true)
})
