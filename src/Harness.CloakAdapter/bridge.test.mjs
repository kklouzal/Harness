import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import {
  attributeRejection,
  fatalEnvelope,
  inboundEnvelope,
  parseStartup,
  readyEnvelope,
  splitForSend,
  validateSendCommand,
  validateTypingCommand,
} from './bridge.mjs'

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
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: null, targetUserId: null }), /Invalid group/)
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, threadId: 'thread' }), /Invalid Cloak send/)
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

test('inbound envelope preserves opaque ids and direct-message topology', () => {
  const event = inboundEnvelope({ content: 'hello', authorId: 'user', authorName: 'User',
    messageId: 'message', serverId: null, channelId: 'dm', isDM: true,
    createdAt: new Date('2026-01-02T03:04:05Z') })
  assert.deepEqual(event, { type: 'inbound', eventKey: 'message:message', kind: 'message',
    messageId: 'message', scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', userId: 'user', userDisplayName: 'User', content: 'hello',
    occurredAt: '2026-01-02T03:04:05.000Z', groupId: null })
})

test('rejection attribution fails closed when more than one send matches', () => {
  const one = [{ deliveryId: 'one', at: 100, serverId: 's', channelId: 'c' }]
  assert.equal(attributeRejection({ serverId: 's', channelId: 'c' }, one, 200), 'one')
  assert.equal(attributeRejection({ serverId: null, channelId: null }, [
    ...one, { deliveryId: 'two', at: 150, serverId: 's', channelId: 'c' }], 200), null)
  assert.equal(attributeRejection({ serverId: 's', channelId: 'c' }, one, 31_000), null)
})

test('large outbound text is split on unicode boundaries within the byte ceiling', () => {
  const chunks = splitForSend(`ab😀cd😀ef`, 6)
  assert.deepEqual(chunks, ['ab😀', 'cd😀', 'ef'])
  assert.ok(chunks.every((chunk) => Buffer.byteLength(chunk, 'utf8') <= 6))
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
