import test from 'node:test'
import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { mkdtemp, open, readFile, readdir, rm, stat, symlink, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createHash } from 'node:crypto'
import { execFile, spawn } from 'node:child_process'
import { promisify } from 'node:util'
import { performance } from 'node:perf_hooks'
import { PassThrough, Writable } from 'node:stream'
import * as ffi from '@livekit/rtc-ffi-bindings'
import { createMediaCaptureRuntime, createNativeMediaReaders, MEDIA_CAPTURE_LIMITS } from './media-capture.mjs'

const execute = promisify(execFile)
const operationId = '12345678-1234-1234-1234-123456789abc'
const base = { operationId, scopeId: 'server', conversationId: 'channel' }
const command = (mode, extra = {}) => ({ ...base, userId: 'alice', publicationId: mode === 'audio' ? 'mic' : 'screen', mode, ...extra })

function nativeFixture({ autoEos = true, cleanupTimeoutMs = 5000 } = {}) {
  const client = new EventEmitter(), requests = [], disposed = [], copied = []
  let videoStream = true
  client.request = request => {
    requests.push(request)
    videoStream = request.message.case === 'newVideoStream'
    return { stream: { handle: { id: 10n } } }
  }
  client.copyBuffer = (pointer, bytes) => { copied.push([pointer, bytes]); return new Uint8Array(bytes).fill(127) }
  let failDispose = null, failAcquire = null
  class Handle {
    constructor(id) { if (id === failAcquire) throw new Error('fixture handle acquisition failed'); this.handle = id }
    dispose() {
      disposed.push(this.handle)
      if (this.handle === failDispose) throw new Error('fixture disposal failed')
      if (this.handle === 10n && autoEos) queueMicrotask(() => eos())
    }
  }
  const readers = createNativeMediaReaders({ ffi: { ...ffi, FfiHandle: Handle }, client, cleanupTimeoutMs })
  const eos = () => client.emit('ffi_event', { message: { case: videoStream ? 'videoStreamEvent' : 'audioStreamEvent', value: {
    streamHandle: 10n, message: { case: 'eos', value: {} },
  } } })
  let nextHandle = 20n
  const video = (changes = {}) => client.emit('ffi_event', { message: { case: 'videoStreamEvent', value: {
    streamHandle: 10n, message: { case: 'frameReceived', value: {
      timestampUs: 123n, rotation: 0, buffer: { handle: { id: nextHandle++ }, info: {
        width: 2, height: 2, type: ffi.VideoBufferType.RGBA, stride: (changes.width ?? 2) * 4, dataPtr: 100n, ...changes,
      } },
    } },
  } } })
  const audio = (changes = {}) => client.emit('ffi_event', { message: { case: 'audioStreamEvent', value: {
    streamHandle: 10n, message: { case: 'frameReceived', value: {
      frame: { handle: { id: nextHandle++ }, info: { sampleRate: 48000, numChannels: 2, samplesPerChannel: 960, dataPtr: 100n, ...changes } },
    } },
  } } })
  return { readers, requests, disposed, copied, video, audio, eos, client, failDisposal(id) { failDispose = id },
    failAcquisition(id) { failAcquire = id } }
}

test('native video admission bounds queues and rejects source dimensions before copying', async () => {
  const fixture = nativeFixture()
  const reader = fixture.readers.openVideo({ ffi_handle: { handle: 5n } }, { limits: { side: 4096, pixels: 8_000_000 }, assertCurrent() {} })
  const wire = ffi.FfiRequest.fromBinary(new ffi.FfiRequest(fixture.requests[0]).toBinary()).message.value
  assert.equal(wire.queueSizeFrames, 1)
  assert.equal(wire.format, ffi.VideoBufferType.RGBA)
  assert.equal(wire.normalizeStride, true)
  fixture.video(); fixture.video()
  assert.equal(fixture.copied.length, 1)
  assert.equal(fixture.requests.filter(item => item.message.case === 'videoConvert').length, 0)
  assert.deepEqual(fixture.disposed, [20n, 21n])
  assert.equal((await reader.next(new AbortController().signal)).data.length, 16)
  fixture.video({ width: 8192 })
  await assert.rejects(reader.next(new AbortController().signal), /exceeds/)
  assert.equal(fixture.copied.length, 1)
  assert.equal(fixture.requests.filter(item => item.message.case === 'videoConvert').length, 0)
  assert.ok(fixture.disposed.includes(22n))
  assert.ok(fixture.disposed.includes(10n))
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
  await reader.close()
})

test('unacquired native frame ownership never becomes confirmed by later EOS', async () => {
  for (const defect of ['missing', 'constructor']) {
    const fixture = nativeFixture()
    const reader = fixture.readers.openVideo({ ffi_handle: { handle: 5n } }, { assertCurrent() {} })
    if (defect === 'missing') fixture.client.emit('ffi_event', { message: { case: 'videoStreamEvent', value: {
      streamHandle: 10n, message: { case: 'frameReceived', value: { buffer: { handle: {} } } },
    } } })
    else if (defect === 'constructor') { fixture.failAcquisition(20n); fixture.video() }
    await assert.rejects(reader.next(new AbortController().signal))
    await assert.rejects(reader.close(), error => error.mediaCleanupUnconfirmed === true)
    assert.equal(fixture.copied.length, 0)
    assert.equal(fixture.client.listenerCount('ffi_event'), 0)
  }
})

test('native frame admission revalidates authority, closes, and retains cleanup failure', async () => {
  const fixture = nativeFixture()
  let allowed = true
  const reader = fixture.readers.openVideo({ ffi_handle: { handle: 5n } }, { assertCurrent() {
    if (!allowed) throw new Error('binding changed')
  } })
  allowed = false
  fixture.failDisposal(10n)
  fixture.video()
  await assert.rejects(reader.next(new AbortController().signal), /binding changed/)
  assert.equal(fixture.copied.length, 0)
  await assert.rejects(reader.close(), error => error.mediaCleanupUnconfirmed === true)
  fixture.eos()
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
})

for (const kind of ['video', 'audio']) test(`native ${kind} close drains late owned frames and awaits exact EOS`, async () => {
  const fixture = nativeFixture({ autoEos: false })
  let checked = 0
  const reader = (kind === 'video' ? fixture.readers.openVideo : fixture.readers.openAudio)(
    { ffi_handle: { handle: 5n } }, { assertCurrent() { checked++ } })
  let settled = false
  const completion = reader.close()
  assert.equal(reader.close(), completion)
  const closing = completion.then(() => { settled = true })
  assert.equal(fixture.client.listenerCount('ffi_event'), 1)
  ;(kind === 'video' ? fixture.video : fixture.audio)({ dataPtr: undefined })
  await Promise.resolve()
  assert.equal(settled, false)
  assert.equal(fixture.copied.length, 0)
  assert.equal(checked, 1, 'late disposal never re-enters capture authority or data processing')
  assert.deepEqual(fixture.disposed, [10n, 20n])
  fixture.eos()
  await closing
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
  assert.equal(settled, true)
})

test('natural native EOS disposes the stream exactly once and repeated close reuses terminal completion', async () => {
  const fixture = nativeFixture({ autoEos: false })
  const reader = fixture.readers.openVideo({ ffi_handle: { handle: 5n } }, { assertCurrent() {} })
  fixture.eos()
  await assert.rejects(reader.next(new AbortController().signal), /track ended/)
  const closing = reader.close()
  assert.equal(reader.close(), closing)
  await closing
  assert.deepEqual(fixture.disposed, [10n])
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
})

test('native cleanup timeout remains marked and retained until matching EOS, never a successful retry', async () => {
  const fixture = nativeFixture({ autoEos: false, cleanupTimeoutMs: 20 })
  const reader = fixture.readers.openVideo({ ffi_handle: { handle: 5n } }, { assertCurrent() {} })
  await assert.rejects(reader.close(), error => error.mediaCleanupUnconfirmed === true)
  assert.equal(fixture.client.listenerCount('ffi_event'), 1)
  fixture.video()
  assert.equal(fixture.copied.length, 0)
  fixture.eos()
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
  await assert.rejects(reader.close(), error => error.mediaCleanupUnconfirmed === true)
})

test('native audio retains complete frames up to a finite queue then fails explicitly', async () => {
  const fixture = nativeFixture()
  const reader = fixture.readers.openAudio({ ffi_handle: { handle: 5n } }, { assertCurrent() {} })
  assert.equal(fixture.requests[0].message.value.queueSizeFrames, 10)
  assert.equal(fixture.requests[0].message.value.frameSizeMs, 20)
  for (let index = 0; index < 101; index++) fixture.audio()
  assert.equal(fixture.copied.length, 100)
  await assert.rejects(reader.next(new AbortController().signal), /queue exhausted/)
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
  assert.equal(fixture.disposed.length, 102)
})

test('native audio window admission disposes excluded frames before queue accounting or copying', async () => {
  const fixture = nativeFixture()
  let active = false
  const reader = fixture.readers.openAudio({ ffi_handle: { handle: 5n } }, {
    assertCurrent() {}, admitFrame: () => active,
  })
  for (let index = 0; index < 250; index++) fixture.audio()
  assert.equal(fixture.copied.length, 0)
  assert.equal(fixture.disposed.length, 250)
  active = true
  fixture.audio()
  assert.equal((await reader.next(new AbortController().signal)).data.length, 3840)
  assert.equal(fixture.copied.length, 1)
  active = false
  for (let index = 0; index < 250; index++) fixture.audio()
  assert.equal(fixture.copied.length, 1)
  await reader.close()
  assert.equal(fixture.client.listenerCount('ffi_event'), 0)
})

function sessionFixture() {
  const room = new EventEmitter()
  const publication = (sid, kind, source) => ({ sid, kind, source, muted: false, subscribed: true,
    track: { ffi_handle: { handle: 5n } }, setSubscribed(value) { this.subscribed = value } })
  const alice = { identity: 'alice', trackPublications: new Map([
    ['screen', publication('screen', 2, 3)], ['mic', publication('mic', 1, 2)], ['screenAudio', publication('screenAudio', 1, 4)],
  ]) }
  const bob = { identity: 'bob', trackPublications: new Map([['camera', publication('camera', 2, 1)]]) }
  room.remoteParticipants = new Map([['alice', alice], ['bob', bob]])
  // As the voice room's media view: a hold subscribes until its release.
  room.held = []
  room.released = []
  room.hold = item => {
    room.held.push(item)
    if (!item.subscribed) item.setSubscribed(true)
    return () => room.released.push(item)
  }
  const session = { room, generation: {}, scopeId: 'server', conversationId: 'channel', scope: 'room', canListen: true }
  return { session, alice, bob, room }
}

function fakeReaders({ onFirstFrame = () => {}, closeError = null } = {}) {
  const closed = [], opened = []
  const frame = () => ({ width: 2, height: 2, rotation: 0, timestampUs: 123n, receivedAt: performance.now(),
    data: Uint8Array.from([255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]) })
  const reader = (kind, track, options) => {
    opened.push([kind, track]); let first = true, isClosed = false
    return {
      async next(signal) {
        signal.throwIfAborted(); options.assertCurrent()
        if (first) { first = false; onFirstFrame() }
        return kind === 'video' ? frame() : { samplesPerChannel: 960, data: new Uint8Array(3840).fill(1), receivedAt: performance.now() }
      },
      take() { return null },
      close() { if (!isClosed) { closed.push(kind); isClosed = true }; if (closeError) throw closeError },
    }
  }
  return { opened, closed, openVideo: (track, options) => reader('video', track, options),
    openAudio: (track, options) => reader('audio', track, options) }
}

async function runtimeFixture(t, readerOptions) {
  const mediaRoot = await mkdtemp(join(tmpdir(), 'harness-cloak-capture-'))
  t.after(() => rm(mediaRoot, { recursive: true, force: true }))
  const fixture = sessionFixture(), readers = fakeReaders(readerOptions)
  const runtime = createMediaCaptureRuntime({ mediaRoot, getSession: () => fixture.session, readers })
  return { ...fixture, mediaRoot, readers, runtime }
}

test('discovery returns every actual room publication and distinct source without credentials', async t => {
  const { runtime, session } = await runtimeFixture(t)
  const result = runtime.streams(base)
  assert.deepEqual(result.streams.map(item => [item.userId, item.publicationId, item.source]), [
    ['alice', 'screen', 'screen_share'], ['alice', 'mic', 'microphone'],
    ['alice', 'screenAudio', 'screen_share_audio'], ['bob', 'camera', 'camera'],
  ])
  assert.deepEqual(Object.keys(result.streams[0]), ['userId', 'publicationId', 'kind', 'source', 'muted', 'subscribed'])
  session.scope = 'participant'
  assert.throws(() => runtime.streams(base), /listening permission/)
  session.scope = 'room'
  assert.throws(() => runtime.streams({ ...base, conversationId: 'other' }), /current bound room/)
})

test('capture validates operation IDs and caller paths before effects and rejects unavailable participants', async t => {
  const { runtime, mediaRoot } = await runtimeFixture(t)
  assert.throws(() => runtime.capture(command('image', { operationId: '../escape' })), /Invalid/)
  assert.throws(() => runtime.capture(command('image', { path: '/tmp/stolen' })), /Invalid/)
  assert.throws(() => runtime.capture(command('video', { durationSeconds: 31 })), /duration/)
  await assert.rejects(runtime.capture(command('image', { userId: 'missing' })), /no longer in/)
  assert.deepEqual(await readdir(mediaRoot), [])
})

test('PNG capture runs real ffmpeg, keeps exact operation ownership and truthful next-frame metadata', async t => {
  const { runtime, readers, mediaRoot } = await runtimeFixture(t)
  const result = await runtime.capture(command('image'))
  assert.equal(result.files[0].path, join(mediaRoot, `${operationId}.png`))
  assert.equal(result.files[0].mediaType, 'image/png')
  const bytes = await readFile(result.files[0].path)
  assert.deepEqual(bytes.subarray(0, 8), Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]))
  assert.equal(result.files[0].sha256, createHash('sha256').update(bytes).digest('hex'))
  assert.equal(result.files[0].byteLength, bytes.length)
  assert.equal((await stat(result.files[0].path)).mode & 0o777, 0o600)
  assert.deepEqual(readers.closed, ['video'])
  assert.equal(result.video.capture, 'next_received_frame')
  assert.equal(result.video.outputFrames, 1)
  await runtime.cleanup()
  assert.equal((await readdir(mediaRoot)).length, 1, 'success file belongs to the C# consumer')
})

test('sampled MP4 losslessly includes stereo sound and retains its original PCM WAV', async t => {
  const { runtime, readers, alice } = await runtimeFixture(t)
  const result = await runtime.capture(command('video', { durationSeconds: 1, audioPublicationId: 'screenAudio' }))
  assert.deepEqual(result.files.map(item => item.mediaType), ['video/mp4', 'audio/wav'])
  assert.equal(result.video.outputFrames, 30)
  assert.equal(result.video.framesPerSecond, 30)
  assert.equal(result.video.sampledSourceFrames, 1)
  assert.deepEqual(result.video.sourceTimestampsUs, Array(30).fill('123'))
  assert.ok(Number.isFinite(Date.parse(result.video.firstFrameAt)))
  assert.ok(result.video.samplingElapsedMilliseconds < 1000)
  assert.ok(result.audio.samples > 0 && result.audio.samples <= 48000)
  assert.equal(result.audio.capturedSamples, result.audio.samples)
  assert.equal(result.audio.sampleRate, 48000)
  assert.equal(result.audio.channels, 2)
  assert.equal(result.audio.bitsPerSample, 16)
  assert.equal(result.audio.publicationId, 'screenAudio')
  assert.ok(result.audio.firstAudioOffsetSeconds >= 0 && result.audio.firstAudioOffsetSeconds < 1)
  assert.equal(result.video.audioMuxed, true)
  assert.equal(result.video.audioCodec, 'flac')
  assert.equal(result.captureWindow.durationSeconds, 1)
  assert.equal(result.captureWindow.clock, 'receiver_monotonic')
  assert.equal(result.captureWindow.alignment, 'best_effort_receiver_clock')
  assert.match(result.audio.synchronization, /source synchronization is not guaranteed/)
  const audio = await readFile(result.files[1].path)
  assert.equal(audio.toString('ascii', 0, 4), 'RIFF')
  assert.equal(audio.readUInt16LE(22), 2)
  assert.equal(audio.readUInt32LE(24), 48000)
  assert.equal(audio.readUInt16LE(32), 4)
  assert.equal(audio.readUInt32LE(40), result.audio.samples * 4)
  assert.equal(audio.length, 44 + result.audio.samples * 4)
  const { stdout } = await execute('ffprobe', ['-v', 'error', '-show_entries', 'stream=codec_name,codec_type,width,height,nb_read_frames,sample_rate,channels,start_time:format=duration',
    '-count_frames', '-of', 'json', result.files[0].path])
  const metadata = JSON.parse(stdout)
  const picture = metadata.streams.find(item => item.codec_type === 'video')
  const sound = metadata.streams.find(item => item.codec_type === 'audio')
  assert.equal(picture.codec_name, 'h264')
  assert.equal(picture.nb_read_frames, '30')
  assert.equal(sound.codec_name, 'flac')
  assert.equal(sound.sample_rate, '48000')
  assert.equal(sound.channels, 2)
  assert.ok(Math.abs(Number(sound.start_time) - result.audio.firstAudioOffsetSeconds) <= 1 / 48000 + 1e-9,
    `FLAC start ${sound.start_time} must match receiver offset ${result.audio.firstAudioOffsetSeconds} to one sample of MP4 timestamp quantization`)
  const { stdout: decoded } = await execute('ffmpeg', ['-v', 'error', '-i', result.files[0].path,
    '-map', '0:a:0', '-c:a', 'pcm_s16le', '-f', 's16le', 'pipe:1'], { encoding: 'buffer', maxBuffer: 256 * 1024 })
  assert.deepEqual(decoded, audio.subarray(44), 'lossless muxing preserves every retained PCM sample')
  assert.deepEqual(readers.opened.map(item => item[0]), ['video', 'audio'])
  assert.equal(readers.opened[1][1], alice.trackPublications.get('screenAudio').track)
})

test('a valid delayed first video frame does not buffer old audio or exhaust its receive queue', async t => {
  const realNow = performance.now.bind(performance)
  let clockAdvance = 0
  t.mock.method(performance, 'now', () => realNow() + clockAdvance)
  const fixture = await runtimeFixture(t), native = nativeFixture()
  let openAudio, releaseVideo, audioValue = 17, released = false
  const audioOpened = new Promise(resolve => { openAudio = resolve })
  const videoReady = new Promise(resolve => { releaseVideo = resolve })
  native.client.copyBuffer = (pointer, size) => {
    native.copied.push([pointer, size])
    return new Uint8Array(size).fill(audioValue)
  }
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: {
      openVideo() { return { next() { return videoReady }, take() { return null }, close() {} } },
      openAudio(track, options) {
        const reader = native.readers.openAudio(track, options)
        openAudio()
        return { ...reader, next(signal) {
          const result = reader.next(signal)
          queueMicrotask(() => native.audio())
          return result
        } }
      },
    } })
  const capture = runtime.capture(command('video', { durationSeconds: 1, audioPublicationId: 'screenAudio' }))
  const outcome = capture.then(result => ({ result }), error => ({ error }))
  try {
    await audioOpened
    for (let index = 0; index < 250; index++) {
      clockAdvance = index * 20
      native.audio()
    }
    assert.equal(native.copied.length, 0, 'the pre-window PCM never enters JS retention')
    assert.equal(native.disposed.length, 250, 'every excluded native frame remains owned and disposed')
    assert.equal(native.client.listenerCount('ffi_event'), 1, 'the valid pending receiver was not failed by queue exhaustion')
    audioValue = 42
    released = true
    releaseVideo({ width: 2, height: 2, rotation: 0, timestampUs: 123n,
      receivedAt: performance.now(), data: new Uint8Array(16).fill(255) })
    const { result, error } = await outcome
    if (error) throw error
    const wav = await readFile(result.files[1].path)
    assert.ok(result.audio.samples > 0)
    assert.ok(wav.subarray(44).every(byte => byte === 42), 'only the new in-window audio is retained')
    assert.equal(result.video.audioMuxed, true)
    assert.equal(native.client.listenerCount('ffi_event'), 0)
  } finally {
    if (!released) releaseVideo({ width: 2, height: 2, rotation: 0, timestampUs: 123n,
      receivedAt: performance.now(), data: new Uint8Array(16).fill(255) })
    await runtime.cancel(operationId)
    await outcome
  }
})

test('audio-only preserves stereo PCM without padding or samples beyond its receiver window', async t => {
  let now = 0
  t.mock.method(performance, 'now', () => now)
  const fixture = await runtimeFixture(t)
  const leftRight = Buffer.alloc(3840)
  for (let index = 0; index < 960; index++) {
    leftRight.writeInt16LE(index * 10, index * 4)
    leftRight.writeInt16LE(-index * 7, index * 4 + 2)
  }
  const reverse = Buffer.from(leftRight).reverse()
  const frames = [
    { samplesPerChannel: 960, data: leftRight, receivedAt: 0 },
    { samplesPerChannel: 960, data: reverse, receivedAt: 20 },
    { samplesPerChannel: 960, data: leftRight, receivedAt: 1000 },
  ]
  let closed = false
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...fixture.readers, openAudio(track, options) { return {
      async next(signal) {
        signal.throwIfAborted()
        if (frames.length === 3) assert.equal(options.admitFrame(0), true, 'audio-only can establish its first window')
        else {
          assert.equal(options.admitFrame(-1), false)
          assert.equal(options.admitFrame(999), true)
          assert.equal(options.admitFrame(1000), false, 'audio-only stops native admission after its deadline too')
        }
        const frame = frames.shift(); now = frame.receivedAt; return frame
      },
      take() { return frames.shift() ?? null },
      close() { closed = true },
    } } } })
  const result = await runtime.capture(command('audio', { durationSeconds: 1 }))
  assert.equal(closed, true)
  assert.equal(result.audio.samples, 1920)
  assert.equal(result.audio.capturedSamples, 1920)
  assert.equal(result.audio.durationSeconds, 0.04)
  assert.equal(result.audio.firstAudioOffsetSeconds, 0)
  assert.equal(result.audio.lastAudioOffsetSeconds, 0.02)
  assert.equal(result.captureWindow.durationSeconds, 1)
  assert.equal(result.audio.publicationId, 'mic')
  const wav = await readFile(result.files[0].path)
  assert.equal(wav.readUInt32LE(40), 7680)
  assert.deepEqual(wav.subarray(44), Buffer.concat([leftRight, reverse]))
  assert.equal((await readdir(fixture.mediaRoot)).length, 1)
})

test('slow audio file writes retain queued PCM received before the deadline without waiting for later media', async t => {
  let now = 0
  t.mock.method(performance, 'now', () => now)
  const fixture = await runtimeFixture(t)
  const probe = await open(join(fixture.mediaRoot, 'descriptor-probe'), 'wx')
  const prototype = Object.getPrototypeOf(probe), originalWrite = prototype.write
  await probe.close(); await rm(join(fixture.mediaRoot, 'descriptor-probe'))
  t.mock.method(prototype, 'write', async function (...args) {
    const result = await Reflect.apply(originalWrite, this, args)
    if (args[0].byteLength === 3840) now = 1000
    return result
  })
  const data = new Uint8Array(3840).fill(17)
  const queued = [20, 40].map(receivedAt => ({ samplesPerChannel: 960, data, receivedAt }))
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...fixture.readers, openAudio() { return {
      async next() { return { samplesPerChannel: 960, data, receivedAt: 0 } },
      take() { return queued.shift() ?? null }, close() {},
    } } } })
  const result = await runtime.capture(command('audio', { durationSeconds: 1 }))
  assert.equal(result.audio.samples, 2880)
  assert.equal(result.audio.lastAudioOffsetSeconds, 0.04)
  const wav = await readFile(result.files[0].path)
  assert.deepEqual(wav.subarray(44), Buffer.concat([data, data, data]))
})

test('a companion with no actual in-window PCM fails rather than manufacturing silence', async t => {
  const fixture = await runtimeFixture(t)
  let videoTime
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...fixture.readers,
      openVideo(track, options) {
        const source = fixture.readers.openVideo(track, options)
        return { ...source, async next(signal) { const frame = await source.next(signal); videoTime = frame.receivedAt; return frame } }
      },
      openAudio() { return { async next() { return { samplesPerChannel: 960, data: new Uint8Array(3840), receivedAt: videoTime + 1000 } }, take() { return null }, close() {} } },
    } })
  await assert.rejects(runtime.capture(command('video', { durationSeconds: 1, audioPublicationId: 'screenAudio' })), error =>
    error instanceof AggregateError && error.errors.some(item => item.message.includes('No actual audio samples')))
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('canceling the in-place audio mux joins it before retiring both exact files', async t => {
  const fixture = await runtimeFixture(t)
  let enteredMux, joined = false
  const muxReady = new Promise(resolve => { enteredMux = resolve })
  const spawnChild = (executable, args, options) => {
    if (!args.includes('flac')) return spawn(executable, args, options)
    assert.ok(Number.isInteger(options.stdio[3]), 'mux inherits the exact live WAV descriptor')
    const child = new EventEmitter()
    child.stdin = new Writable({ write(chunk, encoding, callback) { callback() } })
    child.stdout = new PassThrough(); child.stderr = new PassThrough()
    child.kill = signal => {
      assert.equal(signal, 'SIGKILL')
      setImmediate(() => { child.stdout.end(); child.stderr.end(); joined = true; child.emit('close', null, signal) })
      return true
    }
    enteredMux()
    return child
  }
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: fixture.readers, spawnChild })
  const capture = runtime.capture(command('video', { durationSeconds: 1, audioPublicationId: 'screenAudio' }))
  const failed = assert.rejects(capture, error => error.mediaCleanupUnconfirmed !== true)
  await muxReady
  await runtime.cancel(operationId)
  await failed
  assert.equal(joined, true)
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('lossless mux errors remove joined partial MP4 and WAV without an orphan side file', async t => {
  const fixture = await runtimeFixture(t)
  const spawnChild = (executable, args, options) => {
    const modified = args.map(argument => argument === 'flac' ? 'fixture-missing-audio-encoder' : argument)
    return spawn(executable, modified, options)
  }
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: fixture.readers, spawnChild })
  await assert.rejects(runtime.capture(command('video', { durationSeconds: 1, audioPublicationId: 'screenAudio' })), error =>
    error.mediaCleanupUnconfirmed !== true && error.message.includes('encoding failed'))
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('cancellation physically joins ffmpeg and removes failed output before settlement, runtime remains reusable', async t => {
  const { runtime, mediaRoot, readers } = await runtimeFixture(t)
  const capture = runtime.capture(command('video', { durationSeconds: 2 }))
  const rejection = assert.rejects(capture)
  await new Promise(resolve => setTimeout(resolve, 80))
  await runtime.cancel(operationId)
  await rejection
  assert.deepEqual(await readdir(mediaRoot), [])
  assert.deepEqual(readers.closed, ['video'])
  const result = await runtime.capture(command('image'))
  assert.equal(result.files.length, 1)
})

test('room generation changes invalidate an in-flight capture and do not return stale media', async t => {
  let fixture
  fixture = await runtimeFixture(t, { onFirstFrame() { fixture.session.generation = {} } })
  await assert.rejects(fixture.runtime.capture(command('image')))
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
  assert.equal(fixture.room.eventNames().length, 0)
})

test('unconfirmed native cleanup retains the exact output and prevents renewed admission', async t => {
  const cleanupError = new Error('native cleanup failed')
  const { runtime, mediaRoot } = await runtimeFixture(t, { closeError: cleanupError })
  const retainsCleanupFailure = error => error === cleanupError || error?.cause && retainsCleanupFailure(error.cause)
    || error instanceof AggregateError && error.errors.some(retainsCleanupFailure)
  await assert.rejects(runtime.capture(command('image')), error => {
    assert.equal(error.mediaCleanupUnconfirmed, true)
    assert.ok(retainsCleanupFailure(error))
    return true
  })
  assert.deepEqual(await readdir(mediaRoot), [`${operationId}.png`])
  for (const operation of [() => runtime.capture(command('image')), () => runtime.settled(), () => runtime.cleanup()])
    await assert.rejects(operation(), error => error.mediaCleanupUnconfirmed === true)
  assert.deepEqual(await readdir(mediaRoot), [`${operationId}.png`])
})

test('capture never overwrites an existing result or follows a caller-planted symlink', async t => {
  const { runtime, mediaRoot } = await runtimeFixture(t)
  const target = join(mediaRoot, 'retained.txt')
  await writeFile(target, 'retained')
  await symlink(target, join(mediaRoot, `${operationId}.png`))
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed !== true)
  assert.equal(await readFile(target, 'utf8'), 'retained')
  assert.equal((await readdir(mediaRoot)).length, 2)
})

test('failed initial file identity acquisition closes the descriptor and retains exact ownership for settlement', async t => {
  const { runtime, mediaRoot } = await runtimeFixture(t)
  const probePath = join(mediaRoot, 'file-handle-probe')
  const probe = await open(probePath, 'wx')
  const prototype = Object.getPrototypeOf(probe)
  await probe.close()
  await rm(probePath)
  const original = new Error('fixture initial file stat failed')
  let acquired
  t.mock.method(prototype, 'stat', async function () { acquired = this; throw original })
  const retainsOriginal = error => error === original || error?.cause && retainsOriginal(error.cause)
    || error instanceof AggregateError && error.errors.some(retainsOriginal)
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed === true && retainsOriginal(error))
  assert.equal(acquired.fd, -1)
  assert.deepEqual(await readdir(mediaRoot), [`${operationId}.png`])
  await assert.rejects(runtime.settled(), error => error.mediaCleanupUnconfirmed === true)
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed === true)
})

test('failed ffmpeg output is bounded, child is joined, and partial result is removed', async t => {
  const fixture = await runtimeFixture(t)
  let joined = false, killed = false
  const spawnChild = (executable, args, options) => {
    assert.equal(executable, 'ffmpeg')
    assert.equal(options.detached, false)
    assert.ok(args.includes('pipe:0')); assert.ok(args.includes('pipe:1'))
    const child = new EventEmitter()
    child.stdin = new Writable({ write(chunk, encoding, callback) { callback() } })
    child.stdout = new PassThrough(); child.stderr = new PassThrough()
    child.kill = signal => {
      assert.equal(signal, 'SIGKILL'); killed = true
      setImmediate(() => { child.stdout.end(); child.stderr.end(); joined = true; child.emit('close', null, 'SIGKILL') })
      return true
    }
    setImmediate(() => child.stdout.end(Buffer.alloc(MEDIA_CAPTURE_LIMITS.maximumBytes + 1)))
    return child
  }
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: fixture.readers, spawnChild })
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed !== true)
  assert.equal(killed, true); assert.equal(joined, true)
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('encoder backpressure never extends the requested source sampling interval', async t => {
  let now = 0, writes = 0, samples = 0, joined = false
  t.mock.method(performance, 'now', () => now)
  const fixture = await runtimeFixture(t)
  const spawnChild = () => {
    const child = new EventEmitter()
    child.stdin = new Writable({ write(chunk, encoding, callback) {
      writes++
      now = 1000 // The first write consumes the entire requested one-second interval.
      callback()
    } })
    child.stdout = new PassThrough()
    child.stderr = new PassThrough()
    child.kill = signal => {
      assert.equal(signal, 'SIGKILL')
      setImmediate(() => { child.stdout.end(); child.stderr.end(); joined = true; child.emit('close', null, signal) })
      return true
    }
    return child
  }
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...fixture.readers, openVideo(track, options) {
      const reader = fixture.readers.openVideo(track, options)
      return { ...reader, take() {
        assert.ok(now < 1000, 'a frame outside the capture interval must never be sampled')
        samples++
        return reader.take()
      } }
    } }, spawnChild })
  await assert.rejects(runtime.capture(command('video', { durationSeconds: 1 })), error =>
    error instanceof AggregateError && error.errors.some(item => item.message.includes('requested capture interval')))
  assert.equal(writes, 1)
  assert.equal(samples, 1)
  assert.equal(joined, true)
  assert.deepEqual(fixture.readers.closed, ['video'])
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('canceling an unmatched operation never cancels or joins another capture', async t => {
  const { runtime } = await runtimeFixture(t)
  const capture = runtime.capture(command('video', { durationSeconds: 1 }))
  await runtime.cancel('not-this-operation')
  assert.equal((await capture).video.outputFrames, 30)
})

test('capture holds a stream publication until it is subscribed, leaves the microphone alone and releases it after', async t => {
  const { runtime, alice, room, readers } = await runtimeFixture(t)
  const publication = alice.trackPublications.get('screenAudio'), track = publication.track
  const microphone = alice.trackPublications.get('mic'), microphoneTrack = microphone.track
  publication.subscribed = false; publication.track = undefined
  const capture = runtime.capture(command('audio', { publicationId: 'screenAudio', durationSeconds: 1 }))
  await new Promise(setImmediate)
  assert.deepEqual(room.held, [publication])
  assert.equal(publication.subscribed, true)
  assert.deepEqual(readers.opened, [])
  publication.track = track
  room.emit('trackSubscribed', track, publication, alice)
  const result = await capture
  assert.equal(result.files.length, 1)
  assert.deepEqual(room.released, [publication])
  assert.equal(microphone.track, microphoneTrack)
  assert.equal(microphone.subscribed, true)
  assert.equal(room.eventNames().length, 0)
})

test('a held publication that never subscribes times out without opening readers and is released', async t => {
  const { runtime, alice, readers, mediaRoot, room } = await runtimeFixture(t)
  const publication = alice.trackPublications.get('screen')
  publication.subscribed = false; publication.track = undefined
  await assert.rejects(runtime.capture(command('image')), /no track within five seconds/)
  assert.deepEqual(readers.opened, [])
  assert.deepEqual(await readdir(mediaRoot), [])
  assert.deepEqual(room.held, [publication])
  assert.deepEqual(room.released, [publication])
  assert.equal(room.eventNames().length, 0)
})

test('silent native input has an explicit five-second frame deadline and confirmed cleanup', async t => {
  const fixture = await runtimeFixture(t), native = nativeFixture()
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session, readers: native.readers })
  await assert.rejects(runtime.capture(command('image')), error => error instanceof AggregateError
    && error.errors.some(item => item.message.includes('no frame within five seconds')))
  assert.equal(native.client.listenerCount('ffi_event'), 0)
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('missing native EOS holds exact partial files and requires physical bridge settlement', async t => {
  const fixture = await runtimeFixture(t), native = nativeFixture({ autoEos: false, cleanupTimeoutMs: 20 })
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...native.readers, openVideo(track, options) {
      const reader = native.readers.openVideo(track, options)
      queueMicrotask(() => native.video())
      return reader
    } } })
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed === true)
  assert.deepEqual(await readdir(fixture.mediaRoot), [`${operationId}.png`])
  assert.equal(native.client.listenerCount('ffi_event'), 1)
  await assert.rejects(runtime.settled(), error => error.mediaCleanupUnconfirmed === true)
  native.eos()
  assert.equal(native.client.listenerCount('ffi_event'), 0)
  await assert.rejects(runtime.cleanup(), error => error.mediaCleanupUnconfirmed === true)
})

test('failure to acquire a returned native stream holds output and poisons capture admission', async t => {
  const fixture = await runtimeFixture(t), native = nativeFixture()
  native.client.request = () => ({ stream: { handle: {} } })
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session, readers: native.readers })
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed === true)
  assert.deepEqual(await readdir(fixture.mediaRoot), [`${operationId}.png`])
  await assert.rejects(runtime.capture(command('image')), error => error.mediaCleanupUnconfirmed === true)
  await assert.rejects(runtime.settled(), error => error.mediaCleanupUnconfirmed === true)
  await assert.rejects(runtime.cleanup(), error => error.mediaCleanupUnconfirmed === true)
})

test('native capture honors exact existing video and image pixel contracts', async t => {
  const video = nativeFixture()
  const rejected = video.readers.openVideo({ ffi_handle: { handle: 5n } }, { assertCurrent() {} })
  video.video({ width: 3840, height: 2160 })
  await assert.rejects(rejected.next(new AbortController().signal), /8000000 pixels/)
  assert.equal(video.copied.length, 0)
  await rejected.close()

  const fixture = await runtimeFixture(t), image = nativeFixture()
  let admittedBytes = 0
  image.client.copyBuffer = (pointer, size) => { admittedBytes = size; throw new Error('fixture reached admitted copy') }
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...image.readers, openVideo(track, options) {
      const reader = image.readers.openVideo(track, options)
      queueMicrotask(() => image.video({ width: 4096, height: 4096 }))
      return reader
    } } })
  await assert.rejects(runtime.capture(command('image')), error => error instanceof AggregateError
    && error.errors.some(item => item.message === 'fixture reached admitted copy'))
  assert.equal(admittedBytes, 16_777_216 * 4, 'image contract permits exactly 16 Mi pixels')
  assert.deepEqual(await readdir(fixture.mediaRoot), [])
})

test('pinned native video and audio readers receive local frames and confirm EOS without a room or network', async () => {
  // Give this native engine its own process and join its global runtime. The
  // local source must use a real codec-sized frame; 2x2 producer input crashes
  // the upstream native frame pipeline before this receiver can validate it.
  // The pinned buffered AudioSource emits silence on its own 10 ms clock when
  // empty. Direct mode has no producer clock and requires 10 ms input blocks,
  // so scheduling cannot insert silence before our exact 20 ms receiver frame.
  const code = `
    import assert from 'node:assert/strict';
    import { VideoSource, VideoFrame, VideoBufferType, LocalVideoTrack, AudioSource, AudioFrame, LocalAudioTrack, dispose } from '@livekit/rtc-node';
    import { loadNativeMediaReaders } from './media-capture.mjs';
    const readers = await loadNativeMediaReaders();
    const source = new VideoSource(16, 16), track = LocalVideoTrack.createVideoTrack('capture-fixture', source);
    const reader = readers.openVideo(track, { assertCurrent() {} });
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(new Error('offline native fixture timed out')), 2000);
    try {
      source.captureFrame(new VideoFrame(new Uint8Array(1024).fill(255), 16, 16, VideoBufferType.RGBA));
      const frame = await reader.next(controller.signal);
      await reader.close();
      const audioSource = new AudioSource(48000, 2, 0), audioTrack = LocalAudioTrack.createAudioTrack('capture-audio-fixture', audioSource);
      const audioReader = readers.openAudio(audioTrack, { assertCurrent() {} });
      let audio;
      try {
        const expected = new Uint8Array(3840), expectedSamples = new DataView(expected.buffer);
        // AudioFrame.protoInfo addresses the backing buffer's start in RTC 1.2.1;
        // use separately owned frames rather than nonzero-offset typed views.
        for (let block = 0; block < 2; block++) {
          const input = AudioFrame.create(48000, 2, 480);
          for (let i = 0; i < input.data.length; i += 2) {
            input.data[i] = block === 0 ? 7000 : 19000; input.data[i + 1] = block === 0 ? -3000 : -17000;
            expectedSamples.setInt16(block * 1920 + i * 2, input.data[i], true);
            expectedSamples.setInt16(block * 1920 + (i + 1) * 2, input.data[i + 1], true);
          }
          await audioSource.captureFrame(input);
        }
        audio = await audioReader.next(controller.signal);
        assert.equal(Buffer.compare(audio.data, expected), 0, 'receiver must retain every sample and the order of both supplied stereo blocks');
      } finally { await audioReader.close(); await audioTrack.close(); await audioSource.close(); }
      const samples = new DataView(audio.data.buffer, audio.data.byteOffset, audio.data.byteLength);
      console.log(JSON.stringify({ width: frame.width, height: frame.height, bytes: frame.data.length, timestamp: typeof frame.timestampUs, audioBytes: audio.data.length, left: samples.getInt16(0, true), right: samples.getInt16(2, true) }));
    } finally { clearTimeout(timeout); await reader.close(); await track.close(); await source.close(); await dispose(); }
  `
  const { stdout } = await execute(process.execPath, ['--input-type=module', '-e', code], {
    cwd: new URL('.', import.meta.url), timeout: 8_000, maxBuffer: 32 * 1024,
  })
  assert.deepEqual(JSON.parse(stdout.trim().split('\n').at(-1)), { width: 16, height: 16, bytes: 1024, timestamp: 'bigint', audioBytes: 3840, left: 7000, right: -3000 })
})

test('cancelling every capture keeps the bridge\'s reason, whether an Error or a string', async () => {
  const root = await mkdtemp(join(tmpdir(), 'harness-media-cancel-'))
  try {
    const publication = { sid: 'screen', kind: 2, muted: false, subscribed: true, source: 3,
      track: { ffi_handle: { handle: 1n } } }
    const participant = { identity: 'alice', trackPublications: new Map([['screen', publication]]) }
    const session = { scope: 'room', canListen: true, scopeId: 'server', conversationId: 'channel', generation: 1,
      room: { remoteParticipants: new Map([['alice', participant]]), on() {}, off() {}, hold: () => () => {} } }
    const reader = { take: () => null, close: async () => {},
      next: signal => new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason))) }
    for (const [cause, expected] of [['Cloak media is reconnecting.', 'Cloak media is reconnecting.'],
      [new Error('The binding changed.'), 'The binding changed.'], ['', 'Cloak media capture was canceled.']]) {
      const runtime = createMediaCaptureRuntime({ mediaRoot: join(root, 'media'), getSession: () => session,
        readers: { openVideo: () => reader, openAudio: () => reader } })
      const task = runtime.capture(command('video', { durationSeconds: 1 }))
      await new Promise(resolve => setTimeout(resolve, 50))
      runtime.cancelAll(cause)
      await assert.rejects(task, error => error.message === expected)
      await runtime.settled()
    }
  } finally { await rm(root, { recursive: true, force: true }) }
})

test('a silent gap longer than five seconds inside an audio window keeps the PCM received around it', async t => {
  let now = 0
  t.mock.method(performance, 'now', () => now)
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const fixture = await runtimeFixture(t)
  const pcm = Buffer.alloc(3840, 1)
  let pending = null
  const runtime = createMediaCaptureRuntime({ mediaRoot: fixture.mediaRoot, getSession: () => fixture.session,
    readers: { ...fixture.readers, openAudio() { let calls = 0; return {
      next(signal) {
        signal.throwIfAborted()
        if (++calls === 1) return Promise.resolve({ samplesPerChannel: 960, data: pcm, receivedAt: 0 })
        return new Promise((resolve, reject) => {
          pending = resolve
          signal.addEventListener('abort', () => reject(signal.reason), { once: true })
        })
      },
      take() { return null },
      close() {},
    } } } })
  const capture = runtime.capture(command('audio', { durationSeconds: 10 }))
  let failed = null
  capture.catch(error => { failed = error })
  const settle = async () => { for (let index = 0; index < 20; index++) await new Promise(resolve => setImmediate(resolve)) }
  // The capture creates its files on the libuv pool before it reads, so a fixed number of turns is not
  // enough under load: wait (by the unmocked wall clock) until it is waiting on the reader.
  const waitForRead = async () => {
    for (const deadline = Date.now() + 10_000; !pending && !failed && Date.now() < deadline;)
      await new Promise(resolve => setImmediate(resolve))
  }
  await waitForRead()
  assert.ok(pending, 'the capture is waiting for in-window PCM')
  // Six silent seconds: past the first-frame timeout, still inside the ten-second window.
  now = 6_000; t.mock.timers.tick(6_000); await settle()
  assert.equal(failed, null, 'six silent seconds inside the window do not fail the capture')
  pending({ samplesPerChannel: 960, data: pcm, receivedAt: 6_000 }); pending = null
  await waitForRead()
  now = 10_000; t.mock.timers.tick(4_000); await settle()
  const result = await capture
  assert.equal(result.audio.samples, 1920)
  assert.equal(result.audio.lastAudioOffsetSeconds, 6)
})
