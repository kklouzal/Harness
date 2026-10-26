import test from 'node:test'
import assert from 'node:assert/strict'
import { Client, Op } from '@cloak-software/bot-sdk'
import { parseStartup, restoreVoiceMediaAfterReconnect, validateVoiceEndpoint } from './bridge.mjs'

function fixture(t, { advertised = 'wss://regional-sfu.example.test', override } = {}) {
  const requests = []
  const client = new Client({
    token: 'fixture.token.secret',
    ...(override ? { livekitUrl: override } : {}),
    internals: {
      transportFactory: () => ({
        async request(frame) {
          requests.push(frame)
          if (frame[0] === Op.UPDATE_CURRENT_SERVER) return 1
          if (frame[0] === Op.UPDATE_CURRENT_VOICE_CHANNEL_AND_SERVER)
            return [1, 'fixture-media-token', null, advertised, 'fixture-region']
          throw new Error('Unexpected offline SDK request')
        },
        async close() {},
      }),
      keyManagerFactory: () => ({ async flush() {} }),
    },
  })
  t.after(() => client.destroy())
  return { client, requests }
}

test('server regional SFU reaches the existing reconnect media handoff', async t => {
  const { client, requests } = fixture(t)
  const config = parseStartup({ mode: 'runtime', token: 'fixture.token.secret',
    keystorePath: '/tmp/fixture-keys.json', mediaRoot: '/tmp/fixture-voice', commands: [] })
  assert.equal(config.livekitUrl, undefined, 'hosted startup must not override server routing')
  const connection = await client.joinVoice('server', 'channel', { groupId: 'group' })
  assert.equal(connection.url, 'wss://regional-sfu.example.test')
  assert.equal(connection.regionId, 'fixture-region')
  const handoff = []
  assert.equal(await restoreVoiceMediaAfterReconnect(client, true,
    async () => handoff.push('detach'),
    async current => handoff.push({ url: validateVoiceEndpoint(current.url), token: current.token })), true)
  assert.deepEqual(handoff, ['detach', { url: connection.url, token: 'fixture-media-token' }])
  assert.equal(requests.filter(frame => frame[0] === Op.UPDATE_CURRENT_VOICE_CHANNEL_AND_SERVER).length, 1)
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
