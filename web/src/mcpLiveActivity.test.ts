import assert from 'node:assert/strict'
import test from 'node:test'
import { readMcpElicitation, type McpToolProgress } from './mcp.ts'
import { createMcpLiveStore, hostedToolExecutionIds } from './mcpLiveActivity.ts'

const id = (n: number) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const request = (n: number, toolExecutionId: string, expiresAt = '2026-10-26T09:10:00Z') => readMcpElicitation({
  id: id(n), serverId: id(1), serverName: 'github', runId: id(31), toolExecutionId, toolName: 'create_issue', mode: 'url',
  message: 'Approve the device.', fields: null, url: 'https://github.com/login/device', createdAt: '2026-10-26T09:00:00Z', expiresAt,
})
const progress = (toolExecutionId: string, sequence: number): McpToolProgress => ({ conversationId: id(5), runId: id(31), sequence,
  toolExecutionId, progress: sequence, total: null, message: null })
const unusedRequest = (() => { throw new Error('no request in this test') }) as never

test('elicitations sit beside a shown tool call, others at the end of the live tail', () => {
  const store = createMcpLiveStore(unusedRequest)
  let notified = 0
  store.subscribe(() => { notified++ })
  const [beside, alone] = [request(40, id(32)), request(41, id(99))]
  store.setElicitations(id(5), [beside, alone], new Set([id(32)]))
  assert.equal(notified, 1)
  assert.equal(store.conversationId(), id(5))
  assert.deepEqual(store.elicitations(id(32)).map(item => item.id), [id(40)])
  assert.deepEqual(store.unhosted().map(item => item.id), [id(41)])
  assert.deepEqual(store.elicitations(id(99)), [])
  // An equal snapshot (new decoded copies) changes nothing and keeps the arrays subscribers compare.
  const group = store.elicitations(id(32)), tail = store.unhosted()
  store.setElicitations(id(5), [request(40, id(32)), request(41, id(99))], new Set([id(32)]))
  assert.equal(notified, 1)
  assert.equal(store.elicitations(id(32)), group)
  assert.equal(store.unhosted(), tail)
  // Its tool call scrolls into the transcript: the request moves beside it.
  store.setElicitations(id(5), [beside, alone], new Set([id(32), id(99)]))
  assert.equal(notified, 2)
  assert.deepEqual(store.unhosted(), [])
  assert.equal(store.elicitations(id(32)), group, 'an unchanged group keeps its array')
  // The snapshot drops a request: its card disappears.
  store.setElicitations(id(5), [alone], new Set([id(32), id(99)]))
  assert.deepEqual(store.elicitations(id(32)), [])
  assert.equal(notified, 3)
  // Another conversation is a change even with the same requests.
  store.setElicitations(id(6), [alone], new Set([id(32), id(99)]))
  assert.equal(store.conversationId(), id(6))
  assert.equal(notified, 4)
})

test('progress notifies only on change and clears on reconnect', () => {
  const store = createMcpLiveStore(unusedRequest)
  let notified = 0
  const unsubscribe = store.subscribe(() => { notified++ })
  store.applyProgress(progress(id(32), 2))
  assert.equal(store.progress(id(32))?.sequence, 2)
  store.applyProgress(progress(id(32), 1))
  assert.equal(notified, 1, 'an older report is ignored')
  store.retainProgress([{ id: id(32), status: 'running' }], [{ id: id(31), status: 'running' }])
  assert.equal(notified, 1)
  store.retainProgress([{ id: id(32), status: 'failed' }], [{ id: id(31), status: 'running' }])
  assert.equal(store.progress(id(32)), null)
  assert.equal(notified, 2)
  store.applyProgress(progress(id(33), 1))
  store.clearProgress()
  assert.equal(store.progress(id(33)), null)
  assert.equal(notified, 4)
  store.clearProgress()
  assert.equal(notified, 4, 'clearing nothing notifies nobody')
  unsubscribe()
  store.applyProgress(progress(id(33), 2))
  assert.equal(notified, 4)
})

test('hosted tool executions are the transcript window’s non-rewound tool rows', () => {
  const ids = hostedToolExecutionIds([
    { kind: 'message' },
    { kind: 'tool-group', tools: [{ id: 'a' }, { id: 'b', rewound: true }] },
    { kind: 'tool-group', tools: [{ id: 'c' }] },
  ])
  assert.deepEqual([...ids], ['a', 'c'])
})
