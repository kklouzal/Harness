import assert from 'node:assert/strict'
import test from 'node:test'
import { readMcpElicitation, type McpToolProgress } from './mcp.ts'
import { createMcpLiveStore, hostedToolExecutionIds } from './mcpLiveActivity.ts'
import { ApiError } from './appApi.ts'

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
  assert.equal(store.answers.read('mcp', id(40))?.conversationId, id(5))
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
  assert.equal(store.answers.read('mcp', id(41))?.conversationId, id(6))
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

test('an answer stays in flight through placement changes and cannot settle a new visit to the same conversation', async () => {
  const held = Promise.withResolvers<unknown>()
  const urls: string[] = []
  const store = createMcpLiveStore(async <T>(url: string) => {
    urls.push(url)
    return await held.promise as T
  })
  const item = request(51, id(47))
  const show = (hosted: boolean) => store.setElicitations(id(5), [item], new Set(hosted ? [item.toolExecutionId] : []))
  show(false)
  const original = store.answers.read('mcp', item.id)!
  const respond = () => store.answers.send('mcp', item.id, original, (chat, prompt) => chat + '/' + prompt,
    'accept', { action: 'accept' }, () => 'Answer sent', Symbol())
  const pending = respond()
  show(true)
  assert.equal(store.answers.read('mcp', item.id)?.state.phase, 'sending')
  await respond()
  assert.deepEqual(urls, [id(5) + '/' + item.id])
  store.setDeviceConfirmations(id(6), [], new Set())
  assert.equal(store.answers.read('mcp', item.id), null)
  assert.deepEqual(store.elicitations(item.toolExecutionId), [])
  show(true)
  held.resolve({ id: item.id, status: 'accepted' })
  await pending
  assert.equal(store.answers.read('mcp', item.id)?.state.phase, 'ready')
})

test('a refusal moving between tool rows remains visible without retaining submitted values', async () => {
  const result = Promise.withResolvers<never>()
  const store = createMcpLiveStore(() => result.promise)
  const item = request(51, id(47))
  const origin = Symbol()
  store.setElicitations(id(5), [item], new Set())
  const previous = store.answers.read('mcp', item.id)!
  const sending = store.answers.send('mcp', item.id, previous, () => '/answer', 'accept', { content: 'private' }, () => 'Answer sent', origin)
  store.setElicitations(id(5), [item], new Set([item.toolExecutionId]))
  const refusal = new ApiError('The server refused private data', 400)
  result.reject(refusal)
  assert.equal(await sending, refusal)
  const moved = store.answers.read('mcp', item.id)!
  assert.deepEqual(moved.state, { phase: 'ready', refusedFor: origin })
  assert.doesNotMatch(JSON.stringify(moved), /private/)
})

test('an uncertain answer can only be checked by GET, and reopening after a confirmed pending result is explicit', async () => {
  const item = request(51, id(47))
  const reads = [{ id: id(99), status: 'declined' }, { id: item.id, status: 'constructor' }, { id: item.id, status: 'pending' }]
  const methods: string[] = []
  const store = createMcpLiveStore(async <T>(_path: string, init?: RequestInit) => {
    methods.push(init?.method ?? 'GET')
    if (init?.method === 'POST') throw new TypeError('Lost response')
    assert.equal(init?.cache, 'no-store')
    return reads.shift() as T
  })
  store.setElicitations(id(5), [item], new Set())
  const current = () => store.answers.read('mcp', item.id)!
  const route = () => '/answer'
  await store.answers.send('mcp', item.id, current(), route, 'decline', { action: 'decline' }, () => 'Declined', Symbol())
  assert.equal(current().state.phase, 'unknown')
  store.answers.review('mcp', item.id, current())
  await store.answers.send('mcp', item.id, current(), route, 'decline', { action: 'decline' }, () => 'Declined', Symbol())
  for (const state of ['unknown', 'unknown', 'pending']) {
    const record = current()
    const check = () => store.answers.check('mcp', item.id, record, route, { declined: 'Declined' })
    await Promise.all([check(), check()])
    assert.equal(current().state.phase, state)
  }
  store.answers.review('mcp', item.id, current())
  assert.equal(current().state.phase, 'ready')
  assert.deepEqual(methods, ['POST', 'GET', 'GET', 'GET'])
})
