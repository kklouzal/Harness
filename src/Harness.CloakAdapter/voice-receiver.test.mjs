import test from 'node:test'
import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { VoiceMediaSession } from '@cloak-software/bot-sdk'
import { createVoiceFrameReceiver } from './voice-receiver.mjs'
import { consumeVoiceFrames, observeVoiceRoomLoss, PcmBufferBudget, refreshAllowedVoiceSubscriptions, voiceMediaReadiness } from './bridge.mjs'
import { createVoiceInputOwner } from './voice-engine.mjs'

const pcm = () => ({ data: new Int16Array(320).fill(1_000), sampleRate: 16_000, channels: 1, samplesPerChannel: 320 })
function tap(identity) {
  const queue = []
  let pending, ended = false, reads = 0, returned = 0
  const audio = { identity, frames: { [Symbol.asyncIterator]() { return {
    next() {
      reads++
      if (queue.length) return Promise.resolve({ done: false, value: queue.shift() })
      if (ended) return Promise.resolve({ done: true })
      return new Promise(resolve => { pending = resolve })
    },
    async return() { returned++; ended = true; pending?.({ done: true }); pending = null; return { done: true } },
  } } } }
  return { audio,
    push(frame = pcm()) { if (pending) { const resolve = pending; pending = null; resolve({ done: false, value: frame }) } else queue.push(frame) },
    end() { ended = true; pending?.({ done: true }); pending = null },
    get reads() { return reads }, get returned() { return returned },
  }
}

test('bounded merger holds one pending read on idle taps while active frames progress', async () => {
  const session = new EventEmitter()
  const released = []
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: data => released.push(data) })
  const idle = tap('idle'), active = tap('active')
  session.emit('audio', idle.audio)
  session.emit('audio', active.audio)
  const iterator = receiver[Symbol.asyncIterator]()
  for (let index = 0; index < 1_000; index++) {
    const frame = pcm()
    active.push(frame)
    const item = await iterator.next()
    assert.equal(item.value.identity, 'active')
    assert.equal(item.value.frame, frame)
  }
  assert.equal(idle.reads, 1)
  await iterator.return()
  assert.equal(idle.returned, 1)
  assert.equal(active.returned, 1)
  assert.equal(session.listenerCount('audio'), 0)
  assert.equal(released.length, 0)
})

test('public tap EOF flushes valid speech promptly while another participant remains idle', async () => {
  const session = new EventEmitter()
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: () => {} })
  const active = tap('speaker'), idle = tap('idle')
  session.emit('audio', idle.audio)
  session.emit('audio', active.audio)
  for (let frame = 0; frame < 15; frame++) active.push()
  active.end()
  let publish
  const published = new Promise(resolve => { publish = resolve })
  const work = consumeVoiceFrames(receiver, () => true, async (identity, bytes) => publish({ identity, bytes: bytes.length }))
  assert.deepEqual(await published, { identity: 'speaker', bytes: 9_600 })
  await receiver.close()
  await work
})

test('ordered per-source EOF prevents same-member microphone fragments from being concatenated', async () => {
  const session = new EventEmitter()
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: () => {} })
  const first = tap('speaker')
  session.emit('audio', first.audio)
  for (let frame = 0; frame < 9; frame++) first.push()
  first.end()
  const iterator = receiver[Symbol.asyncIterator]()
  let endings = 0
  const published = []
  async function* frames() {
    while (true) {
      const item = await iterator.next()
      if (item.done) return
      yield item.value
      if (item.value.kind !== 'source_end') continue
      if (++endings === 2) { await iterator.return(); return }
      const replacement = tap('speaker')
      session.emit('audio', replacement.audio)
      for (let frame = 0; frame < 9; frame++) replacement.push()
      replacement.end()
    }
  }
  await consumeVoiceFrames(frames(), () => true, async (_, bytes) => published.push(bytes))
  assert.equal(endings, 2)
  assert.equal(published.length, 0)
})

test('replacement EOF is ordered after an already-ready old frame and before the new source', async () => {
  const session = new EventEmitter()
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: () => {} })
  const first = tap('speaker')
  session.emit('audio', first.audio)
  first.push()
  const iterator = receiver[Symbol.asyncIterator]()
  const one = await iterator.next()
  const second = tap('speaker')
  session.emit('audio', second.audio)
  second.push()
  const end = await iterator.next()
  const two = await iterator.next()
  assert.equal(end.value.kind, 'source_end')
  assert.equal(end.value.sourceId, one.value.sourceId)
  assert.notEqual(two.value.sourceId, one.value.sourceId)
  await iterator.return()
})

test('receiver admission fails explicitly without allocating a 65th tap iterator', async () => {
  const session = new EventEmitter()
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: () => {} })
  for (let index = 0; index < 64; index++) session.emit('audio', tap(`speaker-${index}`).audio)
  let created = false
  session.emit('audio', { identity: 'overflow', frames: { [Symbol.asyncIterator]() { created = true } } })
  assert.equal(created, false)
  const iterator = receiver[Symbol.asyncIterator]()
  await assert.rejects(iterator.next(), /tap admission is full/)
  await iterator.return()
})

test('closing joins a pending handoff and releases only receiver-unreachable queued frames', async () => {
  const session = new EventEmitter()
  const released = []
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: data => released.push(data) })
  const source = tap('speaker')
  session.emit('audio', source.audio)
  const frame = pcm()
  source.push(frame)
  await receiver.close()
  assert.deepEqual(released, [frame.data])
  assert.equal(source.returned, 1)
})

async function sdkFixture({ nativeOwner = false } = {}) {
  const native = new EventEmitter()
  const delayed = []
  const inputs = []
  const opening = new Set()
  const addedInput = source => {
    inputs.push(source)
    for (const entry of opening) if (inputs.length >= entry.count) { opening.delete(entry); entry.resolve() }
  }
  const track = { kind: 1 }
  const peer = { identity: 'speaker', trackPublications: new Map() }
  const publication = { kind: 1, track,
    setSubscribed(value) { if (value) delayed.push(() => native.emit('trackSubscribed', track, publication, peer)); else native.emit('trackUnsubscribed', track, publication, peer) } }
  peer.trackPublications.set('microphone', publication)
  native.remoteParticipants = new Map([['speaker', peer]])
  native.localParticipant = { identity: 'bot', info: { permission: { canPublish: true } }, publishTrack: async () => {} }
  native.e2eeManager = { keyProvider: { setKey: async () => {} } }
  let disconnects = 0, sourceCloses = 0
  native.connect = async () => {}
  native.disconnect = async () => { disconnects++ }
  class Room { constructor() { return native } }
  class AudioSource { async close() { sourceCloses++ } }
  class AudioStream {
    constructor() { this.tap = tap('speaker'); addedInput(this.tap) }
    getReader() {
      const iterator = this.tap.audio.frames[Symbol.asyncIterator]()
      return { read: () => iterator.next(), cancel: () => iterator.return() }
    }
  }
  const budget = new PcmBufferBudget()
  class NativeSource {
    constructor() { addedInput(this) }
    start(controller) { this.controller = controller }
    push(frame = pcm()) { this.controller.enqueue(frame) }
    cancel() {}
  }
  const owner = nativeOwner ? createVoiceInputOwner(NativeSource, budget, 64, { getIdentity: () => 'speaker' }) : null
  const engine = { Room, AudioSource, AudioStream: owner?.AudioStream ?? AudioStream, EncryptionType: { GCM: 1 },
    TrackKind: { KIND_AUDIO: 1 }, TrackSource: { SOURCE_MICROPHONE: 1 },
    TrackPublishOptions: class {}, LocalAudioTrack: { createAudioTrack: () => ({}) } }
  const session = await VoiceMediaSession.attach({ engine, url: 'fixture', token: 'fixture',
    botId: 'bot', serverId: 'server', voiceKey: { scope: 'room', key: new Uint8Array(32) },
    keys: { voiceFrameKeyFor: () => new Uint8Array(32) }, connectionReporter: () => {},
    receiveSampleRate: 16_000, receiveChannels: 1 })
  native.emit('trackSubscribed', track, publication, peer)
  return { session, native, inputs, delayed, track, publication, peer, owner, budget,
    get disconnects() { return disconnects }, get sourceCloses() { return sourceCloses },
    opened(count) { return inputs.length >= count ? Promise.resolve() : new Promise(resolve => opening.add({ count, resolve })) },
  }
}

test('actual pinned SDK initial taps replay through delayed subscription events and future taps remain visible', async () => {
  const fixture = await sdkFixture()
  const receiver = createVoiceFrameReceiver(fixture.session, { releaseFrame: () => {} })
  try {
    // The initial public event happened before registration. The supported
    // subscription cycle must produce the replacement event after registration.
    await refreshAllowedVoiceSubscriptions(fixture.session, () => true, ['speaker'])
    assert.equal(fixture.delayed.length, 1)
    const iterator = receiver[Symbol.asyncIterator]()
    const pending = iterator.next()
    fixture.delayed.shift()()
    // Source opening happens only in response to an actual emitted tap.
    await fixture.opened(1)
    fixture.inputs[0].push()
    assert.equal((await pending).value.identity, 'speaker')
    fixture.native.emit('trackSubscribed', fixture.track, fixture.publication, fixture.peer)
    assert.equal((await iterator.next()).value.kind, 'source_end')
    const future = iterator.next()
    await fixture.opened(2)
    fixture.inputs[1].push()
    assert.equal((await future).value.identity, 'speaker')
    await iterator.return()
  } finally { await receiver.close(); await fixture.session.detach() }
})

test('pinned SDK ends the session and its taps when the engine drops the room', async () => {
  const fixture = await sdkFixture()
  const receiver = createVoiceFrameReceiver(fixture.session, { releaseFrame: () => {} })
  const lost = []
  observeVoiceRoomLoss(fixture.session, info => lost.push(info))
  try {
    await refreshAllowedVoiceSubscriptions(fixture.session, () => true, ['speaker'])
    fixture.delayed.shift()()
    const iterator = receiver[Symbol.asyncIterator]()
    const pending = iterator.next()
    await fixture.opened(1)
    fixture.inputs[0].push()
    assert.equal((await pending).value.identity, 'speaker')
    // rtc-node DisconnectReason.PARTICIPANT_REMOVED: what every voice leave,
    // including the SDK's own reconnect/rehome rejoin, does to the old room.
    fixture.native.emit('disconnected', 4)
    assert.equal((await iterator.next()).value.kind, 'source_end')
    assert.deepEqual(await fixture.session.closed, { reason: 'disconnected', disconnectReason: 4 })
    assert.equal(fixture.session.isClosed, true)
    await new Promise(resolve => setImmediate(resolve))
    assert.deepEqual(lost, [{ reason: 'disconnected', disconnectReason: 4 }])
    assert.equal(fixture.sourceCloses, 1)
    // The ended session is never revived: its detach no longer reaches the
    // engine, so the injected native owner remains the cleanup authority.
    await fixture.session.detach()
    assert.equal(fixture.disconnects, 0)
    await assert.rejects(fixture.session.setVoiceKey({ scope: 'room', key: new Uint8Array(32) }), /detached/)
    await iterator.return()
  } finally { await receiver.close() }
})

test('pinned SDK same-turn unsubscribe retires a swallowed native handoff without freeing claimed frames', async () => {
  for (const claimed of [false, true]) {
    const fixture = await sdkFixture({ nativeOwner: true })
    const { owner } = fixture
    const receiver = createVoiceFrameReceiver(fixture.session, {
      releaseFrame: data => owner.releaseFrame(data), claimFrame: data => owner.claimFrame(data),
      readFromSource: (id, read) => owner.readFromSource(id, read), retireSourceHandoffs: id => owner.retireSourceHandoffs(id),
    })
    try {
      await refreshAllowedVoiceSubscriptions(fixture.session, () => true, ['speaker'])
      fixture.delayed.shift()()
      const iterator = receiver[Symbol.asyncIterator]()
      const pending = iterator.next()
      await fixture.opened(1)
      const frame = pcm()
      fixture.inputs[0].push(frame)
      if (claimed) assert.equal((await pending).value.frame.data, frame.data)
      // This event races the wrapper/native-read continuation in the same turn.
      fixture.native.emit('trackUnsubscribed', fixture.track, fixture.publication, fixture.peer)
      const ended = claimed ? await iterator.next() : await pending
      assert.equal(ended.value.kind, 'source_end')
      assert.equal(fixture.budget.retainedBytes, claimed ? 640 : 0)
      if (claimed) owner.releaseFrame(frame.data)
      assert.equal(fixture.budget.retainedBytes, 0)
      await iterator.return()
    } finally {
      await receiver.close()
      await fixture.session.detach()
      await owner.cleanup()
      owner.releaseJoinedFrames()
    }
  }
})

function muteFixture(onUtterance = async () => {}) {
  let controller, clock = 0, muted = false, holdAfter = null
  const epoch = {}, member = {}, timers = new Set(), observed = new Map(), published = []
  class Source { start(value) { controller = value } async cancel() {} }
  const budget = new PcmBufferBudget()
  const owner = createVoiceInputOwner(Source, budget, 64, {
    getEpoch: () => epoch, getIdentity: () => 'speaker', getSpeakerEpoch: () => member, now: () => clock,
  })
  const native = new owner.AudioStream({}, { sampleRate: 16_000, numChannels: 1 })
  const session = new EventEmitter()
  const receiver = createVoiceFrameReceiver(session, { releaseFrame: data => owner.releaseFrame(data), now: () => clock })
  session.emit('audio', { identity: 'speaker', frames: { [Symbol.asyncIterator]() {
    const reader = native.getReader()
    return { next: () => reader.read(), return: async () => { await reader.cancel(); return { done: true } } }
  } } })
  let nativeSource
  async function* frames() {
    for await (const item of receiver) {
      yield item
      const callbacks = observed.get(item.kind) ?? []
      observed.delete(item.kind)
      for (const callback of callbacks) callback(item)
      if (holdAfter && holdAfter.kind === item.kind) {
        const gate = holdAfter
        holdAfter = null
        await gate.wait
      }
    }
  }
  const processed = kind => new Promise(resolve => observed.set(kind, [...observed.get(kind) ?? [], resolve]))
  const work = consumeVoiceFrames(frames(), () => true, async (identity, bytes, timing) => {
    published.push({ identity, bytes: Buffer.from(bytes), timing })
    await onUtterance(published.length)
  }, { inputOwner: owner, bufferBudget: budget, streamVersion: () => epoch, speakerEpoch: () => member,
    now: () => clock, isSpeakerMuted: () => muted, muteObservedAt: source => receiver.muteObservedAt(source),
    enqueueControl: event => receiver.control(event),
    setTimer: (operation, delay) => { const timer = { operation, due: clock + delay, unref() {} }; timers.add(timer); return timer },
    clearTimer: timer => timers.delete(timer),
  })
  return { receiver, owner, budget, published, timers, processed,
    push(count, sample = 1_000) {
      for (let index = 0; index < count; index++) {
        clock += 20
        const frame = pcm(); frame.data.fill(sample)
        controller.enqueue(frame)
        nativeSource = owner.frameMetadata(frame.data).sourceId
      }
    },
    drained() { return new Promise(resolve => { const stop = owner.observeSourceDrain(nativeSource, () => { stop(); resolve() }) }) },
    mute(value) {
      const handled = processed('source_mute_changed')
      muted = value
      receiver.refreshMuteState(() => muted)
      return handled
    },
    advance(milliseconds) { clock += milliseconds },
    fire(timer = [...timers][0]) {
      assert.ok(timer)
      clock = Math.max(clock, timer.due)
      timers.delete(timer)
      timer.operation()
    },
    holdAfter(kind) {
      let release
      holdAfter = { kind, wait: new Promise(resolve => { release = resolve }) }
      return release
    },
    async close() {
      await receiver.close()
      await work
      await owner.cleanup()
      owner.releaseJoinedFrames()
      assert.equal(budget.retainedBytes, 0)
      assert.equal(timers.size, 0)
    },
  }
}

test('authoritative mute finishes valid speech after the existing tail without fabricated silence', async () => {
  const fixture = muteFixture()
  try {
    fixture.push(15)
    await fixture.drained()
    await fixture.mute(true)
    const timer = [...fixture.timers][0]
    assert.equal(timer.due, 1_050)
    assert.equal(fixture.published.length, 0)
    const handled = fixture.processed('source_mute_deadline')
    fixture.fire(timer)
    await handled
    assert.equal(fixture.published.length, 1)
    assert.equal(fixture.published[0].bytes.length, 9_600)
    assert.equal(fixture.published[0].timing.endedAt, '1970-01-01T00:00:01.050Z')
    for (let offset = 0; offset < 9_600; offset += 2) assert.equal(fixture.published[0].bytes.readInt16LE(offset), 1_000)
  } finally { await fixture.close() }
})

test('unmute cancels queued mute completion and subminimum muted fragments remain rejected', async () => {
  for (const unmute of [false, true]) {
    const fixture = muteFixture()
    try {
      fixture.push(unmute ? 15 : 9)
      await fixture.drained()
      await fixture.mute(true)
      const timer = [...fixture.timers][0]
      if (unmute) { fixture.advance(500); await fixture.mute(false); assert.equal(fixture.timers.size, 0) }
      const handled = fixture.processed('source_mute_deadline')
      fixture.fire(timer)
      await handled
      assert.equal(fixture.published.length, 0)
    } finally { await fixture.close() }
  }
})

test('muted completion waits through a held WAV consumer and all earlier native frames', async () => {
  let entered, release
  const first = new Promise(resolve => { entered = resolve })
  const hold = new Promise(resolve => { release = resolve })
  const fixture = muteFixture(async count => { if (count === 1) { entered(); await hold } })
  try {
    fixture.push(10)
    fixture.push(38, 0)
    await first
    fixture.push(15)
    const muted = fixture.mute(true)
    fixture.advance(750)
    assert.equal(fixture.published.length, 1)
    assert.ok(fixture.budget.retainedBytes > 0)
    release()
    await muted
    await fixture.drained()
    const handled = fixture.processed('source_mute_deadline')
    fixture.fire()
    await handled
    assert.equal(fixture.published.length, 2)
    // The prior 20ms frame had10ms left after its750ms VAD tail; that real
    // silence remains the next utterance's pre-roll under the unchanged policy.
    assert.equal(fixture.published[1].bytes.length, 9_920)
    for (let offset = 0; offset < 9_920; offset += 2)
      assert.equal(fixture.published[1].bytes.readInt16LE(offset), offset < 320 ? 0 : 1_000)
  } finally { release(); await fixture.close() }
})

test('coalesced unmute/remute starts the remaining tail from the latest authoritative mute interval', async () => {
  const fixture = muteFixture()
  let release = () => {}
  try {
    fixture.push(15)
    await fixture.drained()
    release = fixture.holdAfter('source_mute_changed')
    await fixture.mute(true)
    const old = [...fixture.timers][0]
    fixture.advance(500)
    const unmuted = fixture.mute(false)
    fixture.advance(500)
    const remuted = fixture.mute(true)
    release()
    await Promise.all([unmuted, remuted])
    const current = [...fixture.timers][0]
    assert.equal(current.due, old.due + 1_000)
    assert.equal(fixture.published.length, 0)
    const processed = fixture.processed('source_mute_deadline')
    fixture.fire(current)
    await processed
    assert.equal(fixture.published.length, 1)
  } finally { release(); await fixture.close() }
})

test('media readiness follows current native transport state and preserves participant publish-only scope', () => {
  const room = { mediaConnected: true }
  assert.deepEqual(voiceMediaReadiness({ scope: 'room' }, null, room), {
    mediaReady: true, canListen: true, canSpeak: true, mediaState: 'duplexReady',
  })
  room.mediaConnected = false
  assert.deepEqual(voiceMediaReadiness({ scope: 'room' }, null, room), {
    mediaReady: false, canListen: false, canSpeak: false, mediaState: 'unavailable',
  })
  room.mediaConnected = true
  assert.deepEqual(voiceMediaReadiness({ scope: 'participant' }, null, room), {
    mediaReady: true, canListen: false, canSpeak: true, mediaState: 'publishReady',
  })
  assert.equal(voiceMediaReadiness({ scope: 'room' }, new Error('receive failed'), room).mediaReady, false)
})
