import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import {
  attributeRejection,
  activityReactions,
  controlEnvelope,
  cloakAttachmentKind,
  describeUnavailableAttachments,
  enterSubconversation,
  fatalEnvelope,
  inboundEnvelope,
  matchesActivityMessage,
  observeRawMessage,
  parseStartup,
  parseDirectControl,
  readyEnvelope,
  reconcileActivityReactions,
  splitForSend,
  validateSendCommand,
  validateActivityCommand,
  validateTypingCommand,
} from './bridge.mjs'

test('Cloak file tokens degrade explicitly until bot file transfer is available', () => {
  assert.equal(
    describeUnavailableAttachments('See [file:file-id:report.pdf] please'),
    'See [Cloak file attachment “report.pdf” is not available to bots with the current Cloak SDK.] please',
  )
  assert.equal(cloakAttachmentKind('photo.webp'), 'image')
  assert.equal(cloakAttachmentKind('movie.MP4'), 'video')
  assert.equal(cloakAttachmentKind('voice.opus'), 'audio')
  assert.equal(cloakAttachmentKind('active.svg'), 'file')
  assert.equal(describeUnavailableAttachments('ordinary text'), 'ordinary text')
})

test('startup rejects insecure gateways unless explicitly enabled', () => {
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'not-a-token',
    keystorePath: '/state/keys.json' }), /Invalid Cloak bridge startup/)
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'a..secret',
    keystorePath: '/state/keys.json' }), /Invalid Cloak bridge startup/)
  assert.equal(parseStartup({ mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', gatewayUrl: null }).gatewayUrl, undefined)
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', gatewayUrl: 'ws://cloak.local:2001' }), /must use wss/)
  assert.equal(parseStartup({ mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', gatewayUrl: 'ws://cloak.local:2001',
    allowInsecure: true }).gatewayUrl, 'ws://cloak.local:2001')
})

test('fatal startup classifies terminal login rejections', () => {
  const rejected = Object.assign(new Error('Bot login failed (code -2)'), { loginCode: -2 })
  assert.deepEqual(fatalEnvelope(rejected), {
    type: 'fatal', category: 'credentials_rejected', error: 'Bot login failed (code -2)',
  })
  const outdated = Object.assign(new Error('SDK below backend minimum'), { loginCode: -12 })
  assert.equal(fatalEnvelope(outdated).category, 'sdk_outdated')
  assert.equal(fatalEnvelope(new Error('socket unavailable')).category, 'unavailable')
})

test('ready identity falls back to the bot id when Cloak omits its username', () => {
  assert.deepEqual(readyEnvelope({ id: 'bot-id', username: '' }), {
    type: 'ready', botId: 'bot-id', displayName: 'bot-id',
  })
  assert.equal(readyEnvelope({ id: 'bot-id', username: 'Harness' }).displayName, 'Harness')
})

test('outbound commands enforce Cloak DM and server-channel topology', () => {
  const base = { deliveryId: 'delivery', content: 'hello', conversationId: 'conversation',
    threadId: null, groupId: null }
  assert.equal(validateSendCommand({ ...base, conversationKind: 'direct',
    scopeId: null, targetUserId: 'user' }).targetUserId, 'user')
  assert.equal(validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, groupId: 'group' }).scopeId, 'server')
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'direct',
    scopeId: 'server', targetUserId: 'user' }), /Invalid direct/)
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'direct',
    scopeId: null, targetUserId: 'user', threadId: 'post' }), /Invalid direct/)
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: null, targetUserId: null }), /Invalid group/)
  assert.equal(validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, threadId: 'post' }).threadId, 'post')
})

test('typing commands require an exact server-channel target and boolean state', () => {
  const command = { indicatorId: 'indicator', scopeId: 'server',
    conversationId: 'channel', groupId: 'group', isTyping: true }
  assert.equal(validateTypingCommand(command), command)
  assert.throws(() => validateTypingCommand({ ...command, scopeId: null }),
    /Invalid Cloak typing/)
  assert.throws(() => validateTypingCommand({ ...command, isTyping: 'true' }),
    /Invalid Cloak typing/)
  assert.throws(() => validateTypingCommand({ ...command, groupId: '' }),
    /Invalid Cloak typing/)
})

test('activity commands map phases, delay, digits, and overflow exactly', () => {
  const command = { activityId: 'activity', scopeId: 'server', conversationId: 'channel',
    groupId: 'group', messageId: 'message', userId: 'user',
    occurredAt: '2026-01-02T03:04:05Z', phase: 'thinking',
    isProviderDelayed: false, activeSubagentCount: 0 }
  assert.equal(validateActivityCommand(command), command)
  assert.deepEqual(activityReactions(command), ['🧠'])
  assert.deepEqual(activityReactions({ ...command, phase: 'using_tools',
    isProviderDelayed: true, activeSubagentCount: 3 }), ['🛠️', '⏳', '3️⃣'])
  assert.deepEqual(activityReactions({ ...command, phase: null,
    activeSubagentCount: 10 }), ['9️⃣', '➕'])
  assert.deepEqual(activityReactions({ ...command, phase: null,
    activeSubagentCount: 0 }), [])
  assert.throws(() => validateActivityCommand({ ...command, phase: 'cloak-specific' }),
    /Invalid Cloak activity/)
  assert.throws(() => validateActivityCommand({ ...command, activeSubagentCount: -1 }),
    /Invalid Cloak activity/)
  const message = { isDM: false, messageId: 'message', serverId: 'server',
    channelId: 'channel', authorId: 'user' }
  assert.equal(matchesActivityMessage(command, message), true)
  assert.equal(matchesActivityMessage(command, { ...message, authorId: 'other' }), false)
  assert.equal(matchesActivityMessage(command, { ...message, channelId: 'other' }), false)
})

test('activity reconciliation edits only the bot-owned activity set and converges duplicates', async () => {
  const operations = []
  const message = {
    unreact: async (reaction) => {
      operations.push(['remove', reaction])
      if (reaction === '👀') throw Object.assign(new Error('already absent'), { code: -7 })
    },
    react: async (reaction) => {
      operations.push(['add', reaction])
      if (reaction === '2️⃣') throw Object.assign(new Error('already present'), { code: -6 })
    },
  }
  const applied = await reconcileActivityReactions(
    message, new Set(['👀', '1️⃣']), ['🧠', '2️⃣'])
  assert.deepEqual(operations, [
    ['remove', '👀'], ['remove', '1️⃣'], ['add', '🧠'], ['add', '2️⃣'],
  ])
  assert.deepEqual([...applied], ['🧠', '2️⃣'])
})

test('unknown recovered activity state removes every stale reserved reaction', async () => {
  const removed = []
  const added = []
  const applied = await reconcileActivityReactions({
    unreact: async (reaction) => removed.push(reaction),
    react: async (reaction) => added.push(reaction),
  }, null, ['🧠', '2️⃣'])
  assert.equal(removed.includes('🧠'), false)
  assert.equal(removed.includes('2️⃣'), false)
  assert.equal(removed.includes('👀'), true)
  assert.equal(removed.includes('✍️'), true)
  assert.equal(removed.includes('1️⃣'), true)
  assert.equal(removed.includes('➕'), true)
  assert.deepEqual(added, ['🧠', '2️⃣'])
  assert.deepEqual([...applied], ['🧠', '2️⃣'])
})

test('inbound envelope preserves opaque ids and direct-message topology', () => {
  const event = inboundEnvelope({ content: 'hello', authorId: 'user', authorName: 'User',
    messageId: 'message', serverId: null, channelId: 'dm', isDM: true,
    createdAt: new Date('2026-01-02T03:04:05Z') })
  assert.deepEqual(event, { type: 'inbound', eventKey: 'message:message', kind: 'message',
    messageId: 'message', scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', userId: 'user', userDisplayName: 'User', content: 'hello',
    occurredAt: '2026-01-02T03:04:05.000Z', groupId: null })
})

test('raw live-message container ids become bounded native sub-conversations', () => {
  const locations = new Map()
  const frame = Array(25).fill(null)
  frame[0] = 1
  frame[5] = 'message'
  frame[11] = 'forum'
  frame[24] = 'post'
  assert.deepEqual(observeRawMessage(frame, locations), {
    messageId: 'message', nativeSubconversationId: 'post',
  })
  assert.equal(locations.get('message'), 'post')
  assert.equal(observeRawMessage([1, null], locations), null)
  assert.equal(inboundEnvelope({ content: 'hello', authorId: 'user', authorName: 'User',
    messageId: 'message', serverId: 'server', channelId: 'forum', isDM: false,
    createdAt: new Date('2026-01-02T03:04:05Z') }, 'group', 'post').threadId, 'post')
})

test('forum targeting uses the documented raw post-entry operation and parent cursor', async () => {
  const calls = []
  const activeClient = { raw: { request: async (...args) => {
    calls.push(args)
    return [1, 'post-id']
  } } }
  const command = { scopeId: 'server-id', conversationId: 'forum-id',
    threadId: 'post-id', groupId: 'group-id' }
  await enterSubconversation(activeClient, command)
  assert.deepEqual(calls, [[
    [751, 'server-id', 'forum-id', 'post-id'], 751,
    { serverId: 'server-id', channelId: 'forum-id', groupId: 'group-id', timeoutMs: 8_000 },
  ]])
  await assert.rejects(() => enterSubconversation(activeClient,
    { ...command, threadId: 'other-post' }), /different forum post/)
})

test('channel controls translate Cloak syntax into provider-neutral operations', () => {
  assert.deepEqual(parseDirectControl('/new'), { kind: 'start_fresh', argument: null })
  assert.deepEqual(parseDirectControl('/STOP'), { kind: 'cancel', argument: null })
  assert.deepEqual(parseDirectControl('/cancel'), { kind: 'cancel', argument: null })
  assert.deepEqual(parseDirectControl('/model provider/model name'),
    { kind: 'model', argument: 'provider/model name' })
  assert.deepEqual(parseDirectControl('/think high'), { kind: 'think', argument: 'high' })
  assert.deepEqual(parseDirectControl('/status'), { kind: 'status', argument: null })
  assert.deepEqual(parseDirectControl('/help'), { kind: 'help', argument: null })
  assert.equal(parseDirectControl('/new extra'), null)
  assert.equal(parseDirectControl('/unknown'), null)

  const msg = { content: '/model next', authorId: 'user', authorName: 'User',
    messageId: 'command', serverId: null, channelId: 'dm', isDM: true,
    createdAt: new Date('2026-01-02T03:04:05Z') }
  assert.deepEqual(controlEnvelope(msg, null, 'model', 'next'), {
    type: 'inbound', eventKey: 'message:command', kind: 'model', messageId: 'command',
    scopeId: null, conversationId: 'dm', threadId: null, conversationKind: 'direct',
    userId: 'user', userDisplayName: 'User', content: 'next',
    occurredAt: '2026-01-02T03:04:05.000Z', groupId: null,
  })
})

test('rejection attribution fails closed when more than one send matches', () => {
  const one = [{ deliveryId: 'one', at: 100, serverId: 's', channelId: 'c' }]
  assert.equal(attributeRejection({ serverId: 's', channelId: 'c' }, one, 200), 'one')
  assert.equal(attributeRejection({ serverId: 's', channelId: 'post' }, [
    { ...one[0], threadId: 'post' }], 200), 'one')
  assert.equal(attributeRejection({ serverId: null, channelId: null }, [
    ...one, { deliveryId: 'two', at: 150, serverId: 's', channelId: 'c' }], 200), null)
  assert.equal(attributeRejection({ serverId: 's', channelId: 'c' }, one, 31_000), null)
})

test('large outbound text is split on unicode boundaries within the byte ceiling', () => {
  const chunks = splitForSend(`ab😀cd😀ef`, 6)
  assert.deepEqual(chunks, ['ab😀', 'cd😀', 'ef'])
  assert.ok(chunks.every((chunk) => Buffer.byteLength(chunk, 'utf8') <= 6))
  assert.deepEqual(splitForSend('abc', 1), ['a', 'b', 'c'])
  assert.throws(() => splitForSend('😀', 3), /cannot contain one Unicode character/)
})

test('a fatal startup closes even while the supervisor keeps its stdin pipe open', async () => {
  const child = spawn(process.execPath, ['bridge.mjs'], { cwd: import.meta.dirname,
    stdio: ['pipe', 'pipe', 'pipe'] })
  child.stdin.write('{"mode":"invalid"}\n')
  const timeout = setTimeout(() => child.kill('SIGKILL'), 2_000)
  const [code] = await once(child, 'exit')
  clearTimeout(timeout)
  assert.equal(code, 1)
})
