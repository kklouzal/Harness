import test from 'node:test'
import assert from 'node:assert/strict'
import { discoverDirectory, createDirectoryCommandRuntime, validateDirectoryCommand } from './directory-discovery.mjs'
import { createBoundedSerialQueue, serializeOutboundLine } from './bridge.mjs'

const command = { type: 'directory_channels', operationId: 'directory-op', scopeId: 'server' }
const channel = (id, type = 0, groupId = 'category') => ({ id, name: `Channel ${id}`, type, groupId })
const fixedDate = new Date('2026-10-25T00:00:00Z')
const controls = { isCurrent: () => true, now: () => fixedDate }
function fixture(channels = [channel('text'), channel('voice', 1)]) {
  let view = true, visible = []
  const calls = []
  const client = { user: { id: 'bot' }, permissions: () => ({ view_text: view }),
    can: () => view, visibleChannelIds: () => visible,
    fetchChannels: async scope => { calls.push(['channels', scope]); return channels },
    searchMembers: async (scope, query, options) => { calls.push(['users', scope, query, options]); return [] },
    joinVoice: () => assert.fail('discovery must not join or move voice'), leaveVoice: () => assert.fail('discovery must not leave voice'),
    fetchMembers: () => assert.fail('prefix search must not enumerate members'),
  }
  return { client, calls, setView: value => { view = value }, setVisible: value => { visible = value } }
}

test('directory projects only documented types and preserves unsupported entries and exact IDs', async () => {
  const f = fixture([channel('text'), channel('voice', 1), channel('forum', 4), channel('calendar', 2),
    channel('board', 3), channel('ticket', 5), channel('future', 127), channel('group-row', 0, ''), channel('self', 0, 'self')])
  const { data: result } = await discoverDirectory(f.client, command, controls)
  assert.equal(result.scopeId, 'server')
  assert.equal(result.observedAt, fixedDate.toISOString())
  assert.deepEqual(result.channels.map(row => row.kind), ['text', 'voice', 'forum', 'unsupported', 'unsupported', 'unsupported', 'unsupported', 'unsupported', 'unsupported'])
  assert.deepEqual(result.channels.map(row => row.canBind), [true, true, true, false, false, false, false, false, false])
  assert.equal(result.channels[6].nativeType, 127)
  assert.equal(result.channels[6].nativeConversationId, 'future')
  assert.equal(result.channels[7].parentId, null)
  assert.ok(result.channels[7].availabilityNote)
  assert.deepEqual(f.calls, [['channels', 'server']])
})

test('empty directory is a real empty server-filtered SDK response and missing channel names stay empty', async () => {
  assert.deepEqual((await discoverDirectory(fixture([]).client, command, controls)).data.channels, [])
  const row = channel('unnamed'); row.name = ''
  assert.equal((await discoverDirectory(fixture([row]).client, command, controls)).data.channels[0].name, '')
})

test('member prefix search is explicit, channel-scoped, capped and retains empty optional profile fields', async () => {
  const f = fixture()
  f.client.searchMembers = async (scope, query, options) => {
    assert.equal(scope, 'server'); assert.equal(query, 'Ali'); assert.equal(options.channelId, 'voice'); assert.equal(options.limit, 25)
    return [{ userId: 'stable-user', username: 'alice', displayName: '', nickname: '', isBot: false, icon: 'https://example.invalid/avatar.png' }]
  }
  const { data: result } = await discoverDirectory(f.client, { ...command, type: 'directory_users', query: 'Ali', channelId: 'voice' }, controls)
  assert.equal(result.query, 'Ali'); assert.equal(result.matchPolicy, 'prefix')
  assert.deepEqual(result.users, [{ nativeUserId: 'stable-user', username: 'alice', displayName: '', nickname: '', isBot: false, avatarUrl: 'https://example.invalid/avatar.png' }])
  await assert.rejects(discoverDirectory(f.client, { ...command, type: 'directory_users', query: 'Ali', channelId: 'foreign' }, controls), /not visible/)
  assert.throws(() => validateDirectoryCommand({ ...command, type: 'directory_users', query: '   ' }), /prefix/)
})

test('directory and prefix boundary limits fail explicitly instead of truncating or inventing users', async () => {
  await assert.rejects(discoverDirectory(fixture(Array(10_001).fill(channel('large'))).client, command, controls), /limit/)
  await assert.rejects(discoverDirectory(fixture([channel('duplicate'), channel('duplicate')]).client, command, controls), /duplicate/)
  const f = fixture()
  f.client.searchMembers = async () => Array(26).fill({ userId: 'user', username: '', displayName: '', nickname: '', isBot: false })
  await assert.rejects(discoverDirectory(f.client, { ...command, type: 'directory_users', query: 'x' }, controls), /result limit/)
  f.client.searchMembers = async () => [{ userId: 'user', username: '\0', displayName: '', nickname: '', isBot: false }]
  await assert.rejects(discoverDirectory(f.client, { ...command, type: 'directory_users', query: 'x' }, controls), /member search metadata/)
})

test('revocation, account identity and transport changes during awaited metadata cannot publish stale data', async () => {
  for (const change of ['view', 'identity', 'epoch']) {
    const f = fixture(); let current = true
    f.client.fetchChannels = async () => {
      if (change === 'view') f.setView(false)
      if (change === 'identity') f.client.user = { id: 'different-bot' }
      if (change === 'epoch') current = false
      return [channel('text')]
    }
    await assert.rejects(discoverDirectory(f.client, command, { isCurrent: () => current }), /visibility|connection changed/)
  }
})

test('directory SDK network wait does not hold voice readiness queue or synchronous command admission', async () => {
  const f = fixture(); let release, entered
  const gate = new Promise(resolve => { release = resolve }), started = new Promise(resolve => { entered = resolve })
  f.client.fetchChannels = async () => { entered(); await gate; return [channel('text')] }
  const queue = createBoundedSerialQueue(4), voice = createBoundedSerialQueue(16), events = [], epoch = { ready: true }
  const runtime = createDirectoryCommandRuntime(f.client, { enqueue: action => queue.run(action), getEpoch: () => epoch,
    isCurrent: () => true, emitResult: event => events.push(event), serialize: serializeOutboundLine, errorText: error => error.message })
  const task = runtime.handle(command)
  await started
  let ready = false
  await voice.run(() => { ready = true })
  assert.equal(ready, true)
  assert.equal(events.length, 0)
  release(); await task
  assert.equal(events[0].succeeded, true)
  runtime.close(); await runtime.settled()
  queue.close(); voice.close(); await queue.settled(); await voice.settled()
})

test('final native owner gate rejects reconnect/close after inner metadata fulfillment before publication', async () => {
  for (const stop of [false, true]) {
    const f = fixture(), events = []; let epoch = { ready: true }, checks = 0, runtime
    runtime = createDirectoryCommandRuntime(f.client, { enqueue: action => action(), getEpoch: () => epoch,
      isCurrent: () => {
        if (++checks === 2) queueMicrotask(() => { if (stop) runtime.close(); else epoch = { ready: true } })
        return true
      }, emitResult: event => events.push(event), serialize: serializeOutboundLine, errorText: error => error.message })
    await runtime.handle(command)
    assert.equal(events.length, 1)
    assert.equal(events[0].succeeded, false)
    assert.equal(events[0].data, undefined)
    runtime.close(); await runtime.settled()
  }
})

test('publication revalidates scope visibility and bot identity after inner metadata fulfillment', async () => {
  for (const type of ['directory_channels', 'directory_users']) {
    for (const change of ['revoke', 'shrink', 'identity']) {
      const f = fixture(), events = [], epoch = { ready: true }
      f.setVisible(['text', 'voice'])
      f.client.searchMembers = async () => [{ userId: 'user', username: 'alice', displayName: '', nickname: '', isBot: false }]
      let checks = 0
      const finalDiscoveryCheck = type === 'directory_users' ? 3 : 2
      const runtime = createDirectoryCommandRuntime(f.client, { enqueue: action => action(), getEpoch: () => epoch,
        isCurrent: () => {
          if (++checks === finalDiscoveryCheck) queueMicrotask(() => {
            if (change === 'revoke') { f.setView(false); f.setVisible([]) }
            if (change === 'shrink') f.setVisible(['text'])
            if (change === 'identity') f.client.user = { id: 'different-bot' }
          })
          return true
        }, emitResult: event => events.push(event), serialize: serializeOutboundLine, errorText: error => error.message })
      await runtime.handle({ ...command, type, query: 'Ali' })
      assert.equal(events.length, 1, `${type}/${change}`)
      assert.equal(events[0].succeeded, false, `${type}/${change}`)
      assert.equal(events[0].data, undefined, `${type}/${change}`)
      assert.match(events[0].error, /visibility|connection changed/, `${type}/${change}`)
      runtime.close(); await runtime.settled()
    }
  }
})

test('native directory admission remains bounded while actual SDK work is unresolved', async () => {
  const f = fixture(); let release
  const gate = new Promise(resolve => { release = resolve })
  f.client.fetchChannels = async () => { await gate; return [] }
  const queue = createBoundedSerialQueue(4), events = [], epoch = { ready: true }
  const runtime = createDirectoryCommandRuntime(f.client, { enqueue: action => queue.run(action), getEpoch: () => epoch,
    isCurrent: () => true, emitResult: event => events.push(event), serialize: serializeOutboundLine, errorText: error => error.message })
  const work = Array.from({ length: 4 }, (_, index) => runtime.handle({ ...command, operationId: `op-${index}` }))
  await runtime.handle({ ...command, operationId: 'overflow' })
  assert.equal(events[0].succeeded, false); assert.match(events[0].error, /full/)
  runtime.close(); release(); await Promise.all(work); await runtime.settled()
  queue.close(); await queue.settled()
  assert.equal(events.filter(event => event.succeeded).length, 0)
})
