#!/usr/bin/env node
// Controlled native-input/SDK/VAD/WAV integration measurement. No voice room,
// provider, real media, credentials or native device is contacted. Import the
// actual implementation from --repo; do not copy implementation into fixtures.
import { createHash } from 'node:crypto'
import { EventEmitter } from 'node:events'
import { access, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { resolve, join } from 'node:path'
import { pathToFileURL } from 'node:url'
import { monitorEventLoopDelay, PerformanceObserver, performance } from 'node:perf_hooks'
import { availableParallelism, cpus, endianness, freemem, loadavg, release, totalmem } from 'node:os'

const args = Object.fromEntries(process.argv.slice(2).map(argument => {
  const separator = argument.indexOf('=')
  if (!argument.startsWith('--') || separator < 3) throw new Error('Use --name=value arguments.')
  return [argument.slice(2, separator), argument.slice(separator + 1)]
}))
if (args.help !== undefined) {
  console.log('Required: --repo=PATH --output=NEW.json. Options: --sources=1,4,16,64 --active=all,single --speech-ms=1000,60000 --repeats=3 --warmup=1 --pace-ms=20 --deadline-ms=30000 --seed=1729. pace0 is explicitly saturated diagnostic load, not a realtime arrival claim.')
  process.exit(0)
}
const allowed = new Set(['repo', 'output', 'sources', 'active', 'speech-ms', 'repeats', 'warmup', 'pace-ms', 'deadline-ms', 'seed'])
for (const key of Object.keys(args)) if (!allowed.has(key)) throw new Error(`Unknown argument ${key}.`)
if (!args.repo || !args.output) throw new Error('--repo and --output are required.')
const integer = (text, minimum, maximum) => {
  const value = Number(text)
  if (!Number.isSafeInteger(value) || value < minimum || value > maximum) throw new Error(`Invalid integer ${text}.`)
  return value
}
const config = {
  sourceCounts: (args.sources ?? '1,4,16,64').split(',').map(value => integer(value, 1, 64)),
  activeModes: (args.active ?? 'all,single').split(','),
  speechMilliseconds: (args['speech-ms'] ?? '1000,60000').split(',').map(value => integer(value, 200, 60_000)),
  repeats: integer(args.repeats ?? '3', 1, 100), warmup: integer(args.warmup ?? '1', 0, 100),
  paceMilliseconds: integer(args['pace-ms'] ?? '20', 0, 1_000),
  completionDeadlineMilliseconds: integer(args['deadline-ms'] ?? '30000', 1, 300_000),
  seed: integer(args.seed ?? '1729', 0, 65_535),
}
if (config.activeModes.some(value => !['all', 'single'].includes(value))) throw new Error('Active modes must be all or single.')
if (config.speechMilliseconds.some(value => value % 20 !== 0)) throw new Error('Speech lengths must be whole20ms PCM frames.')
const repository = resolve(args.repo), output = resolve(args.output)
try { await access(output); throw new Error('Output already exists; preserve earlier evidence.') }
catch (error) { if (error.code !== 'ENOENT') throw error }
const sourceRoot = join(repository, 'src/Harness.CloakAdapter')
const moduleNames = ['bridge.mjs', 'voice-engine.mjs', 'voice-context.mjs', 'voice-receiver.mjs']
const [bridge, engine, context, receiverModule] = await Promise.all(moduleNames.map(name => import(pathToFileURL(join(sourceRoot, name)).href)))
const sdkRoot = join(sourceRoot, 'node_modules/@cloak-software/bot-sdk')
const sdkManifest = JSON.parse(await readFile(join(sdkRoot, 'package.json'), 'utf8'))
const { VoiceMediaSession } = await import(pathToFileURL(join(sdkRoot, sdkManifest.exports['.'].import)).href)
const manifest = JSON.parse(await readFile(join(sourceRoot, 'package.json'), 'utf8'))
const identities = Object.fromEntries(await Promise.all(moduleNames.map(async name =>
  [name, createHash('sha256').update(await readFile(join(sourceRoot, name))).digest('hex')])) )
const hash = bytes => createHash('sha256').update(bytes).digest('hex')
const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))
const immediate = () => new Promise(resolve => setImmediate(resolve))
await mkdir(resolve(output, '..'), { recursive: true })
const temporary = await mkdtemp(join(resolve(output, '..'), 'voice-pipeline-owned-'))

async function trial(region, index, warmup) {
  const setupStarted = performance.now()
  const budget = new bridge.PcmBufferBudget(), epoch = {}
  let voiceRuntime
  const sessionId = '00000000-0000-4000-8000-000000000001'
  const nativeSources = new Map(), nativeTokens = new Map(), offeredSpeechAt = new Map()
  let allOpened
  const opened = new Promise(resolve => { allOpened = resolve })
  const nativeRoom = new EventEmitter()
  nativeRoom.remoteParticipants = new Map()
  nativeRoom.localParticipant = { identity: 'bot', info: { permission: { canPublish: true } }, publishTrack: async () => {} }
  nativeRoom.e2eeManager = { keyProvider: { setKey: async () => {} } }
  nativeRoom.connect = async () => {}
  nativeRoom.disconnect = async () => {}
  class Room { constructor() { return nativeRoom } }
  class AudioSource { async close() {} }
  class Source {
    constructor(track) { this.identity = track.identity; nativeSources.set(this.identity, this) }
    start(controller) { this.controller = controller; if (nativeSources.size === region.sources) allOpened() }
    cancel() {}
  }
  const owner = engine.createVoiceInputOwner(Source, budget, 64, { getEpoch: () => epoch,
    getIdentity: track => context.voiceTrackIdentity(nativeRoom, track),
    getSpeakerEpoch: identity => voiceRuntime.speakerEpoch(identity) })
  for (let speaker = 0; speaker < region.sources; speaker++) {
    const identity = speaker.toString(16).padStart(32, '0')
    const track = { kind: 1, identity }
    const participant = { identity, trackPublications: new Map() }
    const publication = { kind: 1, track, setSubscribed(value) {
      nativeRoom.emit(value ? 'trackSubscribed' : 'trackUnsubscribed', track, publication, participant)
    } }
    participant.trackPublications.set(`microphone-${speaker}`, publication)
    nativeRoom.remoteParticipants.set(identity, participant)
  }
  const connection = { serverId: 'server', channelId: 'room', joinedAt: new Date() }
  const roster = [...nativeRoom.remoteParticipants.keys()].map(userId => ({ userId,
    muted: false, deafened: false, serverMuted: false, serverDeafened: false, reconnecting: false }))
  const activeClient = { user: { id: 'bot' }, voiceConnection: () => connection, voiceRoster: () => roster,
    refreshVoiceRoster: async () => {}, can: () => true }
  voiceRuntime = bridge.createVoiceRuntime(activeClient, {
    setTimer: () => ({ unref() {} }), clearTimer: () => {}, interrupt: () => {},
    join: async () => {}, leave: async () => {}, repair: async () => {}, onError: error => { throw error },
  })
  voiceRuntime.configure({ type: 'voice_configuration', followUserId: null, collectRoomContext: true,
    targets: [{ scopeId: 'server', conversationId: 'room' }] })
  voiceRuntime.initialReady()
  await voiceRuntime.settled()
  const speakerAllowed = identity => voiceRuntime.speakerAllowed(connection, identity)
  const rtc = { Room, AudioSource, AudioStream: owner.AudioStream, EncryptionType: { GCM: 1 },
    TrackKind: { KIND_AUDIO: 1 }, TrackSource: { SOURCE_MICROPHONE: 1 }, TrackPublishOptions: class {},
    LocalAudioTrack: { createAudioTrack: () => ({}) } }
  const session = await VoiceMediaSession.attach({ engine: rtc, url: 'isolated-fixture', token: 'isolated-fixture',
    botId: 'bot', serverId: 'server', voiceKey: { scope: 'room', key: new Uint8Array(32) },
    keys: { voiceFrameKeyFor: () => new Uint8Array(32) }, connectionReporter: () => {},
    sampleRate: 48_000, channels: 1, receiveSampleRate: 16_000, receiveChannels: 1 })
  const receiver = receiverModule.createVoiceFrameReceiver(session, {
    releaseFrame: data => owner.releaseFrame(data), claimFrame: data => owner.claimFrame(data),
    readFromSource: (source, read) => owner.readFromSource(source, read),
    retireSourceHandoffs: source => owner.retireSourceHandoffs(source),
    inputFailure: owner.failure,
  })
  const publicIdentities = [...nativeRoom.remoteParticipants.keys()]
  await bridge.refreshAllowedVoiceSubscriptions(session, speakerAllowed, publicIdentities)
  const frames = receiver
  const files = [], publications = [], failures = [], nativeToRetirementMilliseconds = [], arrivalLatenessMilliseconds = []
  const gc = []
  const gcObserver = new PerformanceObserver(list => {
    for (const entry of list.getEntries()) gc.push({ startTime: entry.startTime, duration: entry.duration, kind: entry.detail?.kind })
  })
  gcObserver.observe({ entryTypes: ['gc'] })
  const loop = monitorEventLoopDelay({ resolution: 10 })
  loop.enable()
  const inputOwner = { frameMetadata: data => owner.frameMetadata(data),
    sourceHasFrames: source => owner.sourceHasFrames(source),
    observeSourceDrain: (source, callback) => owner.observeSourceDrain(source, callback),
    releaseFrame(data) {
      if (!data) return
      const metadata = owner.frameMetadata(data)
      nativeToRetirementMilliseconds.push(performance.timeOrigin + performance.now() - metadata.receivedAt)
      owner.releaseFrame(data)
    } }
  let retiredCount = 0, startedAt = 0, stoppedAt = 0
  // The immutable correctness reference owns failure in its generic wrapper;
  // selected candidates may own it directly in the same receiver queue.
  const inputs = receiver.ownsInputFailure ? frames : engine.observeVoiceInputFailure(frames, owner.failure)
  const work = bridge.consumeVoiceFrames(inputs, speakerAllowed,
    async (identity, pcm, timing) => {
      const path = join(temporary, `region-${index}-${warmup ? 'warm' : 'measured'}-${files.length}.wav`)
      files.push({ path, identity })
      await bridge.prepareVoiceUtteranceSpool(path, pcm, budget,
        () => speakerAllowed(identity) ? { sessionId, speakerEpoch: voiceRuntime.speakerEpoch(identity) } : null, () => {
          const now = performance.now()
          const wire = bridge.serializeOutboundLine(bridge.voiceUtteranceEnvelope({
            eventKey: `voice:${files.length}`, messageId: `voice:${files.length}`, scopeId: 'server', conversationId: 'room',
            userId: identity, sessionId, audioPath: path, mediaType: 'audio/wav', occurredAt: timing.endedAt, ...timing,
          }))
          publications.push({ identity, atMilliseconds: now - startedAt,
            lastSpeechToPublicationMilliseconds: now - offeredSpeechAt.get(identity), pcmBytes: pcm.length,
            wireBytes: Buffer.byteLength(wire), timing })
        })
    }, { inputOwner, bufferBudget: budget, streamVersion: () => epoch,
      speakerEpoch: identity => voiceRuntime.speakerEpoch(identity), speakerVersion: () => voiceRuntime.speakerVersion,
      isSpeakerMuted: identity => voiceRuntime.speakerMuted(identity), muteObservedAt: source => receiver.muteObservedAt(source),
      enqueueControl: event => receiver.control(event) }).catch(error => { failures.push(error.message) })
  await opened
  if (global.gc) global.gc()
  await immediate()
  const before = process.memoryUsage(), cpuBefore = process.cpuUsage()
  const heapSamples = []
  const speechFrames = region.speechMilliseconds / 20, silenceFrames = 38
  const active = region.active === 'all' ? region.sources : 1
  const activeIdentities = publicIdentities.slice(0, active)
  startedAt = performance.now()
  let offered = 0, admitted = 0, rejected = 0
  let timeout = false
  let entry, memoryBeforeShutdown
  try {
    for (let tick = 0; tick < speechFrames + silenceFrames; tick++) {
      const due = startedAt + tick * config.paceMilliseconds
      if (config.paceMilliseconds) {
        const remaining = due - performance.now()
        if (remaining > 0) await pause(remaining)
      }
      arrivalLatenessMilliseconds.push(performance.now() - due)
      for (let speaker = 0; speaker < active; speaker++) {
        const identity = activeIdentities[speaker]
        const frame = { data: new Int16Array(320).fill(tick < speechFrames ? 1_000 + (speaker + config.seed) % 1_000 : 0),
          sampleRate: 16_000, channels: 1, samplesPerChannel: 320 }
        offered++
        if (tick < speechFrames) offeredSpeechAt.set(identity, performance.now())
        nativeSources.get(identity).controller.enqueue(frame)
        try { const metadata = owner.frameMetadata(frame.data); nativeTokens.set(identity, metadata.sourceId); admitted++ }
        catch { rejected++ }
      }
      if (tick % 50 === 0) heapSamples.push({ atMilliseconds: performance.now() - startedAt, ...process.memoryUsage() })
      if (!config.paceMilliseconds) await immediate()
    }
    for (const source of nativeSources.values()) source.controller.close()
    const drains = Promise.all([...nativeTokens.values()].map(token =>
      new Promise(resolve => { let stop; stop = owner.observeSourceDrain(token, () => { stop(); resolve() }) })))
    let deadlineTimer
    try {
      await Promise.race([drains, new Promise((_, reject) => {
        deadlineTimer = setTimeout(() => reject(new Error('Diagnostic completion deadline elapsed.')), config.completionDeadlineMilliseconds)
      })])
    } catch (error) { timeout = true; failures.push(error.message) }
    finally { clearTimeout(deadlineTimer) }
    memoryBeforeShutdown = process.memoryUsage()
  } catch (error) { failures.push(error.stack ?? error.message) }
  finally {
    await receiver.close().catch(error => failures.push(error.message))
    await session.detach().catch(error => failures.push(error.message))
    await owner.cleanup().catch(error => failures.push(error.message))
    await work
    voiceRuntime.stop()
    stoppedAt = performance.now()
    owner.releaseJoinedFrames()
    retiredCount = nativeToRetirementMilliseconds.length
    const cpu = process.cpuUsage(cpuBefore)
    await immediate()
    const afterSettlement = process.memoryUsage()
    if (global.gc) global.gc()
    await immediate()
    const after = process.memoryUsage()
    loop.disable()
    gcObserver.disconnect()
    const outputChecks = []
    for (const file of files) {
      try {
        const wave = await readFile(file.path)
        const speaker = activeIdentities.indexOf(file.identity)
        const expectedBytes = speechFrames * 640 + (region.speechMilliseconds === 60_000 ? 0 : 24_000)
        const expected = Buffer.alloc(expectedBytes)
        for (let offset = 0; offset < speechFrames * 640; offset += 2) expected.writeInt16LE(1_000 + (speaker + config.seed) % 1_000, offset)
        const valid = wave.length === expectedBytes + 44 && wave.toString('ascii', 0, 4) === 'RIFF'
          && wave.readUInt16LE(20) === 1 && wave.readUInt16LE(22) === 1 && wave.readUInt32LE(24) === 16_000
          && wave.readUInt32LE(40) === expectedBytes && hash(wave.subarray(44)) === hash(expected)
        outputChecks.push({ identity: file.identity, bytes: wave.length, sha256: hash(wave), expectedPcmSha256: hash(expected), valid })
      } catch (error) { failures.push(error.message) }
    }
    if (publications.length !== active) failures.push(`Expected${active} utterances, received${publications.length}.`)
    if (outputChecks.some(result => !result.valid)) failures.push('PCM/WAV contract mismatch.')
    entry = { region, index, warmup,
      failurePipeline: receiver.ownsInputFailure ? 'owned receiver' : 'named correctness-reference wrapper',
      frameEncoding: bridge.preparePcmFrameEncoding
        ? bridge.preparePcmFrameEncoding(endianness()).copiedBuffers === 0 ? 'borrowed LE view' : 'SDK endian-fixed BE copy'
        : 'named correctness-reference SDK endian-fixed copy',
      setupMilliseconds: startedAt - setupStarted,
      durationMilliseconds: stoppedAt - startedAt, offered, admitted, rejected, retiredCount, timeout,
      expectedOffered: (speechFrames + silenceFrames) * active,
      publications, nativeToRetirementMilliseconds, arrivalLatenessMilliseconds,
      cpuMicroseconds: cpu, memoryBefore: before, memoryBeforeShutdown,
      memoryAfterSettlementBeforeGc: afterSettlement, memoryAfterGc: after, heapSamples,
      pcmPeakReservedBytes: budget.peakBytes, pcmFinalReservedBytes: budget.retainedBytes,
      gc: gc.filter(entry => entry.startTime >= startedAt && entry.startTime <= stoppedAt),
      eventLoopDelayNanoseconds: { resolutionMilliseconds: 10, min: loop.min, max: loop.max, mean: loop.mean, p50: loop.percentile(50), p99: loop.percentile(99) },
      outputChecks, failures }
  }
  return entry
}

const result = { schema: 1, createdAt: new Date().toISOString(), repository, node: process.version,
  platform: process.platform, architecture: process.arch, byteOrder: endianness(), versions: process.versions,
  execArgv: process.execArgv, benchmarkSha256: hash(await readFile(new URL(import.meta.url))),
  host: { kernel: release(), cpu: cpus()[0]?.model, availableParallelism: availableParallelism(),
    totalMemoryBytes: totalmem(), freeMemoryBytes: freemem(), loadAverage: loadavg() },
  dependencies: manifest.dependencies, sourceSha256: identities, config, gcExposed: typeof global.gc === 'function',
  arrivalModel: config.paceMilliseconds ? 'open-loop absolute timer deadlines; all offered/admitted/rejected recorded' : 'saturated diagnostic batches; yielding once per20ms-equivalent batch; no realtime-arrival claim',
  measurementScope: 'controlled pinnedSDK/native-source fixture through actual owner, runtime speaker membership/identity policy, merger, VAD, complete WAV file and wire envelope; fake poll timer/no gateway; excludes context/store, STT, model, TTS, native device/SFU/network and receiver audibility',
  fixedRegionOrder: 'sources ascending as requested; active mode order as requested; speech length order as requested; warmups then measured repeats per region',
  trials: [] }
try {
  let index = 0
  for (const sources of config.sourceCounts) for (const active of config.activeModes) for (const speechMilliseconds of config.speechMilliseconds) {
    const region = { sources, active, speechMilliseconds }
    for (let repeat = 0; repeat < config.warmup + config.repeats; repeat++) {
      const entry = await trial(region, index++, repeat < config.warmup)
      result.trials.push(entry)
      console.log(JSON.stringify({ index: entry.index, region, warmup: entry.warmup, publications: entry.publications.length,
        offered: entry.offered, admitted: entry.admitted, rejected: entry.rejected, failures: entry.failures }))
    }
  }
} catch (error) { result.error = error.stack; process.exitCode = 1 }
finally {
  await writeFile(output, JSON.stringify(result), { flag: 'wx', mode: 0o600 })
  await rm(temporary, { recursive: true, force: false })
}
if (result.trials.some(entry => entry.failures.length || entry.rejected || entry.pcmFinalReservedBytes)) process.exitCode = 1
