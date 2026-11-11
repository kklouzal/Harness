import assert from 'node:assert/strict'
import test from 'node:test'
import { awaitManualCompaction, decodeManualCompactionState, manualCompactionNotice, manualCompactionPath } from './manualCompaction.ts'

test('decodes the manual compaction status and rejects anything else', () => {
  assert.equal(manualCompactionPath('a b'), '/api/conversations/a%20b/compactions/manual')
  assert.deepEqual(decodeManualCompactionState({ running: true, outcome: null }), { running: true, outcome: null })
  assert.deepEqual(decodeManualCompactionState({ running: false, outcome: { status: 'not_needed', reason: 'Below threshold.', compactionId: null } }),
    { running: false, outcome: { status: 'not_needed', reason: 'Below threshold.' } })
  for (const invalid of [null, {}, { running: 'no', outcome: null }, { running: false }, { running: false, outcome: { status: 1, reason: '' } }])
    assert.throws(() => decodeManualCompactionState(invalid), /compaction status is invalid/)
})

test('a compaction that changed nothing, could not run or failed is said; a summary speaks for itself', () => {
  assert.equal(manualCompactionNotice(null), null)
  assert.equal(manualCompactionNotice({ status: 'compacted', reason: 'Compacted.' }), null)
  assert.deepEqual(manualCompactionNotice({ status: 'not_needed', reason: 'Usage is below the automatic maintenance threshold.' }),
    { tone: 'info', text: 'Nothing was compacted. Usage is below the automatic maintenance threshold.' })
  assert.equal(manualCompactionNotice({ status: 'no_eligible_history', reason: 'No completed prefix can be removed.' })!.text,
    'Nothing was compacted. No completed prefix can be removed.')
  assert.deepEqual(manualCompactionNotice({ status: 'deferred', reason: 'A run started.' }), { tone: 'warning', text: 'The compaction did not run. A run started.' })
  assert.deepEqual(manualCompactionNotice({ status: 'failed', reason: 'HTTP 500' }), { tone: 'error', text: 'The compaction failed. HTTP 500' })
})

test('waits until the operation ends, through failed status reads, and stops when aborted or given up', async () => {
  const replies: unknown[] = [{ running: true, outcome: null }, new Error('offline'), { running: false, outcome: { status: 'not_needed', reason: 'r' } }]
  let reads = 0
  const read = async () => { const reply = replies[reads++]; if (reply instanceof Error) throw reply; return reply }
  const sleeps: number[] = []
  const sleep = async (milliseconds: number) => { sleeps.push(milliseconds) }
  assert.deepEqual(await awaitManualCompaction(read, sleep, new AbortController().signal, 10), { status: 'not_needed', reason: 'r' })
  assert.deepEqual(sleeps, [10, 10, 10])
  // Given up: still running after every attempt.
  assert.equal(await awaitManualCompaction(async () => ({ running: true, outcome: null }), sleep, new AbortController().signal, 1, 3), null)
  // Aborted during the wait: nothing is read.
  const controller = new AbortController()
  let read2 = 0
  assert.equal(await awaitManualCompaction(async () => { read2++; return { running: false, outcome: null } },
    async () => { controller.abort() }, controller.signal), null)
  assert.equal(read2, 0)
})
