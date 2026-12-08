import test from 'node:test'
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { readFile } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import { EventEmitter } from 'node:events'
import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import * as ffi from '@livekit/rtc-ffi-bindings'
import { KeyProvider, TrackKind, TrackSource } from '@livekit/rtc-node'
import { VoicePlayer } from '@cloak-software/bot-sdk'
import { bindVoiceTransportEvents, createHarnessVoiceEngine, createVoiceInputOwner, createVoiceResourceOwner, loadHarnessVoiceEngine, observeVoiceInputFailure, playAndDrainVoiceResource } from './voice-engine.mjs'
import { PcmBufferBudget } from './bridge.mjs'

// Offline rooms never connect, so they never touch the process FFI client.
const execute = promisify(execFile)
const ffiEvents = { client: () => assert.fail('an unconnected room touched the FFI client'), event: 'ffi_event' }
const tracks = { TrackKind, TrackSource }

function fixture({ handle = 42n, failDisconnect = false, failConnect = false, response } = {}) {
  const calls = []
  const vendorProvider = { roomHandle: handle, setKey(identity, index) {
    throw new Error('The original missing-key method must not be used.')
  } }
  class Room {
    onFfiEvent = () => {}
    localParticipant = { identity: 'bot' }
    remoteParticipants = new Map()
    e2eeManager = { keyProvider: vendorProvider }
    async connect(...args) {
      calls.push(['connect', ...args])
      if (failConnect) throw new Error('connect failed after allocation')
      // As rtc-node's connect does; this fake's disconnect, like rtc-node's
      // after a server-initiated drop, does not remove it.
      client.on('ffi_event', this.onFfiEvent)
    }
    async disconnect() {
      calls.push(['disconnect'])
      if (failDisconnect) throw new Error('disconnect failed')
    }
    on(...args) { calls.push(['on', ...args]) }
    off(...args) { calls.push(['off', ...args]) }
  }
  const client = new EventEmitter()
  const engine = createHarnessVoiceEngine({ ...tracks, Room, marker: true }, { ...ffi,
    livekitFfiRequest(bytes) {
      calls.push(['request', ffi.FfiRequest.fromBinary(bytes)])
      return (response ?? new ffi.FfiResponse({ message: { case: 'e2ee',
        value: new ffi.E2eeResponse({ message: {
          case: 'setKey', value: new ffi.SetKeyResponse(),
        } }),
      } })).toBinary()
    },
  }, { ffiEvents: { client: () => client, event: 'ffi_event' } })
  return { room: new engine.Room(), calls, vendorProvider, engine, client }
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
  room.on('disconnected', listener)
  room.off('disconnected', listener)
  assert.deepEqual(calls.slice(-2), [['on', 'disconnected', listener], ['off', 'disconnected', listener]])
  const provider = room.e2eeManager.keyProvider
  await room.disconnect()
  assert.equal(room.e2eeManager, undefined)
  assert.throws(() => provider.setKey('bot', key, 0), /no longer connected/)
})

test('room disposal releases only its own FFI listener, once, after the room settles', async () => {
  const { engine, client } = fixture()
  const dropped = new engine.Room(), live = new engine.Room()
  await dropped.connect('url', 'token')
  await live.connect('url', 'token')
  assert.equal(client.listenerCount('ffi_event'), 2)
  await dropped.disconnect()
  await dropped.disconnect()
  assert.equal(client.listenerCount('ffi_event'), 1, 'another room keeps its registration')
  await live.disconnect()
  assert.equal(client.listenerCount('ffi_event'), 0)

  const failing = fixture({ failDisconnect: true })
  await failing.room.connect('url', 'token')
  await assert.rejects(failing.room.disconnect(), /disconnect failed/)
  assert.equal(failing.client.listenerCount('ffi_event'), 1, 'an unsettled room stays registered for retry')

  class Unlisted { async disconnect() {} }
  assert.throws(() => new (createHarnessVoiceEngine({ ...tracks, Room: Unlisted }, ffi, { ffiEvents }).Room)(), /room-event layout changed/)
  assert.throws(() => createHarnessVoiceEngine({ Room: Unlisted }, ffi), /Unsupported Cloak voice engine/)
})

test('real rtc-node rooms return the process FFI client to baseline after a server-initiated drop', async () => {
  // Native FFI runtime in its own joined process. Room.connect needs a server,
  // so the subclass performs exactly its listener registration (room.ts:329);
  // the drop runs rtc-node's own cleanupOnDisconnect, as its FFI 'disconnected'
  // event does, and Room.disconnect is the unmodified rtc-node method.
  const code = `
    import assert from 'node:assert/strict';
    import * as rtc from '@livekit/rtc-node';
    import * as ffi from '@livekit/rtc-ffi-bindings';
    import { createHarnessVoiceEngine } from './voice-engine.mjs';
    const rtcUrl = import.meta.resolve('@livekit/rtc-node');
    const { FfiClient, FfiClientEvent } = await import(new URL('./ffi_client.cjs', rtcUrl).href);
    const client = FfiClient.instance, count = () => client.listenerCount(FfiClientEvent.FfiEvent);
    const baseline = count(), inner = [];
    class Traced extends rtc.Room {
      constructor() { super(); inner.push(this) }
      async connect() {
        FfiClient.instance.on(FfiClientEvent.FfiEvent, this.onFfiEvent);
        this.e2eeManager = { keyProvider: { roomHandle: 1n } };
      }
    }
    const engine = createHarnessVoiceEngine({ ...rtc, Room: Traced }, ffi, { ffiEvents: {
      client: () => FfiClient.instance, event: FfiClientEvent.FfiEvent } });
    const dropped = new engine.Room(), live = new engine.Room();
    await dropped.connect('wss://offline.invalid', 'token');
    await live.connect('wss://offline.invalid', 'token');
    assert.equal(count(), baseline + 2);
    let reason = null;
    inner[0].on('disconnected', value => { reason = value });
    inner[0].cleanupOnDisconnect(4);
    assert.equal(reason, 4);
    assert.equal(inner[0].isConnected, false);
    // Unwrapped rtc-node keeps the dropped room registered.
    await inner[0].disconnect();
    assert.equal(count(), baseline + 2);
    await dropped.disconnect();
    await dropped.disconnect();
    assert.equal(count(), baseline + 1);
    assert.ok(client.listeners(FfiClientEvent.FfiEvent).includes(inner[1].onFfiEvent));
    // rtc-node's own client-initiated path (room.ts:405-418 after its native
    // reply) removes the listener first; Harness's removal is then a no-op.
    FfiClient.instance.removeListener(FfiClientEvent.FfiEvent, inner[1].onFfiEvent);
    await live.disconnect();
    assert.equal(count(), baseline);
    await rtc.dispose();
    console.log('released');
  `
  const { stdout } = await execute(process.execPath, ['--input-type=module', '-e', code], {
    cwd: new URL('.', import.meta.url), timeout: 8_000, maxBuffer: 32 * 1024,
  })
  assert.equal(stdout.trim().split('\n').at(-1), 'released')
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
  assert.deepEqual(calls.filter(call => call[0] !== 'on').length, 1)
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
  assert.equal(version.version, '1.2.1')
  assert.equal(version.dependencies['@livekit/rtc-ffi-bindings'], '0.13.1')
  await loadHarnessVoiceEngine()
  assert.equal(Object.keys(require.cache).some((path) => path.includes('/@cloak-software/bot-sdk/node_modules/@livekit/rtc-node/')
    || path.includes('/@cloak-software/bot-sdk/node_modules/@livekit/rtc-ffi-bindings/')), false)
})

test('native owners retain and retry source/room failures despite an SDK detached flag', async () => {
  const owner = createVoiceResourceOwner()
  let fail = true
  let roomCalls = 0, sourceCalls = 0
  class Room {
    onFfiEvent = () => {}
    e2eeManager = { keyProvider: { roomHandle: 42n } }
    async connect() {}
    async disconnect() { roomCalls++; if (fail) throw new Error('room cleanup failed') }
    on() {}
  }
  class AudioSource {
    constructor(rate, channels) { assert.equal(rate, 48_000); assert.equal(channels, 1) }
    async close() { sourceCalls++; if (fail) throw new Error('source cleanup failed') }
  }
  const engine = createHarnessVoiceEngine({ ...tracks, Room, AudioSource }, ffi, { ownResource: owner.ownResource, ffiEvents })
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
  // The errored web queue is unreachable after actual native cancellation.
  assert.equal(budget.retainedBytes, 0)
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

test('healthy voice frames retain one failure subscription for the complete reader lifetime', async () => {
  let subscriptions = 0, rejectFailure, returned = false
  const failure = { then(resolve, reject) { subscriptions++; rejectFailure = reject } }
  const frames = { [Symbol.asyncIterator]() { return {
    next: async () => ({ done: false, value: 'frame' }),
    return: async () => { returned = true; return { done: true } },
  } } }
  const observed = observeVoiceInputFailure(frames, failure)
  for (let frame = 0; frame < 1_000; frame++) assert.equal((await observed.next()).value, 'frame')
  assert.equal(subscriptions, 1)
  rejectFailure(new Error('native failed after healthy traffic'))
  await assert.rejects(observed.next(), /native failed after healthy traffic/)
  assert.equal(returned, true)
})

test('normal native EOF retires reader admission while preserving its queued PCM', async () => {
  const sources = []
  class Source {
    start(controller) { sources.push(controller) }
    cancel() { assert.fail('the native EOS close already proves native teardown') }
  }
  const budget = new PcmBufferBudget()
  const owner = createVoiceInputOwner(Source, budget)
  for (let index = 0; index < 100; index++) {
    const stream = new owner.AudioStream({}, { sampleRate: 16_000, numChannels: 1 })
    const pcm = { data: new Int16Array(320), sampleRate: 16_000, channels: 1, samplesPerChannel: 320 }
    const controller = sources[index]
    controller.enqueue(pcm)
    controller.close()
    assert.equal(budget.retainedBytes, 640)
    const reader = stream.getReader()
    assert.equal((await reader.read()).value, pcm)
    assert.equal((await reader.read()).done, true)
    assert.equal(budget.retainedBytes, 640)
    owner.releaseFrame(pcm.data)
    reader.releaseLock()
  }
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})

test('cancellation joins native teardown then releases queued frames while retaining pending read handoffs', async () => {
  let releaseCancel
  const fixture = inputFixture({ cancel: () => new Promise(resolve => { releaseCancel = resolve }) })
  const reader = fixture.stream().getReader()
  const first = fixture.makeFrame(), queued = fixture.makeFrame()
  fixture.sources[0].controller.enqueue(first)
  fixture.sources[0].controller.enqueue(queued)
  const read = reader.read()
  const canceled = reader.cancel()
  assert.equal((await read).value, first)
  while (!releaseCancel) await Promise.resolve()
  assert.equal(fixture.budget.retainedBytes, 1_280)
  releaseCancel()
  await canceled
  assert.equal(fixture.budget.retainedBytes, 640)
  assert.equal(fixture.owner.frameMetadata(first.data).bytes, 640)
  assert.throws(() => fixture.owner.frameMetadata(queued.data), /no native input reservation/)
  fixture.owner.releaseFrame(first.data)
  await fixture.owner.cleanup()
  fixture.owner.releaseJoinedFrames()
  assert.equal(fixture.budget.retainedBytes, 0)
})

test('native playback completion waits for the owned source queue after SDK frame capture ends', async () => {
  const owner = createVoiceResourceOwner()
  let releaseDrain, drainStarted
  const drain = new Promise(resolve => { releaseDrain = resolve })
  const started = new Promise(resolve => { drainStarted = resolve })
  const source = { captureFrame: async () => {}, waitForPlayout: async () => { drainStarted(); await drain }, close: async () => {} }
  owner.ownResource({ mediaConnected: true, disconnect: async () => {} }, 'room')
  owner.ownResource(source, 'source')
  const player = new VoicePlayer({ source, sampleRate: 48_000, channels: 1,
    makeFrame: (data, sampleRate, channels, samplesPerChannel) => ({ data, sampleRate, channels, samplesPerChannel }) })
  let sdkEnded = false, completed = false
  player.on('end', () => { sdkEnded = true })
  const resource = { pcm: { async *[Symbol.asyncIterator]() { yield new Int16Array(960) } }, sampleRate: 48_000, channels: 1 }
  const work = playAndDrainVoiceResource(player, resource, owner).then(() => { completed = true })
  await started
  assert.equal(sdkEnded, true)
  assert.equal(completed, false)
  releaseDrain()
  await work
  assert.equal(completed, true)
  await owner.cleanup()
  await assert.rejects(owner.waitForPlayout(), /cannot prove playout settlement/)
})

test('owned playout fails when the public native connection state changes while queued audio drains', async () => {
  const owner = createVoiceResourceOwner()
  let nativeRoom, release, started
  const draining = new Promise(resolve => { started = resolve })
  const drained = new Promise(resolve => { release = resolve })
  class Room {
    onFfiEvent = () => {}
    constructor() { nativeRoom = this; this.connectionState = ffi.ConnectionState.CONN_CONNECTED }
    async disconnect() {}
    on() {}
  }
  const injected = createHarnessVoiceEngine({ ...tracks, Room }, ffi, { ownResource: owner.ownResource, ffiEvents })
  const room = new injected.Room()
  assert.equal(room.mediaConnected, true)
  owner.ownResource({ waitForPlayout: async () => { started(); await drained }, close: async () => {} }, 'source')
  const work = owner.waitForPlayout()
  await draining
  nativeRoom.connectionState = ffi.ConnectionState.CONN_DISCONNECTED
  assert.equal(room.mediaConnected, false)
  release()
  await assert.rejects(work, /transport changed before playout/)
  await owner.cleanup()
})

test('native receive failures retain simultaneous fallible source cleanup diagnosis', async () => {
  const primary = new Error('native failure'), cleanup = new Error('source cleanup failure')
  const frames = { [Symbol.asyncIterator]() { return {
    next: async () => { throw primary }, return: async () => { throw cleanup },
  } } }
  await assert.rejects(observeVoiceInputFailure(frames, new Promise(() => {})).next(), error => {
    assert.ok(error instanceof AggregateError)
    assert.deepEqual(error.errors, [primary, cleanup])
    return true
  })
})

test('native event and public connection-state recovery work in either FFI event order', () => {
  for (const reconnectedFirst of [false, true]) {
    let native
    class Room extends EventEmitter {
      onFfiEvent = () => {}
      constructor() { super(); native = this; this.connectionState = ffi.ConnectionState.CONN_CONNECTED }
    }
    const injected = createHarnessVoiceEngine({ ...tracks, Room }, ffi, { ffiEvents })
    const room = new injected.Room()
    let ready = true, generations = 0
    bindVoiceTransportEvents(room, () => { ready = false }, () => { if (!ready) generations++; ready = true })
    // An authoritative reconnecting event may precede the enum update.
    native.emit('reconnecting')
    assert.equal(room.mediaConnected, false)
    assert.equal(ready, false)
    native.connectionState = ffi.ConnectionState.CONN_RECONNECTING
    native.emit('connectionStateChanged', native.connectionState)
    if (reconnectedFirst) native.emit('reconnected')
    assert.equal(ready, false)
    native.connectionState = ffi.ConnectionState.CONN_CONNECTED
    native.emit('connectionStateChanged', native.connectionState)
    assert.equal(ready, true)
    if (!reconnectedFirst) native.emit('reconnected')
    assert.equal(ready, true)
    assert.equal(generations, 1)
  }
})

test('stopped music hands back how much of it was still queued and none of it plays', async () => {
  const owner = createVoiceResourceOwner()
  assert.equal(owner.takeQueuedMs(), 0)
  let cleared = 0, queued = 640
  const source = { get queuedDuration() { return queued }, clearQueue() { cleared++; queued = 0 }, close: async () => {} }
  owner.ownResource({ mediaConnected: true, disconnect: async () => {} }, 'room')
  owner.ownResource(source, 'source')
  assert.equal(owner.takeQueuedMs(), 640)
  assert.equal(cleared, 1)
  assert.equal(owner.takeQueuedMs(), 0)
  await owner.cleanup()
  assert.equal(owner.takeQueuedMs(), 0)
  assert.equal(cleared, 2)
})

test('mixed audio playout waits out exactly the queue at that moment, on a connected transport', async () => {
  const owner = createVoiceResourceOwner()
  await assert.rejects(owner.waitForQueuedAudio(async () => {}), /transport is unavailable/)
  const room = { mediaConnected: true, disconnect: async () => {} }
  owner.ownResource(room, 'room')
  owner.ownResource({ queuedDuration: 820, close: async () => {} }, 'source')
  assert.equal(owner.queuedMs(), 820)
  const waits = []
  await owner.waitForQueuedAudio(async (ms) => { waits.push(ms) })
  assert.deepEqual(waits, [820])
  await assert.rejects(owner.waitForQueuedAudio(async () => { room.mediaConnected = false }), /changed before playout/)
})

test('speech listeners see microphone audio only; streams and cameras are subscribed only while a capture holds them', () => {
  let native
  class Room extends EventEmitter {
    onFfiEvent = () => {}
    remoteParticipants = new Map()
    constructor() { super(); native = this }
  }
  const room = new (createHarnessVoiceEngine({ ...tracks, Room }, ffi, { ffiEvents }).Room)()
  const publication = (kind, source) => ({ kind, source, subscribed: true,
    setSubscribed(value) { this.subscribed = value; this.requests = [...(this.requests ?? []), value] } })
  const microphone = publication(TrackKind.KIND_AUDIO, TrackSource.SOURCE_MICROPHONE)
  const unlabelled = publication(TrackKind.KIND_AUDIO, TrackSource.SOURCE_UNKNOWN)
  const streamAudio = publication(TrackKind.KIND_AUDIO, TrackSource.SOURCE_SCREENSHARE_AUDIO)
  const streamVideo = publication(TrackKind.KIND_VIDEO, TrackSource.SOURCE_SCREENSHARE)
  const camera = publication(TrackKind.KIND_VIDEO, TrackSource.SOURCE_CAMERA)
  const speech = [], media = []
  const sdk = (track, item) => speech.push(item)
  room.on('trackSubscribed', sdk)
  room.on('trackSubscribed', sdk)
  room.media.on('trackSubscribed', (track, item) => media.push(item))
  for (const item of [microphone, unlabelled, streamAudio, streamVideo, camera]) native.emit('trackSubscribed', {}, item, {})
  assert.deepEqual(speech, [microphone, unlabelled])
  assert.deepEqual(media, [microphone, unlabelled, streamAudio, streamVideo, camera])
  assert.deepEqual([microphone, unlabelled, streamAudio, streamVideo, camera].map(item => item.subscribed),
    [true, true, false, false, false])

  // A capture holds the stream: it subscribes, still never reaches speech, and is released only by its last holder.
  const first = room.media.hold(streamAudio), second = room.media.hold(streamAudio)
  assert.equal(streamAudio.subscribed, true)
  native.emit('trackSubscribed', {}, streamAudio, {})
  assert.equal(streamAudio.subscribed, true)
  assert.equal(speech.length, 2)
  first(); first()
  assert.equal(streamAudio.subscribed, true)
  second()
  assert.equal(streamAudio.subscribed, false)
  // Releasing speech never unsubscribes it.
  room.media.hold(microphone)()
  assert.equal(microphone.subscribed, true)

  room.off('trackSubscribed', sdk)
  native.emit('trackSubscribed', {}, microphone, {})
  assert.equal(speech.length, 2)
})
