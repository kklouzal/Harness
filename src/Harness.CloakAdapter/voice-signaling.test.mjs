import test from 'node:test'
import assert from 'node:assert/strict'
import { ChannelType, Client, Op } from '@cloak-software/bot-sdk'
import { ensureVoiceSession, parseStartup, releaseVoiceMediaAfterDisconnect, restoreVoiceMediaAfterRejoin,
  validateVoiceEndpoint } from './bridge.mjs'

const regionalJoin = (index, advertised = 'wss://regional-sfu.example.test') =>
  [1, `fixture-media-token-${index}`, null, advertised, `fixture-region-${index}`]

function fixture(t, { advertised = 'wss://regional-sfu.example.test', override, joins, channels, select = () => 1 } = {}) {
  const requests = []
  const replies = joins ?? [regionalJoin(1, advertised)]
  let deliver = null
  const client = new Client({
    token: 'fixture.token.secret',
    ...(override ? { livekitUrl: override } : {}),
    internals: {
      transportFactory: (options) => {
        deliver = options.onFrame
        return {
          waitFor(op) {
            if (op === Op.RETRIEVE_SERVER_CHANNELS && channels)
              return { promise: Promise.resolve(channels), cancel() {} }
            if (op === Op.SEND_VOICE_CHANNEL_DATA) return { promise: Promise.resolve([]) }
            throw new Error('Unexpected offline SDK waiter')
          },
          async request(frame) {
            requests.push(frame)
            if (frame[0] === Op.UPDATE_CURRENT_SERVER) return select(frame[1])
            if (frame[0] === Op.UPDATE_CURRENT_VOICE_CHANNEL_AND_SERVER)
              return frame[1] === -1 ? [1] : replies.shift()
            throw new Error('Unexpected offline SDK request')
          },
          async close() {},
        }
      },
      keyManagerFactory: () => ({ async flush() {} }),
    },
  })
  t.after(() => client.destroy())
  return { client, requests, frame: value => deliver(value) }
}

const voiceFrames = requests => requests.filter(frame => frame[0] === Op.UPDATE_CURRENT_VOICE_CHANNEL_AND_SERVER)
const nextEvent = (client, name) => new Promise(resolve => client.once(name, resolve))

test('SDK op-801 rehome rejoins a fresh regional seat that reaches the media handoff', async t => {
  const { client, requests, frame } = fixture(t, { joins: [
    regionalJoin(1), regionalJoin(2, 'wss://moved-sfu.example.test')] })
  const config = parseStartup({ mode: 'runtime', token: 'fixture.token.secret',
    keystorePath: '/tmp/fixture-keys.json', mediaRoot: '/tmp/fixture-voice', commands: [],
    inboundAttachmentMaxBytes: 25 * 1024 * 1024,
  outboundAttachmentLimits: { maxFiles: 8, maxFileBytes: 10 * 1024 * 1024, maxTotalBytes: 25 * 1024 * 1024 } })
  assert.equal(config.livekitUrl, undefined, 'hosted startup must not override server routing')
  const first = await client.joinVoice('server', 'channel', { groupId: 'group' })
  assert.equal(first.url, 'wss://regional-sfu.example.test')
  assert.equal(first.regionId, 'fixture-region-1')
  const rejoined = nextEvent(client, 'voiceRejoined')
  frame([Op.VOICE_REHOME, 'channel', 'fixture-region-2'])
  const { previous, connection, reason } = await rejoined
  assert.equal(reason, 'rehome')
  assert.equal(previous, first)
  assert.notEqual(connection, first)
  assert.equal(client.voiceConnection(), connection)
  assert.equal(connection.token, 'fixture-media-token-2')
  assert.deepEqual(voiceFrames(requests).map(value => value[1]), ['channel', -1, 'channel'])
  // Media attached with the previous token is dead: Harness re-attaches the new seat.
  const handoff = []
  assert.equal(await restoreVoiceMediaAfterRejoin(client, connection, () => first,
    async () => handoff.push('detach'),
    async current => handoff.push({ url: validateVoiceEndpoint(current.url), token: current.token })), true)
  assert.deepEqual(handoff, ['detach', { url: 'wss://moved-sfu.example.test', token: 'fixture-media-token-2' }])
})

test('a failed SDK rejoin is voiceLost and releases the dead media without a membership', async t => {
  const { client, frame } = fixture(t, { joins: [regionalJoin(1), [-6]] })
  const first = await client.joinVoice('server', 'channel', { groupId: 'group' })
  const lost = nextEvent(client, 'voiceLost')
  frame([Op.VOICE_REHOME, 'channel', 'fixture-region-2'])
  const { previous, reason, error } = await lost
  assert.equal(previous, first)
  assert.equal(reason, 'rehome')
  assert.ok(error instanceof Error)
  assert.equal(client.voiceConnection(), null)
  const released = []
  assert.equal(await releaseVoiceMediaAfterDisconnect(client, async () => released.push('detach')), true)
  assert.deepEqual(released, ['detach'])
})

test('explicit deployment override retains precedence over a server SFU', async t => {
  const { client } = fixture(t, { override: 'wss://operator-sfu.example.test:9443' })
  const connection = await client.joinVoice('server', 'channel', { groupId: 'group' })
  assert.equal(connection.url, 'wss://operator-sfu.example.test:9443')
  assert.equal(validateVoiceEndpoint(connection.url), connection.url)
})

test('documented server without an SFU URL preserves SDK default routing', async t => {
  const { client } = fixture(t, { advertised: '' })
  const connection = await client.joinVoice('server', 'channel', { groupId: 'group' })
  assert.equal(connection.url, 'wss://cloak.expatiate.net:7880')
})

test('effective signaling URL preserves the configured secure-transport boundary', () => {
  const regional = 'wss://regional-sfu.example.test/rtc?region=one'
  assert.equal(validateVoiceEndpoint(regional), regional)
  const insecure = 'ws://localhost:7880'
  assert.throws(() => validateVoiceEndpoint(insecure), /insecure Cloak LiveKit/)
  assert.equal(validateVoiceEndpoint(insecure, true), insecure)
  for (const value of [null, undefined, '', 'https://regional-sfu.example.test',
    'wss://user:password@regional-sfu.example.test', 'wss://regional-sfu.example.test/#fragment',
    ' wss://regional-sfu.example.test', 'wss://regional-sfu.example.test/' + 'x'.repeat(2048)]) {
    assert.throws(() => validateVoiceEndpoint(value), /Cloak LiveKit URL/)
    assert.throws(() => validateVoiceEndpoint(value, true), /Cloak LiveKit URL/)
  }
})

const room = { scopeId: 'server', conversationId: 'channel' }

test('a cold voice join selects the server and sends the exact op-7 group on the first attempt', async t => {
  const { client, requests } = fixture(t, { channels: [
    ['other', 'channel'], ['Other', 'Room'], ['other-group', 'group'], [ChannelType.VOICE, ChannelType.VOICE],
  ] })
  const attached = []
  const connection = await ensureVoiceSession(client, room, { attach: value => attached.push(value) })
  assert.deepEqual(requests[0], [Op.UPDATE_CURRENT_SERVER, 'server'])
  assert.deepEqual(voiceFrames(requests), [[Op.UPDATE_CURRENT_VOICE_CHANNEL_AND_SERVER, 'channel', 'group', false, false]])
  assert.deepEqual(attached, [connection])
})

test('missing, non-voice and invalid destinations do not displace the current voice room', async t => {
  for (const [id, group, type] of [['other', 'group', ChannelType.VOICE], ['channel', 'group', ChannelType.TEXT],
    ['channel', '', ChannelType.VOICE], ['channel', 'channel', ChannelType.VOICE]]) {
    const { client, requests } = fixture(t, { channels: [[id], ['Room'], [group], [type]] })
    const current = await client.joinVoice('server', 'old', { groupId: 'old-group' })
    await assert.rejects(ensureVoiceSession(client, room, { manual: true }), /missing or not visible|valid group/)
    assert.equal(client.voiceConnection(), current)
    assert.equal(voiceFrames(requests).length, 1)
  }
})

test('only a matching op-22 nonmember reply explains missing membership before a move', async t => {
  for (const [reply, expected] of [[[0, 'server'], /not a member of server server/],
    [[-1, 'server'], /server-select failed/], [[0, 'other'], /server-select failed/]]) {
    const { client, requests } = fixture(t, { channels: [], select: id => id === room.scopeId ? reply : 1 })
    const current = await client.joinVoice('previous', 'old', { groupId: 'old-group' })
    await assert.rejects(ensureVoiceSession(client, room, { manual: true }), expected)
    assert.equal(client.voiceConnection(), current)
    assert.equal(voiceFrames(requests).length, 1)
  }
})
