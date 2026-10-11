import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeToolCallDetail, type ToolCallDetail } from './toolCallDetails.ts'

const id = '10000000-0000-4000-8000-000000000701'
const row: ToolCallDetail = {
  id,
  providerToolName: 'exec',
  providerArgumentsJson: '{"command":"printf café → 😀\\n","timeout_seconds":60}',
  providerReceivedToolName: 'Exec',
  providerReceivedArgumentsJson: ' { "command": "printf café → 😀\\n", "timeout_seconds": "60" } ',
  providerCorrectionNote: 'Normalized the tool name and timeout argument.',
  rawPayloadRetiredAt: null,
}

test('call details preserve received and normalized strings verbatim, including Unicode and whitespace', () => {
  const decoded = decodeToolCallDetail(row, id)
  assert.deepEqual(decoded, row)
  assert.notEqual(decoded.providerReceivedArgumentsJson, decoded.providerArgumentsJson)
})

test('a malformed original call is text, rather than JSON to parse or silently repair', () => {
  const malformed = { ...row, providerArgumentsJson: '{"command":"unterminated → 😀',
    providerReceivedToolName: null, providerReceivedArgumentsJson: null, providerCorrectionNote: null }
  assert.deepEqual(decodeToolCallDetail(malformed, id), malformed)
})

test('nullable legacy fields and retired argument payloads remain distinguishable', () => {
  const legacy: ToolCallDetail = { id, providerToolName: null, providerArgumentsJson: null,
    providerReceivedToolName: null, providerReceivedArgumentsJson: null, providerCorrectionNote: null,
    rawPayloadRetiredAt: null }
  assert.deepEqual(decodeToolCallDetail(legacy, id), legacy)
  const retired = { ...legacy, providerToolName: 'exec', providerReceivedToolName: 'Exec',
    rawPayloadRetiredAt: '2026-10-11T12:34:56.123456Z' }
  assert.deepEqual(decodeToolCallDetail(retired, id), retired)
})

test('call details reject another execution, non-object responses and absent fields', () => {
  for (const value of [null, [], 'call', 7, false, { ...row, id: 'other' }, { ...row, id: null }])
    assert.throws(() => decodeToolCallDetail(value, id), /invalid response/)
  for (const key of Object.keys(row)) {
    const incomplete: Record<string, unknown> = { ...row }
    delete incomplete[key]
    assert.throws(() => decodeToolCallDetail(incomplete, id), /invalid response/, key)
  }
})

test('every nullable field rejects structured or coerced values', () => {
  for (const key of Object.keys(row).filter((key) => key !== 'id')) {
    for (const value of [undefined, 0, false, [], {}])
      assert.throws(() => decodeToolCallDetail({ ...row, [key]: value }, id), /invalid response/, key)
  }
})

test('an invalid retirement date is rejected while a valid explicit-offset instant is retained', () => {
  for (const rawPayloadRetiredAt of ['', 'not a timestamp', '2026-13-40T99:99:99Z'])
    assert.throws(() => decodeToolCallDetail({ ...row, rawPayloadRetiredAt }, id), /invalid retirement date/)
  const offset = { ...row, providerArgumentsJson: null, providerReceivedArgumentsJson: null,
    providerCorrectionNote: null, rawPayloadRetiredAt: '2026-10-11T07:34:56-05:00' }
  assert.deepEqual(decodeToolCallDetail(offset, id), offset)
})
