import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeMemoryIndexStatus, memoryIndexFailureLabel, memoryIndexPath, retryMemoryIndexJobs } from './memoryIndex.ts'

const sourceId = '11111111-1111-4111-8111-111111111111'
const status = { pending: 2, running: 1, retrying: 1, quarantined: 1, maxAttempts: 8,
  failures: [{ sourceMessageId: sourceId, attempts: 8, historicalAttempts: 7048, failureKind: 'permanent', errorCode: 'context_exceeded',
    error: 'Embedding input exceeded its served context.', updatedAt: '2026-10-06T01:00:00Z' }] }

test('memory index metadata accepts historical attempts and rejects unbounded or malformed failures', () => {
  assert.equal(decodeMemoryIndexStatus(status), status)
  const mismatch = { ...status, failures: [{ ...status.failures[0], failureKind: 'configuration', errorCode: 'dimension_mismatch' }] }
  assert.equal(decodeMemoryIndexStatus(mismatch), mismatch)
  for (const invalid of [{ ...status, pending: -1 }, { ...status, maxAttempts: 0 },
    { ...status, failures: [status.failures[0], status.failures[0]] },
    { ...status, failures: [{ ...status.failures[0], attempts: 9 }] },
    { ...status, failures: [{ ...status.failures[0], historicalAttempts: 1 }] },
    { ...status, failures: [{ ...status.failures[0], error: 'x'.repeat(2049) }] },
    { ...status, failures: [{ ...status.failures[0], errorCode: 'arbitrary remote error text' }] }])
    assert.throws(() => decodeMemoryIndexStatus(invalid))
  assert.equal(memoryIndexPath('agent/with space'), '/api/agents/agent%2Fwith%20space/memory-index')
})

test('recovery acknowledgement precedes result validation and has no replay or refresh mutation', async () => {
  let calls = 0, acknowledgements = 0
  await assert.rejects(retryMemoryIndexJobs(async <T>(path: string, init?: RequestInit) => {
    calls++
    assert.equal(path, '/api/agents/agent-a/memory-index/retry')
    assert.equal(init?.method, 'POST')
    assert.deepEqual(JSON.parse(init?.body as string), { sourceMessageIds: [sourceId] })
    return { retried: 0 } as T
  }, 'agent-a', [sourceId], () => acknowledgements++), /Recovery was acknowledged/)
  assert.equal(calls, 1)
  assert.equal(acknowledgements, 1)
})

test('invalid selection never sends a request and an HTTP failure never claims acknowledgement', async () => {
  let calls = 0, acknowledgements = 0
  const request = async <T>() => { calls++; throw new Error('Conflict') as T }
  for (const selection of [[], ['not-an-id'], [sourceId, sourceId]])
    await assert.rejects(retryMemoryIndexJobs(request, 'agent-a', selection, () => acknowledgements++))
  assert.equal(calls, 0)
  await assert.rejects(retryMemoryIndexJobs(request, 'agent-a', [sourceId], () => acknowledgements++), /Conflict/)
  assert.equal(calls, 1)
  assert.equal(acknowledgements, 0)
})

test('a failure names its conversation when the server sends it, whole or not at all, and its code reads in words', () => {
  const context = { conversationId: '22222222-2222-4222-8222-222222222222', conversationTitle: 'Plan', role: 'user', messageCreatedAt: '2026-10-05T01:00:00Z' }
  const current = { ...status, indexed: 1200, failures: [{ ...status.failures[0], ...context }] }
  assert.equal(decodeMemoryIndexStatus(current), current)
  for (const invalid of [{ ...current, indexed: -1 },
    { ...current, failures: [{ ...current.failures[0], role: 'tool' }] },
    { ...current, failures: [{ ...current.failures[0], messageCreatedAt: 'then' }] },
    { ...current, failures: [{ ...status.failures[0], conversationTitle: 'Plan' }] }])
    assert.throws(() => decodeMemoryIndexStatus(invalid), /Memory index/, JSON.stringify(invalid))
  assert.equal(memoryIndexFailureLabel('dimension_mismatch'), 'the provider serves a different vector size than its record')
  assert.equal(memoryIndexFailureLabel('http_503'), 'embedding provider answered HTTP 503')
  assert.equal(memoryIndexFailureLabel('some_new_code'), 'some new code')
})
