import test from 'node:test'
import assert from 'node:assert/strict'
import * as ffi from '@livekit/rtc-ffi-bindings'
import { KeyProvider } from '@livekit/rtc-node'
import { createHarnessVoiceEngine, loadHarnessVoiceEngine } from './voice-engine.mjs'

function fixture({ handle = 42n, failDisconnect = false, failConnect = false, response } = {}) {
  const calls = []
  const vendorProvider = { roomHandle: handle, setKey(identity, index) {
    throw new Error('The original missing-key method must not be used.')
  } }
  class Room {
    localParticipant = { identity: 'bot' }
    remoteParticipants = new Map()
    e2eeManager = { keyProvider: vendorProvider }
    async connect(...args) {
      calls.push(['connect', ...args])
      if (failConnect) throw new Error('connect failed after allocation')
    }
    async disconnect() {
      calls.push(['disconnect'])
      if (failDisconnect) throw new Error('disconnect failed')
    }
    on(...args) { calls.push(['on', ...args]) }
    off(...args) { calls.push(['off', ...args]) }
  }
  const engine = createHarnessVoiceEngine({ Room, marker: true }, { ...ffi,
    livekitFfiRequest(bytes) {
      calls.push(['request', ffi.FfiRequest.fromBinary(bytes)])
      return (response ?? new ffi.FfiResponse({ message: { case: 'e2ee',
        value: new ffi.E2eeResponse({ message: {
          case: 'setKey', value: new ffi.SetKeyResponse(),
        } }),
      } })).toBinary()
    },
  })
  return { room: new engine.Room(), calls, vendorProvider, engine }
}

test('voice adapter encodes exact participant key and room without vendor mutation', async () => {
  const { room, calls, vendorProvider, engine } = fixture()
  const original = vendorProvider.setKey
  assert.equal(engine.marker, true)
  await room.connect('url', 'token', { encryption: true })
  const key = new Uint8Array(32).fill(17)
  room.e2eeManager.keyProvider.setKey('bot', key, 0)
  const request = calls.find(call => call[0] === 'request')[1]
  assert.equal(request.message.case, 'e2ee')
  assert.equal(request.message.value.roomHandle, 42n)
  assert.equal(request.message.value.message.case, 'setKey')
  const installed = request.message.value.message.value
  assert.equal(installed.participantIdentity, 'bot')
  assert.equal(installed.keyIndex, 0)
  assert.deepEqual(installed.key, key)
  assert.equal(vendorProvider.setKey, original)
  assert.equal(vendorProvider.setKey.length, 2)
  assert.equal(room.localParticipant.identity, 'bot')
  assert.ok(room.remoteParticipants instanceof Map)
  const listener = () => {}
  room.on('trackSubscribed', listener)
  room.off('trackSubscribed', listener)
  assert.deepEqual(calls.slice(-2), [['on', 'trackSubscribed', listener], ['off', 'trackSubscribed', listener]])
  const provider = room.e2eeManager.keyProvider
  await room.disconnect()
  assert.equal(room.e2eeManager, undefined)
  assert.throws(() => provider.setKey('bot', key, 0), /no longer connected/)
})

test('voice adapter rejects changed or missing private layout and disconnects', async () => {
  for (const handle of [null, undefined, 0n, -1n, 42]) {
    const { room, calls } = fixture({ handle: handle === undefined ? null : handle })
    await assert.rejects(room.connect('url', 'token'), /layout changed/)
    assert.deepEqual(calls.at(-1), ['disconnect'])
    assert.equal(room.e2eeManager, undefined)
  }
  const { room } = fixture({ handle: null, failDisconnect: true })
  await assert.rejects(room.connect(), AggregateError)
})

test('voice adapter validates frame-key input and native response', async () => {
  const { room, calls } = fixture()
  await room.connect()
  const set = room.e2eeManager.keyProvider.setKey
  for (const args of [['', new Uint8Array(32), 0], ['bot', new Uint8Array(31), 0],
    ['bot', new Uint8Array(32), 1], ['bot', [], 0]])
    assert.throws(() => set(...args), /Invalid/)
  assert.equal(calls.length, 1)
  const invalid = fixture({ response: new ffi.FfiResponse() })
  await invalid.room.connect()
  assert.throws(() => invalid.room.e2eeManager.keyProvider.setKey('bot', new Uint8Array(32), 0), /unexpected/)
})

test('voice adapter cleans up a partial native connection failure', async () => {
  const { room, calls } = fixture({ failConnect: true })
  await assert.rejects(room.connect('url', 'token'), /connect failed after allocation/)
  assert.deepEqual(calls.at(-1), ['disconnect'])
  assert.equal(room.e2eeManager, undefined)
  const broken = fixture({ failConnect: true, failDisconnect: true })
  await assert.rejects(broken.room.connect(), error => {
    assert.ok(error instanceof AggregateError)
    assert.match(error.errors[0].message, /connect failed after allocation/)
    assert.match(error.errors[1].message, /disconnect failed/)
    return true
  })
})

test('pinned upstream layout and injected engine load without opening a room', async () => {
  const provider = new KeyProvider(42n, {})
  assert.equal(provider.roomHandle, 42n)
  // The upstream omitted field is required by the real protobuf schema. This
  // reproduces its encoding failure without issuing any native room request.
  assert.throws(() => new ffi.SetKeyRequest({ participantIdentity: 'bot', keyIndex: 0 }).toBinary(), /required field/)
  const engine = await loadHarnessVoiceEngine()
  assert.equal(typeof engine.Room, 'function')
  assert.equal(typeof engine.AudioSource, 'function')
})
