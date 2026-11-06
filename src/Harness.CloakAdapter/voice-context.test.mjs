import test from 'node:test'
import { mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import assert from 'node:assert/strict'
import { createVoiceContextPublisher, voiceTrackIdentity } from './voice-context.mjs'
import { createVoiceInputOwner } from './voice-engine.mjs'
import { consumeVoiceFrames, createVoiceRuntime, PcmBufferBudget,
  prepareVoiceUtteranceSpool, validateVoiceConfigurationCommand, voiceUtteranceEnvelope } from './bridge.mjs'

const target = { scopeId: 'server', conversationId: 'room' }
const configuration = { type: 'voice_configuration', followUserId: null,
  collectRoomContext: true, targets: [target] }
const frame = (value = 1_000) => ({ data: new Int16Array(320).fill(value),
  sampleRate: 16_000, channels: 1, samplesPerChannel: 320 })

function runtimeFixture({ followUserId = null } = {}) {
  let connection = { serverId: 'server', channelId: 'room', joinedAt: new Date(0) }
  let roster = [{ userId: 'bot' }, { userId: 'allowed' }, { userId: 'other' }]
  let permitted = true
  let accessible = true
  let refreshes = 0
  const timers = new Set()
  const activeClient = {
    user: { id: 'bot' }, voiceConnection: () => connection, voiceRoster: () => roster,
    can: () => permitted, refreshVoiceRoster: async () => { refreshes++ },
  }
  const runtime = createVoiceRuntime(activeClient, {
    repair: async () => {}, interrupt: () => {},
    contextAccess: () => accessible,
    setTimer: (operation, delay) => {
      const timer = { operation, delay, unref() {} }; timers.add(timer); return timer
    },
    clearTimer: timer => timers.delete(timer),
    onError: error => { throw error },
  })
  runtime.configure({ ...configuration, followUserId })
  return { runtime, activeClient, timers, get connection() { return connection },
    get refreshes() { return refreshes }, setConnection(value) { connection = value },
    setRoster(value) { roster = value; runtime.refreshContextRoster() },
    setPermitted(value) { permitted = value; runtime.refreshContextRoster() },
    setAccessible(value) { accessible = value; runtime.refreshContextRoster() } }
}

test('room context admits roster speakers independently of trigger allowlist and excludes self', async () => {
  const fixture = runtimeFixture()
  const { runtime } = fixture
  assert.equal(runtime.speakerAllowed(fixture.connection, 'other'), false)
  runtime.initialReady()
  await runtime.settled()
  assert.equal(runtime.speakerAllowed(fixture.connection, 'allowed'), true)
  assert.equal(runtime.speakerAllowed(fixture.connection, 'OTHER'), true)
  assert.equal(runtime.speakerAllowed(fixture.connection, 'bot'), false)
  assert.equal(runtime.speakerAllowed(fixture.connection, 'absent'), false)
  assert.equal(runtime.speakerAllowed({ ...fixture.connection }, 'allowed'), false)
  const allowedEpoch = runtime.speakerEpoch('allowed')
  const departedEpoch = runtime.speakerEpoch('other')
  fixture.setRoster([{ userId: 'allowed' }])
  assert.equal(runtime.speakerAllowed(fixture.connection, 'other'), false)
  fixture.setRoster([{ userId: 'allowed' }, { userId: 'other' }])
  assert.equal(runtime.speakerEpoch('allowed'), allowedEpoch)
  assert.notEqual(runtime.speakerEpoch('other'), departedEpoch)
  fixture.setPermitted(false)
  assert.equal(runtime.speakerAllowed(fixture.connection, 'allowed'), false)
  fixture.setPermitted(true)
  assert.equal(runtime.speakerAllowed(fixture.connection, 'allowed'), true)
  fixture.setAccessible(false)
  assert.equal(runtime.speakerAllowed(fixture.connection, 'allowed'), false)
  fixture.setAccessible(true)
  runtime.disconnected()
  assert.equal(runtime.speakerAllowed(fixture.connection, 'allowed'), false)
  runtime.stop()
})

test('manual context room refreshes a roster without a follow user and stops after unbinding', async () => {
  const fixture = runtimeFixture()
  fixture.runtime.initialReady()
  await fixture.runtime.settled()
  assert.equal(fixture.refreshes, 1)
  assert.deepEqual([...fixture.timers].map(timer => timer.delay), [10_000])
  assert.equal(fixture.runtime.configure(configuration), false)
  fixture.runtime.configure({ ...configuration, targets: [] })
  await fixture.runtime.settled()
  assert.equal(fixture.runtime.speakerAllowed(fixture.connection, 'allowed'), false)
  assert.equal(fixture.timers.size, 0)
  assert.equal(fixture.refreshes, 1)
  fixture.runtime.stop()
})

test('room collection validates opt-in and disabled collection admits no speakers', async () => {
  assert.throws(() => validateVoiceConfigurationCommand({ ...configuration,
    collectRoomContext: 'true' }), /Invalid Cloak voice configuration/)
  const fixture = runtimeFixture()
  fixture.runtime.configure({ ...configuration, collectRoomContext: false })
  fixture.runtime.initialReady()
  await fixture.runtime.settled()
  assert.equal(fixture.runtime.speakerAllowed(fixture.connection, 'allowed'), false)
  assert.equal(fixture.runtime.speakerAllowed(fixture.connection, 'other'), false)
  assert.equal(fixture.refreshes, 0)
  fixture.runtime.stop()
})

test('context snapshots precede usage, deduplicate unchanged state, and rotate epochs after a gap', () => {
  const events = []
  let connection = { token: 'private', serverId: 'server', channelId: 'room' }
  let permitted = true
  let participants = [{ nativeUserId: 'allowed' }]
  const publisher = createVoiceContextPublisher({ getConnection: () => connection,
    allowed: () => permitted,
    readSession: () => ({ status: 'connected', scopeId: connection.serverId,
      conversationId: connection.channelId, participants }),
    emitEvent: envelope => events.push(envelope) })
  assert.equal(publisher.currentId(), null)
  const first = publisher.publish()
  assert.match(first, /^[0-9a-f-]{36}$/)
  assert.equal(events[0].sessionId, publisher.currentId())
  assert.equal(JSON.stringify(events).includes('private'), false)
  assert.equal(publisher.publish(), first)
  assert.equal(events.length, 1)
  participants = [...participants, { nativeUserId: 'other' }]
  assert.equal(publisher.publish(), first)
  assert.equal(events.length, 2)
  publisher.invalidate()
  publisher.invalidate()
  assert.equal(events.length, 3)
  assert.deepEqual(events[2], { type: 'voice_context', sessionId: null,
    session: { status: 'disconnected' } })
  const recovered = publisher.publish()
  assert.notEqual(recovered, first)
  connection = { ...connection, channelId: 'different' }
  assert.equal(publisher.currentId(), null)
  assert.notEqual(publisher.publish(), recovered)
  permitted = false
  assert.equal(publisher.currentId(), null)
  assert.equal(publisher.publish(), null)
})

test('voice timing follows received segment boundaries rather than later transcription', async () => {
  let clock = Date.parse('2026-10-24T12:00:00Z')
  const captured = []
  const budget = new PcmBufferBudget()
  async function* frames() {
    for (let index = 0; index < 10; index++) { yield { identity: 'speaker', frame: frame() }; clock += 20 }
    for (let index = 0; index < 38; index++) { yield { identity: 'speaker', frame: frame(0) }; clock += 20 }
  }
  await consumeVoiceFrames(frames(), () => true, async (identity, pcm, timing) => {
    captured.push({ identity, bytes: pcm.length, timing })
    clock += 1_000
  }, { bufferBudget: budget, now: () => clock })
  assert.equal(captured.length, 1)
  assert.equal(captured[0].timing.startedAt, '2026-10-24T12:00:00.000Z')
  assert.equal(captured[0].timing.endedAt, '2026-10-24T12:00:00.940Z')
  assert.equal(captured[0].timing.timingSource, 'receiver')
  assert.equal(budget.retainedBytes, 0)
})

test('departure and rejoin without an intervening frame cannot splice prior speaker audio', async () => {
  let present = true
  let invalidate
  const captured = []
  async function* frames() {
    for (let index = 0; index < 9; index++) yield { identity: 'speaker', frame: frame() }
    present = false
    invalidate()
    present = true
    for (let index = 0; index < 9; index++) yield { identity: 'speaker', frame: frame() }
  }
  await consumeVoiceFrames(frames(), () => present,
    async (_, pcm) => captured.push(pcm), {
      registerInvalidation: callback => { invalidate = callback },
    })
  assert.equal(captured.length, 0, 'separate 180ms fragments must not become accepted 360ms speech')
  assert.equal(invalidate, null)
})

test('receiver epoch changes discard unfinished speech and bound departed participant churn', async () => {
  let epoch = {}
  let allowed = new Set()
  let revision = {}
  let invalidation
  const budget = new PcmBufferBudget()
  const captured = []
  async function* frames() {
    for (let user = 0; user < 100; user++) {
      const identity = `user-${user}`
      allowed = new Set([identity])
      revision = {}
      invalidation()
      for (let part = 0; part < 9; part++) yield { identity, frame: frame() }
    }
    epoch = {}
    for (let part = 0; part < 9; part++) yield { identity: 'user-99', frame: frame() }
  }
  await consumeVoiceFrames(frames(), identity => allowed.has(identity),
    async (_, pcm) => captured.push(pcm), {
      bufferBudget: budget, streamVersion: () => epoch, speakerVersion: () => revision,
      registerInvalidation: callback => { invalidation = callback },
    })
  assert.equal(captured.length, 0)
  assert.equal(budget.retainedBytes, 0)
})

test('utterance metadata rejects malformed epochs, timing, and reversed segment intervals', () => {
  const utterance = { eventKey: 'voice:one', messageId: 'voice:one', scopeId: 'server',
    conversationId: 'room', userId: 'speaker', audioPath: '/private/one.wav', mediaType: 'audio/wav',
    sessionId: '0c0dca30-2506-4014-bb98-cf06d5355f2b',
    startedAt: '2026-10-24T12:00:00.000Z', endedAt: '2026-10-24T12:00:01.000Z',
    occurredAt: '2026-10-24T12:00:01.000Z', timingSource: 'receiver' }
  assert.equal(voiceUtteranceEnvelope(utterance).sessionId, utterance.sessionId)
  for (const invalid of [{ sessionId: 'other' }, { startedAt: 'not a date' },
    { endedAt: '2026-10-23T12:00:00Z' }, { timingSource: 'source' }])
    assert.throws(() => voiceUtteranceEnvelope({ ...utterance, ...invalid }), /Invalid Cloak voice utterance/)
})

test('clock failure and an epoch change at EOF retire PCM without publishing old speech', async () => {
  for (const scenario of ['clock', 'epoch']) {
    let epoch = {}
    let tick = 1_000
    const budget = new PcmBufferBudget()
    let published = 0
    async function* frames() {
      for (let part = 0; part < 10; part++) yield { identity: 'speaker', frame: frame() }
      if (scenario === 'epoch') epoch = {}
      else tick = 0
    }
    const work = consumeVoiceFrames(frames(), () => true, async () => { published++ }, {
      bufferBudget: budget, streamVersion: () => epoch, now: () => tick,
    })
    if (scenario === 'clock') await assert.rejects(work, /receiver clock moved backwards/)
    else await work
    assert.equal(published, 0)
    assert.equal(budget.retainedBytes, 0)
  }
})

test('native admission epochs reject queued pre-reconnect frames before VAD', async () => {
  let controller
  let epoch = {}
  let clock = 1_000
  class Source {
    start(value) { controller = value }
    async cancel() {}
  }
  const budget = new PcmBufferBudget()
  const owner = createVoiceInputOwner(Source, budget, 64, { getEpoch: () => epoch, now: () => clock++ })
  const stream = new owner.AudioStream({}, { sampleRate: 16_000, numChannels: 1 })
  for (let part = 0; part < 9; part++) controller.enqueue(frame())
  epoch = {}
  for (let part = 0; part < 9; part++) controller.enqueue(frame())
  controller.close()
  async function* frames() {
    const reader = stream.getReader()
    try {
      while (true) {
        const next = await reader.read()
        if (next.done) return
        yield { identity: 'speaker', frame: next.value }
      }
    } finally { reader.releaseLock() }
  }
  let published = 0
  await consumeVoiceFrames(frames(), () => true, async () => { published++ }, {
    inputOwner: owner, bufferBudget: budget, streamVersion: () => epoch,
  })
  assert.equal(published, 0, 'old queued audio cannot combine with new 180ms fragment')
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})

test('receiver timing uses native admission time even when input consumption is delayed', async () => {
  let controller
  const epoch = {}
  let clock = 1_000
  class Source {
    start(value) { controller = value }
    async cancel() {}
  }
  const budget = new PcmBufferBudget()
  const owner = createVoiceInputOwner(Source, budget, 64, { getEpoch: () => epoch, now: () => clock++ })
  const stream = new owner.AudioStream({}, { sampleRate: 16_000, numChannels: 1 })
  for (let part = 0; part < 10; part++) controller.enqueue(frame())
  for (let part = 0; part < 38; part++) controller.enqueue(frame(0))
  controller.close()
  async function* frames() {
    const reader = stream.getReader()
    try {
      while (true) {
        const next = await reader.read()
        if (next.done) return
        yield { identity: 'speaker', frame: next.value }
      }
    } finally { reader.releaseLock() }
  }
  const captured = []
  await consumeVoiceFrames(frames(), () => true, async (_, __, timing) => captured.push(timing), {
    inputOwner: owner, bufferBudget: budget, streamVersion: () => epoch, now: () => 999_999,
  })
  assert.equal(captured.length, 1)
  assert.equal(captured[0].startedAt, '1970-01-01T00:00:01.000Z')
  assert.equal(captured[0].endedAt, '1970-01-01T00:00:01.047Z')
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})

test('native queued speaker epochs fence a departing participant without dropping another speaker', async () => {
  const controllers = new Map()
  const roomEpoch = {}
  const speakerEpochs = new Map([['speaker-a', {}], ['speaker-b', {}]])
  class Source {
    constructor(track) { this.identity = track.identity }
    start(value) { controllers.set(this.identity, value) }
    async cancel() {}
  }
  const budget = new PcmBufferBudget()
  const owner = createVoiceInputOwner(Source, budget, 64, {
    getEpoch: () => roomEpoch, getIdentity: track => track.identity,
    getSpeakerEpoch: identity => speakerEpochs.get(identity),
  })
  const streams = new Map(['speaker-a', 'speaker-b'].map(identity => [identity,
    new owner.AudioStream({ identity }, { sampleRate: 16_000, numChannels: 1 })]))
  for (let part = 0; part < 9; part++) controllers.get('speaker-a').enqueue(frame())
  for (let part = 0; part < 10; part++) controllers.get('speaker-b').enqueue(frame())
  speakerEpochs.set('speaker-a', {})
  for (let part = 0; part < 9; part++) controllers.get('speaker-a').enqueue(frame())
  for (let part = 0; part < 10; part++) controllers.get('speaker-b').enqueue(frame())
  for (const controller of controllers.values()) controller.close()
  async function* frames() {
    for (const [identity, stream] of streams) {
      const reader = stream.getReader()
      try {
        while (true) {
          const next = await reader.read()
          if (next.done) break
          yield { identity, frame: next.value }
        }
      } finally { reader.releaseLock() }
    }
  }
  const published = []
  await consumeVoiceFrames(frames(), () => true,
    async (identity, pcm) => published.push({ identity, bytes: pcm.length }), {
      inputOwner: owner, bufferBudget: budget, streamVersion: () => roomEpoch,
      speakerEpoch: identity => speakerEpochs.get(identity),
    })
  assert.deepEqual(published, [{ identity: 'speaker-b', bytes: 12_800 }])
  await owner.cleanup()
  owner.releaseJoinedFrames()
  assert.equal(budget.retainedBytes, 0)
})

test('native track identity resolves through the pinned public catalog and rejects ambiguity', () => {
  const track = {}
  const room = { remoteParticipants: new Map([['speaker', { identity: 'speaker',
    trackPublications: new Map([['microphone', { track }]]) }]]) }
  assert.equal(voiceTrackIdentity(room, track), 'speaker')
  assert.throws(() => voiceTrackIdentity(room, {}), /no current participant/)
  room.remoteParticipants.set('other', { identity: 'other',
    trackPublications: new Map([['other-microphone', { track }]]) })
  assert.throws(() => voiceTrackIdentity(room, track), /ambiguous participant/)
})

test('suspended WAV preparation retires departed membership even after the same user rejoins', async () => {
  for (const change of ['speaker', 'room', 'other-speaker']) {
    const budget = new PcmBufferBudget()
    let sessionId = 'session-one'
    const speakerEpochs = new Map([['speaker', {}], ['other', {}]])
    let releaseWrite
    let writeStarted
    const started = new Promise(resolve => { writeStarted = resolve })
    const written = new Promise(resolve => { releaseWrite = resolve })
    const removed = []
    const published = []
    const work = prepareVoiceUtteranceSpool('/private/utterance.wav', Buffer.alloc(6_400), budget,
      () => ({ sessionId, speakerEpoch: speakerEpochs.get('speaker') }),
      value => { published.push(value) }, {
        write: async (path, wave, options) => {
          assert.equal(path, '/private/utterance.wav')
          assert.equal(wave.subarray(0, 4).toString(), 'RIFF')
          assert.deepEqual(options, { flag: 'wx', mode: 0o600 })
          writeStarted()
          await written
        },
        remove: async path => { removed.push(path) },
      })
    await started
    if (change === 'speaker') speakerEpochs.set('speaker', {})
    else if (change === 'room') sessionId = 'session-two'
    else speakerEpochs.set('other', {})
    releaseWrite()
    const result = await work
    assert.equal(result, change === 'other-speaker' ? sessionId : null)
    assert.deepEqual(removed, change === 'other-speaker' ? [] : ['/private/utterance.wav'])
    assert.deepEqual(published, change === 'other-speaker' ? [sessionId] : [])
    assert.equal(budget.retainedBytes, 0)
  }
})

test('WAV preparation preserves write and stale-file cleanup failures without ingress emission', async () => {
  for (const failure of ['write', 'remove']) {
    const budget = new PcmBufferBudget()
    let speakerEpoch = {}
    let published = false
    const work = prepareVoiceUtteranceSpool('/private/utterance.wav', Buffer.alloc(6_400), budget,
      () => ({ sessionId: 'session', speakerEpoch }), () => { published = true }, {
        write: async () => {
          if (failure === 'write') throw new Error('write failed')
          speakerEpoch = {}
        },
        remove: async () => { throw new Error('remove failed') },
      })
    // A failed write now also removes its partial file; when that removal fails too, both are
    // reported and the write failure stays first.
    await assert.rejects(work, (error) => failure === 'write'
      ? error instanceof AggregateError && error.errors[0].message === 'write failed'
        && error.errors[1].message === 'remove failed'
      : error.message === 'remove failed')
    assert.equal(published, false)
    assert.equal(budget.retainedBytes, 0)
  }
})

test('a failed WAV write removes the partial file it left, and never one it did not create', async () => {
  const root = await mkdtemp(join(tmpdir(), 'harness-voice-spool-'))
  try {
    const fence = () => ({ sessionId: 'session', speakerEpoch: {} })
    const path = join(root, 'utterance.wav')
    let published = false
    // The write lands part of the file, then fails (as ENOSPC would).
    await assert.rejects(prepareVoiceUtteranceSpool(path, Buffer.alloc(6_400), new PcmBufferBudget(), fence,
      () => { published = true }, { write: async (target, bytes, options) => {
        await writeFile(target, bytes.subarray(0, 100), options)
        throw Object.assign(new Error('no space left on device'), { code: 'ENOSPC' })
      } }), /no space left/)
    assert.equal(published, false)
    await assert.rejects(stat(path), { code: 'ENOENT' })
    // A write that created nothing (ENOENT on removal) reports only its own failure.
    await assert.rejects(prepareVoiceUtteranceSpool(path, Buffer.alloc(6_400), new PcmBufferBudget(), fence,
      () => { published = true }, { write: async () => { throw Object.assign(new Error('EIO'), { code: 'EIO' }) } }),
    (error) => error.code === 'EIO')
    // EEXIST: the existing file is someone else's and stays.
    await writeFile(path, 'existing')
    await assert.rejects(prepareVoiceUtteranceSpool(path, Buffer.alloc(6_400), new PcmBufferBudget(), fence,
      () => { published = true }), { code: 'EEXIST' })
    assert.equal(await readFile(path, 'utf8'), 'existing')
    assert.equal(published, false)
  } finally { await rm(root, { recursive: true, force: true }) }
})

test('with onDropped, an unwritable utterance is dropped and receiving goes on', async () => {
  const root = await mkdtemp(join(tmpdir(), 'harness-voice-spool-'))
  try {
    const speakerEpoch = {}
    const fence = () => ({ sessionId: 'session', speakerEpoch })
    const path = join(root, 'utterance.wav')
    const budget = new PcmBufferBudget()
    const dropped = []
    let published = false
    // A full disk: the partial file is removed, the utterance is reported and dropped, nothing throws.
    assert.equal(await prepareVoiceUtteranceSpool(path, Buffer.alloc(6_400), budget, fence,
      () => { published = true }, { onDropped: (reason) => dropped.push(reason.code), write: async (target, bytes, options) => {
        await writeFile(target, bytes.subarray(0, 100), options)
        throw Object.assign(new Error('no space left on device'), { code: 'ENOSPC' })
      } }), null)
    assert.deepEqual(dropped, ['ENOSPC'])
    assert.equal(published, false)
    assert.equal(budget.retainedBytes, 0)
    await assert.rejects(stat(path), { code: 'ENOENT' })
    // The next utterance is written and published as usual.
    assert.equal(await prepareVoiceUtteranceSpool(path, Buffer.alloc(6_400), budget, fence,
      () => { published = true }, { onDropped: (reason) => dropped.push(reason.code) }), 'session')
    assert.equal(published, true)
    // Ownership left unknown still fails the stream: a cleanup that failed, or a file not ours.
    await assert.rejects(prepareVoiceUtteranceSpool(join(root, 'other.wav'), Buffer.alloc(6_400), budget, fence,
      () => {}, { onDropped: () => dropped.push('unexpected'),
        write: async () => { throw Object.assign(new Error('EIO'), { code: 'EIO' }) },
        remove: async () => { throw Object.assign(new Error('EACCES'), { code: 'EACCES' }) } }), AggregateError)
    await assert.rejects(prepareVoiceUtteranceSpool(path, Buffer.alloc(6_400), budget, fence,
      () => {}, { onDropped: () => dropped.push('unexpected') }), { code: 'EEXIST' })
    assert.deepEqual(dropped, ['ENOSPC'])
  } finally { await rm(root, { recursive: true, force: true }) }
})

test('an unreadable roster or access decision never breaks a lifecycle transition', async () => {
  let roster = [{ userId: 'allowed' }]
  let accessThrows = false
  const failures = []
  let changes = 0
  const timers = new Set()
  const connection = { serverId: 'server', channelId: 'room', joinedAt: new Date(0) }
  const runtime = createVoiceRuntime({
    user: { id: 'bot' }, voiceConnection: () => connection, voiceRoster: () => roster,
    can: () => true, refreshVoiceRoster: async () => {},
  }, {
    repair: async () => {}, interrupt: () => {},
    contextAccess: () => { if (accessThrows) throw new Error('access read failed'); return true },
    onContextFailure: reason => failures.push(reason.message),
    onContextChanged: () => { changes++ },
    setTimer: (operation, delay) => { const timer = { operation, delay }; timers.add(timer); return timer },
    clearTimer: timer => timers.delete(timer),
    onError: error => { throw error },
  })
  runtime.configure({ ...configuration, followUserId: null })
  assert.equal(runtime.initialReady(), true)
  await runtime.settled()
  assert.equal(runtime.speakerAllowed(connection, 'allowed'), true)
  // An invalid roster (the SDK validates it today) and a throwing access check are contained:
  // each transition completes, nobody is admitted to context, and the failure is reported once.
  roster = { not: 'an array' }
  assert.doesNotThrow(() => runtime.refreshContextRoster())
  assert.equal(runtime.speakerAllowed(connection, 'allowed'), false)
  assert.equal(runtime.disconnected(), true)
  assert.equal(runtime.reconnected(), true)
  await runtime.settled()
  roster = [{ userId: 'allowed' }]
  accessThrows = true
  assert.doesNotThrow(() => runtime.refreshContextRoster())
  assert.equal(runtime.speakerAllowed(connection, 'allowed'), false)
  // The direct refresh, the reconnect and its first poll each read the bad roster.
  assert.deepEqual(failures, [...Array(3).fill('Cloak returned an invalid voice context roster.'),
    'access read failed'])
  // A readable roster again restores the speakers.
  accessThrows = false
  runtime.refreshContextRoster()
  assert.equal(runtime.speakerAllowed(connection, 'allowed'), true)
  assert.ok(changes >= 5)
  runtime.stop()
})
