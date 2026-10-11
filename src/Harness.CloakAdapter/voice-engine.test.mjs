import test from 'node:test'
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { readFile } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import * as ffi from '@livekit/rtc-ffi-bindings'
import { KeyProvider } from '@livekit/rtc-node'
import { createHarnessVoiceEngine, createVoiceInputOwner, createVoiceResourceOwner, loadHarnessVoiceEngine, observeVoiceInputFailure } from './voice-engine.mjs'
import { PcmBufferBudget } from './bridge.mjs'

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

test('qualified RTC ESM and input source share the supported CJS runtime without loading the SDK old engine', async () => {
  const require = createRequire(import.meta.url)
  const entry = import.meta.resolve('@livekit/rtc-node')
  const rtc = await import('@livekit/rtc-node')
  const cjs = require(fileURLToPath(new URL('./index.cjs', entry)))
  const source = await import(new URL('./audio_stream.cjs', entry).href)
  assert.equal(rtc.Room, cjs.Room)
  assert.equal(typeof source.AudioStreamSource, 'function')
  const version = JSON.parse(await readFile(new URL('../package.json', entry), 'utf8'))
  assert.equal(version.version, '1.1.0')
  assert.equal(version.dependencies['@livekit/rtc-ffi-bindings'], '0.12.73')
  await loadHarnessVoiceEngine()
  assert.equal(Object.keys(require.cache).some((path) => path.includes('/@cloak-software/bot-sdk/node_modules/@livekit/rtc-node/')
    || path.includes('/@cloak-software/bot-sdk/node_modules/@livekit/rtc-ffi-bindings/')), false)
})

test('native owners retain and retry source/room failures despite an SDK detached flag', async () => {
  const owner = createVoiceResourceOwner()
  let fail = true
  let roomCalls = 0, sourceCalls = 0
  class Room {
    e2eeManager = { keyProvider: { roomHandle: 42n } }
    async connect() {}
    async disconnect() { roomCalls++; if (fail) throw new Error('room cleanup failed') }
  }
  class AudioSource {
    constructor(rate, channels) { assert.equal(rate, 48_000); assert.equal(channels, 1) }
    async close() { sourceCalls++; if (fail) throw new Error('source cleanup failed') }
  }
  const engine = createHarnessVoiceEngine({ Room, AudioSource }, ffi, { ownResource: owner.ownResource })
  const room = new engine.Room()
  const source = new engine.AudioSource(48_000, 1)
  // Reproduce the pinned SDK's one-shot detach, including suppressed source error.
  let detached = false
  async function sdkDetach() {
    if (detached) return
    detached = true
    await source.close().catch(() => {})
    await room.disconnect()
  }
  await assert.rejects(sdkDetach(), /room cleanup failed/)
  await sdkDetach()
  await assert.rejects(owner.cleanup(), error => error instanceof AggregateError && error.errors.length === 2)
  assert.equal(sourceCalls, 2)
  assert.equal(roomCalls, 2)
  fail = false
  const first = owner.cleanup(), second = owner.cleanup()
  assert.equal(first, second)
  await first
  await owner.cleanup()
  assert.equal(sourceCalls, 3)
  assert.equal(roomCalls, 3)
  assert.throws(() => owner.ownResource({}, 'room'), /closed/)
})

function inputFixture({ maximumBytes = 1280, maximumReaders = 64, cancel = async () => {} } = {}) {
  const sources = []
  class Source {
    constructor(track, options) {
      assert.equal(options.frameSizeMs, 20)
      this.track = track
      sources.push(this)
    }
    start(controller) { this.controller = controller }
    async cancel() { await cancel(this) }
  }
  const budget = new PcmBufferBudget(maximumBytes)
  const owner = createVoiceInputOwner(Source, budget, maximumReaders)
  const makeFrame = () => ({ data: new Int16Array(320), sampleRate: 16_000, channels: 1, samplesPerChannel: 320 })
  const stream = () => new owner.AudioStream({}, { sampleRate: 16_000, numChannels: 1 })
  return { owner, budget, sources, makeFrame, stream }
}

test('stalled native consumer cannot grow beyond shared byte budget or turn overflow into silent EOF', async () => {
  const { owner, budget, sources, makeFrame, stream } = inputFixture()
  const reader = stream().getReader()
  sources[0].controller.enqueue(makeFrame())
  sources[0].controller.enqueue(makeFrame())
  assert.equal(budget.retainedBytes, 1280)
  sources[0].controller.enqueue(makeFrame())
  await assert.rejects(owner.failure, reason => reason.resourceLimit === true)
  await assert.rejects(reader.read(), /receive stream failed/)
  assert.equal(budget.retainedBytes, 1280)
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})

test('64 native readers are admitted without eviction; the65th fails the whole stream before native allocation', async () => {
  const { owner, sources, stream } = inputFixture()
  const readers = Array.from({ length: 64 }, () => stream().getReader())
  assert.equal(sources.length, 64)
  assert.throws(stream, /whole receive stream failed/)
  assert.equal(sources.length, 64)
  await assert.rejects(owner.failure, /native-reader admission/)
  await owner.cleanup()
  owner.releaseJoinedFrames()
  for (const reader of readers) reader.releaseLock()
})

test('native reader cancellation retains queued bytes until joined consumer lifetime ends', async () => {
  let release
  const { owner, budget, sources, makeFrame, stream } = inputFixture({
    cancel: () => new Promise(resolve => { release = resolve }),
  })
  const reader = stream().getReader()
  const frame = makeFrame()
  sources[0].controller.enqueue(frame)
  assert.equal((await reader.read()).value, frame)
  const cancellation = reader.cancel()
  while (!release) await Promise.resolve()
  assert.throws(() => owner.releaseJoinedFrames(), /before native-reader cleanup/)
  assert.equal(budget.retainedBytes, 640)
  release()
  await cancellation
  owner.releaseFrame(frame.data)
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})

test('native source cleanup failure remains unconfirmed instead of trusting a later SDK no-op', async () => {
  let calls = 0
  const { owner, budget, sources, makeFrame, stream } = inputFixture({ cancel: async () => { calls++; throw new Error('native dispose failed') } })
  const reader = stream().getReader()
  sources[0].controller.enqueue(makeFrame())
  await assert.rejects(reader.cancel(), /bridge restart is required/)
  await assert.rejects(owner.cleanup(), AggregateError)
  await assert.rejects(owner.cleanup(), AggregateError)
  assert.equal(calls, 1)
  assert.equal(budget.retainedBytes, 640)
  assert.throws(() => owner.releaseJoinedFrames(), /before native-reader cleanup/)
})

test('invalid native frame and reader error fail explicitly even if SDK hides read errors', async () => {
  for (const oversized of [false, true]) {
    const { owner, sources, makeFrame, stream } = inputFixture()
    const reader = stream().getReader()
    if (oversized) sources[0].controller.enqueue({ ...makeFrame(), samplesPerChannel: 321 })
    else sources[0].controller.error(new Error('native reader failed'))
    await assert.rejects(owner.failure, oversized ? /oversized20ms/ : /native reader failed/)
    // Model the SDK's swallowed read error while the project failure channel
    // still terminates its ordinary merged iterator and joins return().
    void reader.read().catch(() => {})
    let returned = false
    const hidden = { [Symbol.asyncIterator]() { return {
      next: () => new Promise(() => {}), return: async () => { returned = true; return { done: true } },
    } } }
    await assert.rejects(observeVoiceInputFailure(hidden, owner.failure).next(), oversized ? /oversized20ms/ : /native reader failed/)
    assert.equal(returned, true)
    await owner.cleanup()
    owner.releaseJoinedFrames()
  }
})

test('actual pinned native input/source injection loads offline without opening a room', async () => {
  const budget = new PcmBufferBudget()
  let owner
  const engine = await loadHarnessVoiceEngine({ bufferBudget: budget, onInputOwner: input => { owner = input } })
  assert.equal(typeof engine.AudioStream, 'function')
  assert.ok(owner)
  assert.throws(() => new engine.AudioStream({}, { sampleRate: 48_000, numChannels: 1 }), /16kHz mono/)
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})
