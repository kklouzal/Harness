import test from 'node:test'
import assert from 'node:assert/strict'
import { CloakActionError } from '@cloak-software/bot-sdk'
import { MAX_NOTICE_CHARS, executeNotice, validNoticeCommand } from './bridge.mjs'

// Provider-outage notices (docs/channels.md#provider-outages): one plain bot message, posted once and deleted later.

const sentAt = new Date('2026-11-08T14:03:00.000Z')

function groupPost(overrides = {}) {
  return { type: 'notice', operationId: 'op-1', action: 'post', conversationKind: 'group', scopeId: 'server',
    conversationId: 'channel', content: 'TensorFold is not responding (since 14:03 UTC).', ...overrides }
}

function groupDelete(overrides = {}) {
  return { type: 'notice', operationId: 'op-2', action: 'delete', conversationKind: 'group', scopeId: 'server',
    conversationId: 'channel', messageId: 'notice', sentAt: sentAt.toISOString(), ...overrides }
}

function botMessage(overrides = {}) {
  const message = { messageId: 'notice', authorId: 'bot', createdAt: sentAt, isDM: false, serverId: 'server',
    channelId: 'channel', deleted: 0, async delete() { message.deleted++ }, ...overrides }
  return message
}

test('notice commands are bounded and target exactly one Cloak conversation', () => {
  assert.equal(validNoticeCommand(groupPost()), true)
  assert.equal(validNoticeCommand(groupPost({ threadId: 'thread', groupId: 'group' })), true)
  assert.equal(validNoticeCommand(groupPost({ conversationKind: 'direct', scopeId: undefined, targetUserId: 'peer' })), true)
  assert.equal(validNoticeCommand(groupDelete()), true)
  assert.equal(validNoticeCommand(groupDelete({ sentAt: undefined })), true)
  for (const invalid of [
    groupPost({ content: 'x'.repeat(MAX_NOTICE_CHARS + 1) }),
    groupPost({ content: '' }),
    groupPost({ messageId: 'notice' }),
    groupPost({ action: 'edit' }),
    groupPost({ scopeId: undefined }),
    groupPost({ targetUserId: 'peer' }),
    groupPost({ conversationKind: 'direct', targetUserId: 'peer' }),
    groupPost({ conversationKind: 'direct', scopeId: undefined }),
    groupPost({ operationId: undefined }),
    groupDelete({ messageId: undefined }),
    groupDelete({ content: 'text' }),
    groupDelete({ sentAt: 'not a time' }),
  ]) assert.equal(validNoticeCommand(invalid), false, JSON.stringify(invalid))
})

test('a notice is posted as an acknowledged plain message that mentions nobody', async () => {
  const sends = []
  const client = { user: { id: 'bot' }, async send(...args) { sends.push(args); return botMessage() } }
  const cache = new Map()
  const result = await executeNotice(groupPost(), client, cache)
  assert.deepEqual(result, { messageId: 'notice', sentAt: sentAt.toISOString() })
  assert.equal(sends.length, 1)
  const [server, channel, content, options] = sends[0]
  assert.deepEqual([server, channel, content], ['server', 'channel', 'TensorFold is not responding (since 14:03 UTC).'])
  assert.deepEqual(options, { ack: true, ackTimeoutMs: 15_000 })
  assert.equal(cache.has('notice'), true)

  // A fixed thread and a channel group are carried; still no mentions and no reply.
  const threaded = []
  const threadClient = { user: { id: 'bot' }, threadParent: () => 'channel',
    async send(...args) { threaded.push(args); return botMessage({ channelId: 'thread' }) } }
  await executeNotice(groupPost({ threadId: 'thread', groupId: 'group' }), threadClient, new Map())
  assert.deepEqual(threaded[0][3], { groupId: 'group', threadId: 'thread', ack: true, ackTimeoutMs: 15_000 })

  // A DM goes to its peer.
  const dms = []
  const dmClient = { user: { id: 'bot' },
    async sendDM(...args) { dms.push(args); return botMessage({ isDM: true, serverId: null, channelId: 'dm' }) } }
  await executeNotice(groupPost({ conversationKind: 'direct', scopeId: undefined, conversationId: 'dm', targetUserId: 'peer' }),
    dmClient, new Map())
  assert.deepEqual(dms[0].slice(0, 2), ['peer', 'TensorFold is not responding (since 14:03 UTC).'])
})

test('a post that fails or returns a mismatched receipt is reported with its retry class', async () => {
  const refused = { user: { id: 'bot' }, async send() { throw new CloakActionError(1, -7, 'denied') } }
  await assert.rejects(executeNotice(groupPost(), refused, new Map()), (reason) => reason.retryable === false)
  const dropped = { user: { id: 'bot' }, async send() { throw new Error('socket closed') } }
  await assert.rejects(executeNotice(groupPost(), dropped, new Map()), (reason) => reason.retryable === true)
  const elsewhere = { user: { id: 'bot' }, async send() { return botMessage({ channelId: 'other' }) } }
  const cache = new Map()
  await assert.rejects(executeNotice(groupPost(), elsewhere, cache))
  assert.equal(cache.size, 0)
  await assert.rejects(executeNotice(groupPost({ content: undefined }), elsewhere, cache), (reason) => reason.retryable === false)
  await assert.rejects(executeNotice(groupPost(), { user: null }, cache), (reason) => reason.retryable === true)
})

test('a notice is deleted from the cache or, after a restart, found again; only the bot\'s own message', async () => {
  // Posted by this process: deleted without a history read.
  const cached = botMessage()
  const noHistory = { user: { id: 'bot' }, capabilities: () => ({}), async fetchMessages() { assert.fail('the cached message is used') } }
  await executeNotice(groupDelete(), noHistory, new Map([['notice', cached]]))
  assert.equal(cached.deleted, 1)

  // After a restart: read around its send time.
  const fetched = botMessage()
  const history = { user: { id: 'bot' }, capabilities: () => ({}), async fetchMessages(server, channel, options) {
    assert.deepEqual([server, channel, options.around?.toISOString()], ['server', 'channel', sentAt.toISOString()])
    return [botMessage({ messageId: 'other' }), fetched]
  } }
  assert.deepEqual(await executeNotice(groupDelete(), history, new Map()), {})
  assert.equal(fetched.deleted, 1)

  // A point read where the SDK offers one; a DM through its peer.
  const point = botMessage()
  await executeNotice(groupDelete(), { user: { id: 'bot' }, capabilities: () => ({ fetchMessage: true }),
    async fetchMessage(server, channel, id) { assert.deepEqual([server, channel, id], ['server', 'channel', 'notice']); return point } },
  new Map())
  assert.equal(point.deleted, 1)
  const dm = botMessage({ isDM: true, serverId: null })
  await executeNotice(groupDelete({ conversationKind: 'direct', scopeId: undefined, targetUserId: 'peer' }),
    { user: { id: 'bot' }, capabilities: () => ({}), async fetchDmMessages(peer) { assert.equal(peer, 'peer'); return [dm] } }, new Map())
  assert.equal(dm.deleted, 1)

  // Already gone (not found, or the delete says so): done, so Core clears its record.
  assert.deepEqual(await executeNotice(groupDelete(), { ...history, async fetchMessages() { return [] } }, new Map()), {})
  const vanished = botMessage({ async delete() { throw new CloakActionError(92, -5, 'not found') } })
  assert.deepEqual(await executeNotice(groupDelete(), noHistory, new Map([['notice', vanished]])), {})

  // Someone else's message with that id is never deleted.
  const foreign = botMessage({ authorId: 'someone' })
  await assert.rejects(executeNotice(groupDelete(), { ...history, async fetchMessages() { return [foreign] } }, new Map()),
    (reason) => reason.retryable === false)
  assert.equal(foreign.deleted, 0)

  // A transient failure is retryable and keeps the cached message; a refusal is not.
  const flaky = botMessage({ async delete() { throw new Error('socket closed') } })
  const cache = new Map([['notice', flaky]])
  await assert.rejects(executeNotice(groupDelete(), noHistory, cache), (reason) => reason.retryable === true)
  assert.equal(cache.has('notice'), true)
  const denied = botMessage({ async delete() { throw new CloakActionError(92, -7, 'denied') } })
  await assert.rejects(executeNotice(groupDelete(), noHistory, new Map([['notice', denied]])), (reason) => reason.retryable === false)
})
