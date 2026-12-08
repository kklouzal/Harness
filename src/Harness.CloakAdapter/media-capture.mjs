import { constants } from 'node:fs'
import { lstat, mkdir, open, unlink } from 'node:fs/promises'
import { createHash } from 'node:crypto'
import { spawn } from 'node:child_process'
import { resolve } from 'node:path'
import { performance } from 'node:perf_hooks'
import { resolvePinnedRtc } from './voice-engine.mjs'

export const MEDIA_CAPTURE_LIMITS = Object.freeze({
  maximumBytes: 25 * 1024 * 1024, maximumDurationSeconds: 30,
  defaultDurationSeconds: 5, framesPerSecond: 30, noFrameTimeoutMs: 5_000,
})
const VIDEO_LIMITS = Object.freeze({ side: 4096, pixels: 8_000_000 })
const IMAGE_LIMITS = Object.freeze({ side: 8192, pixels: 16_777_216 })
const SAMPLE_RATE = 48_000
const AUDIO_CHANNELS = 2
const AUDIO_FRAME_BYTES = AUDIO_CHANNELS * 2
// The qualified Chromium playback path decodes MP4 FLAC, while MP4 ALAC
// exposes no playable audio there. Keep the source PCM lossless in both files.
const AUDIO_CODEC = 'flac'
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/
const SOURCE_NAMES = new Map([[1, 'camera'], [2, 'microphone'], [3, 'screen_share'], [4, 'screen_share_audio']])
const text = value => typeof value === 'string' && value.length > 0 && value.length <= 256 && !/[\u0000-\u001f\u007f]/.test(value)
const identity = value => value.replaceAll('-', '').toLowerCase()
// The bridge cancels with Errors or with short reason strings (invalidateMediaCaptures); keep either.
const reason = value => value instanceof Error ? value
  : new Error(text(value) ? value : 'Cloak media capture was canceled.')
const abort = signal => { if (signal?.aborted) throw reason(signal.reason) }
const unconfirmedCleanup = cause => Object.assign(
  new Error('Cloak media cleanup is unconfirmed; bridge settlement is required.', { cause }),
  { mediaCleanupUnconfirmed: true })

function dimensions(width, height, limits) {
  if (!Number.isSafeInteger(width) || !Number.isSafeInteger(height) || width < 1 || height < 1
      || width > limits.side || height > limits.side || width * height > limits.pixels)
    throw new Error(`Cloak media source exceeds ${limits.side} pixels per side or ${limits.pixels} pixels.`)
}

function request(value, capture) {
  const allowed = capture
    ? ['type', 'operationId', 'scopeId', 'conversationId', 'userId', 'publicationId', 'mode', 'durationSeconds', 'audioPublicationId']
    : ['type', 'operationId', 'scopeId', 'conversationId']
  if (!value || typeof value !== 'object' || Array.isArray(value)
      || Object.keys(value).some(key => !allowed.includes(key)) || !UUID.test(value.operationId)
      || !text(value.scopeId) || !text(value.conversationId)) throw new Error('Invalid Cloak media request.')
  if (!capture) return value
  if (!text(value.userId) || !text(value.publicationId) || !['image', 'video', 'audio'].includes(value.mode)
      || value.mode === 'image' && (value.durationSeconds != null || value.audioPublicationId != null)
      || value.audioPublicationId != null && (value.mode !== 'video' || !text(value.audioPublicationId)))
    throw new Error('Invalid Cloak media capture target or mode.')
  const durationSeconds = value.durationSeconds ?? MEDIA_CAPTURE_LIMITS.defaultDurationSeconds
  if (value.mode !== 'image' && (!Number.isSafeInteger(durationSeconds) || durationSeconds < 1
      || durationSeconds > MEDIA_CAPTURE_LIMITS.maximumDurationSeconds))
    throw new Error('Cloak media clips require a duration from 1 to 30 seconds.')
  return { ...value, durationSeconds }
}

function sessionFor(getSession, command) {
  const session = getSession()
  if (!session || session.scope !== 'room' || session.canListen !== true
      || session.scopeId !== command.scopeId || session.conversationId !== command.conversationId
      || session.generation == null || !(session.room?.remoteParticipants instanceof Map)
      || typeof session.room.on !== 'function' || typeof session.room.off !== 'function'
      || typeof session.room.hold !== 'function')
    throw new Error('Cloak media requires the current bound room with listening permission.')
  return { ...session }
}

function findPublication(session, userId, publicationId, kind) {
  for (const participant of session.room.remoteParticipants.values()) {
    if (!text(participant.identity) || identity(participant.identity) !== identity(userId)) continue
    const publication = [...participant.trackPublications.values()].find(item => item.sid === publicationId)
    if (!publication || publication.kind !== (kind === 'video' ? 2 : 1))
      throw new Error('The requested Cloak media publication is no longer available.')
    if (publication.muted !== false) throw new Error('The requested Cloak media publication is muted or unavailable.')
    return { participant, publication }
  }
  throw new Error('The requested Cloak participant is no longer in the bound room.')
}

// The bridge supplies only its current authorized room. It must cancelAll before
// changing bindings/rooms, await settled before native teardown, and give each
// attachment a new generation. Success transfers the exact files to the caller;
// cleanup never unlinks transferred results. A cleanup failure poisons admission.
export function createMediaCaptureRuntime({ mediaRoot, getSession, readers, spawnChild = spawn }) {
  if (typeof mediaRoot !== 'string' || !mediaRoot || typeof getSession !== 'function'
      || typeof readers?.openVideo !== 'function' || typeof readers?.openAudio !== 'function')
    throw new Error('Invalid Cloak media capture runtime.')
  const root = resolve(mediaRoot), active = new Map(), held = new Set()
  let closed = false, cleanupFailure = null
  const current = (command, original, targets = [], verifyTrack = true) => {
    const now = sessionFor(getSession, command)
    if (now.room !== original.room || now.generation !== original.generation)
      throw new Error('The bound Cloak media session changed during capture.')
    for (const target of targets) {
      const found = findPublication(now, target.participant.identity, target.publication.sid,
        target.publication.kind === 2 ? 'video' : 'audio')
      if (found.publication !== target.publication || verifyTrack && target.track && found.publication.track !== target.track)
        throw new Error('The selected Cloak media track changed during capture.')
    }
    return now
  }
  const api = {
    streams(value) {
      const command = request(value, false), session = sessionFor(getSession, command), streams = []
      for (const participant of session.room.remoteParticipants.values()) {
        if (!text(participant.identity)) continue
        for (const publication of participant.trackPublications.values()) {
          if (!text(publication.sid) || ![1, 2].includes(publication.kind)
              || typeof publication.muted !== 'boolean' || typeof publication.subscribed !== 'boolean') continue
          if (streams.length >= 256) throw new Error('Cloak media discovery exceeded its 256-publication limit.')
          streams.push({ userId: participant.identity, publicationId: publication.sid,
            kind: publication.kind === 2 ? 'video' : 'audio', source: SOURCE_NAMES.get(publication.source) ?? 'unknown',
            muted: publication.muted, subscribed: publication.subscribed })
        }
      }
      current(command, session)
      return { streams }
    },
    capture(value, { signal } = {}) {
      const command = request(value, true)
      if (cleanupFailure) return Promise.reject(cleanupFailure)
      if (closed || active.size !== 0)
        return Promise.reject(new Error('Cloak media capture admission is closed or busy.'))
      abort(signal)
      const controller = new AbortController()
      const relay = () => controller.abort(reason(signal.reason))
      signal?.addEventListener('abort', relay, { once: true })
      const operation = { controller, task: null }
      active.set(command.operationId, operation)
      operation.task = run(command, controller).finally(() => {
        signal?.removeEventListener('abort', relay)
        active.delete(command.operationId)
      })
      return operation.task
    },
    async cancel(operationId, cause = new Error('Cloak media capture was canceled.')) {
      const operation = active.get(operationId)
      if (!operation) return
      operation.controller.abort(reason(cause))
      await Promise.allSettled([operation.task])
      if (cleanupFailure) throw cleanupFailure
    },
    cancelAll(cause = new Error('The Cloak media binding or session changed.')) {
      for (const operation of active.values()) operation.controller.abort(reason(cause))
    },
    async settled() {
      await Promise.allSettled([...active.values()].map(operation => operation.task))
      if (cleanupFailure) throw cleanupFailure
    },
    async cleanup() {
      closed = true
      api.cancelAll(new Error('Cloak media runtime is stopping.'))
      await api.settled()
      if (held.size) throw unconfirmedCleanup(new Error('Cloak media cleanup remains owned.'))
    },
  }
  return api

  async function run(command, controller) {
    const signal = controller.signal, files = [], native = [], listeners = [], holds = []
    const startedAt = new Date().toISOString()
    let result = null, failure = null, session = null, targets = []
    // Includes frame wait and encoder finalization, rather than only media time.
    const deadline = setTimeout(() => controller.abort(new Error('Cloak media capture exceeded its operation deadline.')),
      (command.mode === 'image' ? 0 : command.durationSeconds * 1000) + 15_000)
    try {
      session = sessionFor(getSession, command)
      const target = findPublication(session, command.userId, command.publicationId, command.mode === 'audio' ? 'audio' : 'video')
      targets = [target]
      if (command.audioPublicationId != null)
        targets.push(findPublication(session, command.userId, command.audioPublicationId, 'audio'))
      const assertCurrent = () => { abort(signal); current(command, session, targets) }
      const fail = () => controller.abort(new Error('The selected Cloak media participant, track, or room changed.'))
      const watch = (name, listener) => { session.room.on(name, listener); listeners.push(() => session.room.off(name, listener)) }
      watch('disconnected', fail); watch('reconnecting', fail)
      watch('participantDisconnected', participant => {
        if (targets.some(item => item.participant === participant)) fail()
      })
      watch('trackUnpublished', publication => { if (targets.some(item => item.publication === publication)) fail() })
      watch('trackUnsubscribed', (track, publication) => {
        if (targets.some(item => item.track && item.track === track && item.publication === publication)) fail()
      })
      watch('trackMuted', publication => { if (targets.some(item => item.publication === publication)) fail() })
      for (const item of targets) {
        assertCurrent()
        // The room subscribes a stream or camera publication only while it is held (speech always is); a held
        // stream's audio never reaches the speech tap. Listening first cannot miss the subscription.
        const ready = waitForSubscription(session.room, item, signal)
        try {
          holds.push(session.room.hold(item.publication))
          if (!item.publication.subscribed || !item.publication.track) await ready.promise
        }
        finally { ready.dispose() }
        item.track = item.publication.track
        if (!item.track) throw new Error('Cloak media subscription returned no track.')
      }
      assertCurrent()
      await mkdir(root, { mode: 0o700 }).catch(error => { if (error.code !== 'EEXIST') throw error })
      const rootStat = await lstat(root)
      if (!rootStat.isDirectory() || rootStat.isSymbolicLink() || (rootStat.mode & 0o077) !== 0
          || rootStat.uid !== process.getuid()) throw new Error('Cloak media capture root is not private and owned.')
      const primary = await createFile(root, command.operationId, command.mode === 'image' ? 'png' : command.mode === 'video' ? 'mp4' : 'wav')
      files.push(primary)
      let initialVideo = null, initialAudio = null, captureWindow = null
      const video = command.mode === 'audio' ? null : readers.openVideo(target.track, {
        limits: command.mode === 'image' ? IMAGE_LIMITS : VIDEO_LIMITS, assertCurrent,
      })
      if (video) native.push(video)
      let audio = null, audioFile = null
      if (command.mode === 'audio' || targets.length === 2) {
        audioFile = command.mode === 'audio' ? primary : await createFile(root, command.operationId, 'wav')
        if (audioFile !== primary) files.push(audioFile)
        audio = readers.openAudio(targets.at(-1).track, { assertCurrent,
          // Video can take up to five seconds to produce its first frame.
          // Only audio-only capture needs PCM to establish its initial window.
          // Once established, both paths stop admission at the same deadline.
          admitFrame: receivedAt => captureWindow === null ? command.mode === 'audio'
            : receivedAt >= captureWindow.start && receivedAt < captureWindow.end,
        })
        native.push(audio)
      }
      // A clip has one receiver-clock window. Video establishes its start;
      // audio-only clips start at their first new PCM callback. Audio contains
      // only actual in-window samples; no silence is manufactured to fill it.
      if (command.mode !== 'image') {
        if (video) initialVideo = await nextFrame(video, signal)
        else initialAudio = await nextFrame(audio, signal)
        const start = (initialVideo ?? initialAudio).receivedAt
        if (!Number.isFinite(start)) throw new Error('Cloak media frame has no receiver timestamp.')
        captureWindow = { start, end: start + command.durationSeconds * 1000,
          startedAt: new Date().toISOString(), durationSeconds: command.durationSeconds }
      }
      const jobs = []
      if (video) jobs.push(recordVideo(video, primary, command, signal, assertCurrent, spawnChild, captureWindow, initialVideo))
      if (audio) jobs.push(recordAudio(audio, audioFile, captureWindow, targets.at(-1).publication.sid, signal, assertCurrent, initialAudio))
      // A failed companion stops every writer immediately. Always join siblings.
      const completed = await Promise.allSettled(jobs.map(job => job.catch(error => {
        controller.abort(reason(error)); throw error
      })))
      const errors = completed.filter(item => item.status === 'rejected').map(item => item.reason)
      if (errors.length) throw new AggregateError(errors, 'Cloak media capture failed.')
      assertCurrent()
      const metadata = Object.assign({}, ...completed.map(item => item.value))
      if (video && audio) {
        // Both consumers and the initial encoder have reached terminal
        // completion before the in-place lossless mux consumes their files.
        for (const reader of native) await reader.close()
        await muxAudio(primary, audioFile, metadata.audio.firstAudioOffsetSeconds,
          signal, assertCurrent, spawnChild)
        metadata.video.audioMuxed = true
        metadata.video.audioCodec = AUDIO_CODEC
      }
      result = { startedAt, completedAt: new Date().toISOString(), userId: target.participant.identity,
        publicationId: target.publication.sid, mode: command.mode,
        ...(command.mode === 'image' ? {} : { requestedDurationSeconds: command.durationSeconds }),
        ...(captureWindow ? { captureWindow: { clock: 'receiver_monotonic', startedAt: captureWindow.startedAt,
          durationSeconds: captureWindow.durationSeconds, alignment: 'best_effort_receiver_clock' } } : {}),
        ...metadata, files: [] }
    } catch (error) {
      failure = error
      if (error?.mediaCleanupUnconfirmed === true) cleanupFailure = error
    }
    finally {
      clearTimeout(deadline)
      const cleanupErrors = []
      for (const remove of listeners.reverse()) { try { remove() } catch (error) { cleanupErrors.push(error) } }
      for (const reader of native.reverse()) {
        try { await reader.close() } catch (error) { cleanupErrors.push(error); held.add(reader) }
      }
      // After the readers: a released publication stops delivering frames.
      for (const release of holds.reverse()) { try { release() } catch (error) { cleanupErrors.push(error) } }
      if (cleanupErrors.length) {
        cleanupFailure = unconfirmedCleanup(new AggregateError(cleanupErrors, 'Cloak media resource cleanup failed.'))
        failure = failure ? new AggregateError([failure, cleanupFailure], 'Cloak capture and cleanup failed.') : cleanupFailure
      }
      if (!failure) {
        try {
          current(command, session, targets, false)
          abort(signal)
          for (const file of files) result.files.push(await file.receipt())
        } catch (error) { failure = error }
      }
      for (const file of files) {
        try { await file.close() } catch (error) {
          held.add(file); cleanupFailure = unconfirmedCleanup(error); failure = failure ? new AggregateError([failure, error]) : error
        }
      }
      if (!failure) {
        try { current(command, session, targets, false); abort(signal) }
        catch (error) { failure = error }
      }
      // Native/child completion precedes unlink. Cleanup uncertainty retains the
      // exact files; a timeout or a stop request alone is not completion.
      if (failure && !cleanupFailure) for (const file of files) {
        try { await file.remove() } catch (error) {
          held.add(file); cleanupFailure = unconfirmedCleanup(error); failure = new AggregateError([failure, error], 'Cloak failed capture cleanup remains owned.')
        }
      }
    }
    // The transport must not treat a failed cleanup as a joined native result.
    // Preserve the original failure chain while making uncertainty explicit at
    // the command boundary, including failures wrapped in sibling aggregates.
    if (failure) throw cleanupFailure ? unconfirmedCleanup(failure) : failure
    return result
  }
}

function waitForSubscription(room, target, signal) {
  let timer, rejectWait
  const listener = (track, publication, participant) => {
    if (publication === target.publication && participant === target.participant) resolveWait(track)
  }
  let resolveWait
  const canceled = () => rejectWait(reason(signal.reason))
  const promise = new Promise((resolveValue, reject) => {
    resolveWait = resolveValue; rejectWait = reject
    room.on('trackSubscribed', listener)
    signal.addEventListener('abort', canceled, { once: true })
    timer = setTimeout(() => reject(new Error('Cloak media subscription produced no track within five seconds.')), 5_000)
  })
  return { promise, dispose() {
    clearTimeout(timer); room.off('trackSubscribed', listener); signal.removeEventListener('abort', canceled)
  } }
}

async function createFile(root, operationId, extension) {
  const path = resolve(root, `${operationId}.${extension}`)
  const handle = await open(path, constants.O_CREAT | constants.O_EXCL | constants.O_RDWR | constants.O_NOFOLLOW, 0o600)
  let initial
  try { initial = await handle.stat({ bigint: true }) }
  catch (error) {
    // The new descriptor is owned, but without its identity we cannot safely
    // authenticate a pathname for unlink. Close it and retain the exact path
    // for supervised settlement rather than losing partially acquired state.
    try { await handle.close() }
    catch (cleanup) { throw unconfirmedCleanup(new AggregateError([error, cleanup], 'Cloak capture file acquisition and close failed.')) }
    throw unconfirmedCleanup(error)
  }
  let length = 0
  const same = async () => {
    const stat = await lstat(path, { bigint: true })
    if (!stat.isFile() || stat.isSymbolicLink() || stat.dev !== initial.dev || stat.ino !== initial.ino
        || stat.nlink !== 1n || stat.uid !== initial.uid || (stat.mode & 0o077n) !== 0n)
      throw new Error('Cloak capture file ownership changed.')
    return stat
  }
  return {
    path,
    async write(bytes, position = null) {
      if (!(bytes instanceof Uint8Array) || bytes.byteLength > MEDIA_CAPTURE_LIMITS.maximumBytes - (position ?? length))
        throw new Error('Cloak captured media exceeds its 25 MiB file limit.')
      let offset = 0
      while (offset < bytes.byteLength) {
        const { bytesWritten } = await handle.write(bytes, offset, bytes.byteLength - offset, (position ?? length) + offset)
        if (bytesWritten <= 0) throw new Error('Cloak media file write made no progress.')
        offset += bytesWritten
      }
      length = Math.max(length, (position ?? length) + bytes.byteLength)
    },
    get byteLength() { return length },
    // All owned reads/writes are positional, so the inherited WAV descriptor
    // remains at offset zero for the muxer. It outlives the joined child.
    get fd() { return handle.fd },
    async snapshot() {
      const stat = await same()
      if (stat.size !== BigInt(length) || length < 1 || length > MEDIA_CAPTURE_LIMITS.maximumBytes)
        throw new Error('Cloak captured video changed before lossless audio muxing.')
      const bytes = Buffer.alloc(length)
      for (let offset = 0; offset < bytes.length;) {
        const read = await handle.read(bytes, offset, bytes.length - offset, offset)
        if (!read.bytesRead) throw new Error('Cloak captured video was truncated before muxing.')
        offset += read.bytesRead
      }
      await same()
      return bytes
    },
    async truncate() { await same(); await handle.truncate(0); length = 0 },
    async receipt() {
      const stat = await same()
      if (stat.size !== BigInt(length) || length < 1) throw new Error('Cloak capture file is empty or changed.')
      const hash = createHash('sha256'), buffer = Buffer.alloc(64 * 1024)
      for (let offset = 0; offset < length;) {
        const { bytesRead } = await handle.read(buffer, 0, Math.min(buffer.length, length - offset), offset)
        if (!bytesRead) throw new Error('Cloak capture file was truncated.')
        hash.update(buffer.subarray(0, bytesRead)); offset += bytesRead
      }
      await same()
      return { path, mediaType: extension === 'png' ? 'image/png' : extension === 'mp4' ? 'video/mp4' : 'audio/wav',
        byteLength: length, sha256: hash.digest('hex') }
    },
    close() { return handle.close() },
    async remove() { await same(); await unlink(path) },
  }
}

async function delay(ms, signal) {
  abort(signal)
  if (ms <= 0) return
  await new Promise((resolveValue, reject) => {
    const timer = setTimeout(() => { signal.removeEventListener('abort', canceled); resolveValue() }, ms)
    const canceled = () => { clearTimeout(timer); signal.removeEventListener('abort', canceled); reject(reason(signal.reason)) }
    signal.addEventListener('abort', canceled, { once: true })
  })
}

// timeoutMs null: the caller's signal alone bounds the wait.
async function nextFrame(reader, signal, timeoutMs = MEDIA_CAPTURE_LIMITS.noFrameTimeoutMs) {
  abort(signal)
  let timer
  const controller = new AbortController()
  const canceled = () => controller.abort(reason(signal.reason))
  signal.addEventListener('abort', canceled, { once: true })
  if (timeoutMs !== null)
    timer = setTimeout(() => controller.abort(new Error('Cloak media produced no frame within five seconds.')), timeoutMs)
  try {
    const item = await reader.next(controller.signal)
    if (!item) throw new Error('The selected Cloak media track ended before capture completed.')
    return item
  } finally { clearTimeout(timer); signal.removeEventListener('abort', canceled) }
}

async function recordVideo(reader, file, command, signal, assertCurrent, spawnChild, captureWindow, initialFrame) {
  let frame = initialFrame ?? await nextFrame(reader, signal)
  const start = captureWindow?.start ?? performance.now(), firstFrameAt = captureWindow?.startedAt ?? new Date().toISOString()
  // An image needs exactly this new frame, never a second queued native copy.
  if (command.mode === 'image') await reader.close()
  const first = { width: frame.width, height: frame.height, rotation: frame.rotation }
  const timestamps = []
  const fps = MEDIA_CAPTURE_LIMITS.framesPerSecond
  const count = command.mode === 'image' ? 1 : Math.ceil(command.durationSeconds * fps)
  const encoder = createEncoder(file, frame, command.mode, signal, spawnChild)
  let failure = null, sampledSourceFrames = 0, lastFrame = null, samplingElapsedMilliseconds = 0
  try {
    for (let index = 0; index < count; index++) {
      await delay(start + index * 1000 / fps - performance.now(), signal)
      assertCurrent()
      samplingElapsedMilliseconds = performance.now() - start
      if (command.mode === 'video' && samplingElapsedMilliseconds >= command.durationSeconds * 1000)
        throw new Error('Cloak video sampling could not finish within the requested capture interval; no extended or sped-up clip was returned.')
      const received = command.mode === 'image' ? null : reader.take()
      if (received) frame = received
      dimensions(frame.width, frame.height, command.mode === 'image' ? IMAGE_LIMITS : VIDEO_LIMITS)
      if (frame.width !== first.width || frame.height !== first.height || frame.rotation !== first.rotation)
        throw new Error('Cloak video dimensions or rotation changed during capture; retry the new stream.')
      if (performance.now() - frame.receivedAt > MEDIA_CAPTURE_LIMITS.noFrameTimeoutMs)
        throw new Error('The selected Cloak video stream stopped producing frames.')
      if (frame !== lastFrame) { sampledSourceFrames++; lastFrame = frame }
      timestamps.push(frame.timestampUs.toString())
      await encoder.write(frame.data)
    }
    await reader.close()
    await encoder.finish()
  } catch (error) { failure = error }
  finally {
    try { await encoder.close() } catch (error) { failure = failure ? new AggregateError([failure, error]) : error }
  }
  if (failure) throw failure
  return { width: first.rotation % 2 ? first.height : first.width,
    height: first.rotation % 2 ? first.width : first.height,
    video: { outputFrames: count, sampledSourceFrames, sourceTimestampsUs: timestamps, audioMuxed: false, audioCodec: null,
      firstFrameAt, samplingElapsedMilliseconds,
      ...(command.mode === 'image' ? { capture: 'next_received_frame' }
        : { framesPerSecond: fps, durationSeconds: count / fps,
          sampling: 'One admitted source frame per output sample at 30 fps; the previous in-call frame is repeated when necessary. Not every source frame is retained.' }) } }
}

async function frameBeforeEnd(reader, signal, end) {
  abort(signal)
  const remaining = end - performance.now()
  if (remaining <= 0) return null
  const expired = new Error('The Cloak receiver capture window ended.')
  const controller = new AbortController()
  const canceled = () => controller.abort(reason(signal.reason))
  signal.addEventListener('abort', canceled, { once: true })
  const timer = setTimeout(() => controller.abort(expired), remaining)
  // Inside an established window only its end bounds the wait: a silent gap longer than the
  // first-frame timeout keeps the PCM received so far (no silence is synthesized), and a window
  // with no samples at all still fails below.
  try { return await nextFrame(reader, controller.signal, null) }
  catch (error) { if (error === expired && !signal.aborted) return null; throw error }
  finally { clearTimeout(timer); signal.removeEventListener('abort', canceled) }
}

async function recordAudio(reader, file, window, publicationId, signal, assertCurrent, initialFrame) {
  const header = Buffer.alloc(44)
  await file.write(header)
  let samples = 0, firstAudioOffsetSeconds = null, lastAudioOffsetSeconds = null
  let frame = initialFrame
  while (true) {
    if (!frame) frame = performance.now() < window.end
      ? await frameBeforeEnd(reader, signal, window.end) : reader.take()
    // The writer may have been delayed across the deadline. Drain PCM already
    // admitted during the window, but never wait for new post-window media.
    if (!frame && performance.now() >= window.end) frame = reader.take()
    if (!frame) break
    assertCurrent()
    if (!Number.isFinite(frame.receivedAt)) throw new Error('Cloak audio frame has no receiver timestamp.')
    if (frame.receivedAt < window.start) { frame = null; continue }
    if (frame.receivedAt >= window.end) break
    firstAudioOffsetSeconds ??= (frame.receivedAt - window.start) / 1000
    lastAudioOffsetSeconds = (frame.receivedAt - window.start) / 1000
    const maximumSamples = Math.floor((window.durationSeconds - firstAudioOffsetSeconds) * SAMPLE_RATE)
    const count = Math.min(frame.samplesPerChannel, maximumSamples - samples)
    if (count < 1) break
    await file.write(frame.data.subarray(0, count * AUDIO_FRAME_BYTES))
    samples += count
    if (samples >= maximumSamples) break
    frame = null
  }
  await reader.close()
  if (samples < 1) throw new Error('No actual audio samples arrived within the requested receiver capture window.')
  header.write('RIFF'); header.writeUInt32LE(file.byteLength - 8, 4); header.write('WAVEfmt ', 8)
  header.writeUInt32LE(16, 16); header.writeUInt16LE(1, 20); header.writeUInt16LE(AUDIO_CHANNELS, 22)
  header.writeUInt32LE(SAMPLE_RATE, 24); header.writeUInt32LE(SAMPLE_RATE * AUDIO_FRAME_BYTES, 28)
  header.writeUInt16LE(AUDIO_FRAME_BYTES, 32); header.writeUInt16LE(16, 34); header.write('data', 36)
  header.writeUInt32LE(samples * AUDIO_FRAME_BYTES, 40)
  await file.write(header, 0)
  return { audio: { publicationId, sampleRate: SAMPLE_RATE, channels: AUDIO_CHANNELS, bitsPerSample: 16,
    samples, capturedSamples: samples, durationSeconds: samples / SAMPLE_RATE,
    firstAudioOffsetSeconds, lastAudioOffsetSeconds,
    synchronization: 'Best-effort receiver-clock alignment; source synchronization is not guaranteed. Only received PCM is retained; no silence, transcription or missing samples are synthesized.',
    continuity: 'The pinned audio API exposes no source timestamps or packet gaps. Received samples remain contiguous in the WAV, anchored to their first receiver callback.' } }
}

async function muxAudio(videoFile, audioFile, offsetSeconds, signal, assertCurrent, spawnChild) {
  assertCurrent()
  const videoBytes = await videoFile.snapshot()
  abort(signal)
  await videoFile.truncate()
  const args = ['-hide_banner', '-loglevel', 'error', '-nostdin', '-threads', '1', '-protocol_whitelist', 'pipe',
    '-f', 'mp4', '-i', 'pipe:0', '-itsoffset', offsetSeconds.toFixed(9), '-f', 'wav', '-i', 'pipe:3',
    // FFmpeg 6.1 requires its documented experimental-mux opt-in for the
    // lossless FLAC sample entry in MP4; no lossy codec fallback is used.
    '-map', '0:v:0', '-map', '1:a:0', '-c:v', 'copy', '-c:a', AUDIO_CODEC, '-strict', 'experimental', '-threads', '1',
    // empty_moov would discard the initial audio edit-list offset. Delay the
    // movie header and express it at PCM sample precision instead of the
    // muxer's default millisecond movie timescale.
    '-movie_timescale', String(SAMPLE_RATE), '-movflags', 'frag_keyframe+delay_moov', '-f', 'mp4', 'pipe:1']
  const muxer = spawnEncoder(videoFile, args, signal, spawnChild, audioFile.fd)
  let failure = null
  try { await muxer.write(videoBytes); await muxer.finish(); assertCurrent() }
  catch (error) { failure = error }
  finally {
    try { await muxer.close() } catch (error) { failure = failure ? new AggregateError([failure, error]) : error }
  }
  if (failure) throw failure
}

function createEncoder(file, frame, mode, signal, spawnChild) {
  const filters = [null, 'transpose=clock', 'hflip,vflip', 'transpose=cclock']
  const args = ['-hide_banner', '-loglevel', 'error', '-nostdin', '-threads', '1', '-f', 'rawvideo',
    '-pixel_format', 'rgba', '-video_size', `${frame.width}x${frame.height}`,
    '-framerate', String(MEDIA_CAPTURE_LIMITS.framesPerSecond), '-i', 'pipe:0', '-an']
  if (filters[frame.rotation]) args.push('-vf', filters[frame.rotation])
  args.push('-threads', '1')
  if (mode === 'image') args.push('-frames:v', '1', '-c:v', 'png', '-f', 'image2pipe')
  // No B-frame reordering: the captured video's presentation origin stays at
  // zero before its receiver-relative audio edit-list offset is applied.
  else args.push('-c:v', 'libx264', '-bf', '0', '-pix_fmt', 'yuv444p', '-movflags', 'frag_keyframe+empty_moov', '-f', 'mp4')
  args.push('pipe:1')
  return spawnEncoder(file, args, signal, spawnChild)
}

function spawnEncoder(file, args, signal, spawnChild, audioInputFd) {
  const child = spawnChild('ffmpeg', args, { stdio: ['pipe', 'pipe', 'pipe', ...(audioInputFd == null ? [] : [audioInputFd])], detached: false })
  let childError = null, stderr = '', ioFailure = null, finished = false
  const joined = new Promise(resolveValue => {
    child.once('error', error => { childError = error })
    child.once('close', (code, exitSignal) => resolveValue({ code, exitSignal }))
  })
  const stop = () => { try { child.kill('SIGKILL') } catch (error) { ioFailure ??= error } }
  signal.addEventListener('abort', stop, { once: true })
  child.stdin.on('error', error => { ioFailure ??= error })
  const output = (async () => {
    try { for await (const chunk of child.stdout) { abort(signal); await file.write(chunk) } }
    catch (error) { ioFailure ??= error; stop(); throw error }
  })()
  const errors = (async () => {
    try { for await (const chunk of child.stderr) {
      if (Buffer.byteLength(stderr) + chunk.length > 16 * 1024) {
        ioFailure ??= new Error('Cloak media encoder diagnostics exceeded their safety limit.'); stop()
      } else stderr += chunk.toString('utf8')
    } } catch (error) { ioFailure ??= error; stop(); throw error }
  })()
  // Attach handlers immediately; output may fail while the producer writes stdin.
  void output.catch(() => {}); void errors.catch(() => {})
  return {
    write(bytes) {
      abort(signal)
      if (ioFailure) return Promise.reject(ioFailure)
      return new Promise((resolveValue, reject) => child.stdin.write(bytes, error => error ? reject(error) : resolveValue()))
    },
    async finish() {
      child.stdin.end()
      const result = await joined
      const streams = await Promise.allSettled([output, errors])
      abort(signal)
      if (childError || ioFailure || streams.some(item => item.status === 'rejected') || result.code !== 0)
        throw new Error(`Cloak media encoding failed${stderr ? `: ${stderr.slice(0, 4096)}` : '.'}`, { cause: childError ?? ioFailure })
      finished = true
    },
    async close() {
      if (!finished) stop()
      await joined
      await Promise.allSettled([output, errors])
      signal.removeEventListener('abort', stop)
    },
  }
}

// The pinned public VideoStream pushes into an unbounded JS ReadableStream and
// exposes no source injection. This minimal FFI boundary requests bounded native
// queues, validates dimensions before copying, and admits one JS video frame.
// Conversion/decoding remain owned by LiveKit; no vendor files are changed.
// These bounds cover the native source and our JS queue, not LiveKit's unbounded
// Node thread-safe callback queue or the whole process's retained memory.
export async function loadNativeMediaReaders() {
  const rtcUrl = await resolvePinnedRtc('media capture')
  const [ffi, module] = await Promise.all([import('@livekit/rtc-ffi-bindings'), import(new URL('./ffi_client.cjs', rtcUrl).href)])
  return createNativeMediaReaders({ ffi, client: module.FfiClient.instance })
}

export function createNativeMediaReaders({ ffi, client, cleanupTimeoutMs = 5_000 }) {
  if (typeof client?.request !== 'function' || typeof client?.copyBuffer !== 'function'
      || typeof client?.on !== 'function' || typeof client?.off !== 'function'
      || typeof ffi?.FfiHandle !== 'function' || !Number.isSafeInteger(cleanupTimeoutMs)
      || cleanupTimeoutMs < 1 || cleanupTimeoutMs > 5_000) throw new Error('Unsupported Cloak native media boundary.')
  const openReader = (kind, track, { limits = VIDEO_LIMITS, assertCurrent, admitFrame = () => true }) => {
    if (typeof assertCurrent !== 'function' || typeof admitFrame !== 'function'
        || typeof track?.ffi_handle?.handle !== 'bigint' || track.ffi_handle.handle <= 0n)
      throw new Error('Cloak native media capture requires a live owned track.')
    assertCurrent()
    const video = kind === 'video'
    const response = client.request({ message: video
      ? { case: 'newVideoStream', value: new ffi.NewVideoStreamRequest({ trackHandle: track.ffi_handle.handle,
        type: ffi.VideoStreamType.VIDEO_STREAM_NATIVE, format: ffi.VideoBufferType.RGBA, normalizeStride: true, queueSizeFrames: 1 }) }
      : { case: 'newAudioStream', value: new ffi.NewAudioStreamRequest({ trackHandle: track.ffi_handle.handle,
        type: ffi.AudioStreamType.AUDIO_STREAM_NATIVE, sampleRate: SAMPLE_RATE, numChannels: AUDIO_CHANNELS, frameSizeMs: 20, queueSizeFrames: 10 }) } })
    let id, handle
    try {
      id = response?.stream?.handle?.id
      if (typeof id !== 'bigint' || id <= 0n) throw new Error('Cloak native media returned no owned stream handle.')
      handle = new ffi.FfiHandle(id)
    } catch (error) { throw unconfirmedCleanup(error) }
    const queue = []
    let waiter = null, closing = false, failure = null, cleanupError = null
    let closePromise = null, resolveClose, rejectClose, cleanupTimer = null, handleDropped = false, eos = false
    const wake = () => { const callback = waiter; waiter = null; callback?.() }
    const uncertain = error => {
      cleanupError ??= unconfirmedCleanup(error)
      rejectClose?.(cleanupError)
    }
    const close = (receivedEos = false) => {
      if (!closePromise) {
        closePromise = new Promise((resolveValue, reject) => { resolveClose = resolveValue; rejectClose = reject })
        // A frame callback may initiate cleanup before the runtime awaits it.
        void closePromise.catch(() => {})
      }
      closing = true; queue.length = 0; wake()
      eos ||= receivedEos
      if (!handleDropped) {
        handleDropped = true // A failed native dispose must never be retried as proof of release.
        try { handle.dispose() } catch (error) { uncertain(error) }
      }
      if (eos) {
        // The pinned producer emits EOS after its last frame; the pinned Node
        // callback FIFO delivers earlier owned buffers first. This is terminal
        // FFI production/delivery, not a native OS-task/destructor join. The
        // remaining library-owned clones/private queue borrow no capture file
        // or JS output buffer. Encoder/file writers join at their own boundary.
        clearTimeout(cleanupTimer)
        client.off('ffi_event', onEvent)
        if (cleanupError) rejectClose(cleanupError)
        else resolveClose()
      } else if (!cleanupTimer) {
        cleanupTimer = setTimeout(() => {
          // Retain the disposal-only listener and exact owner after timeout.
          // A stop request is not terminal native completion; supervise/join
          // the bridge process before retiring held resources or files.
          uncertain(new Error('Cloak native media did not confirm EOS before its five-second cleanup deadline.'))
        }, cleanupTimeoutMs)
      }
      if (cleanupError) rejectClose(cleanupError)
      return closePromise
    }
    const fail = (error, unconfirmed = false) => {
      failure ??= reason(error)
      if (unconfirmed) uncertain(error)
      void close().catch(() => {})
      wake()
    }
    const onEvent = event => {
      if (event.message?.case !== (video ? 'videoStreamEvent' : 'audioStreamEvent')
          || event.message.value.streamHandle !== id) return
      const message = event.message.value.message
      if (message.case === 'eos') {
        if (!closing) failure ??= new Error('The selected Cloak media track ended.')
        void close(true).catch(() => {})
        return
      }
      if (message.case !== 'frameReceived') return
      const owned = video ? message.value.buffer : message.value.frame
      let frameHandle, acquiringOwnership = true
      try {
        if (typeof owned?.handle?.id !== 'bigint' || owned.handle.id <= 0n) throw new Error('Cloak native frame has no owned handle.')
        frameHandle = new ffi.FfiHandle(owned.handle.id)
        acquiringOwnership = false
        if (closing) return // Dispose late owned frames without reading/copying their content.
        assertCurrent()
        const info = owned.info
        if (typeof info?.dataPtr !== 'bigint' || info.dataPtr <= 0n) throw new Error('Cloak native media frame has no data.')
        let frame, bytes
        if (video) {
          dimensions(info.width, info.height, limits)
          if (!Number.isInteger(info.type) || info.type < 0 || info.type > ffi.VideoBufferType.NV12
              || !Number.isInteger(message.value.rotation) || message.value.rotation < 0 || message.value.rotation > 3
              || typeof message.value.timestampUs !== 'bigint') throw new Error('Cloak native video layout is unsupported.')
          if (queue.length) return // No unbounded ReadableStream or retained pre-call frames.
          if (info.type !== ffi.VideoBufferType.RGBA || info.stride !== info.width * 4)
            throw new Error('Cloak native RGBA layout is unsupported.')
          bytes = info.width * info.height * 4
          frame = { width: info.width, height: info.height, rotation: message.value.rotation,
            timestampUs: message.value.timestampUs, receivedAt: performance.now() }
        } else {
          if (info.sampleRate !== SAMPLE_RATE || info.numChannels !== AUDIO_CHANNELS || !Number.isSafeInteger(info.samplesPerChannel)
              || info.samplesPerChannel < 1 || info.samplesPerChannel > 960) throw new Error('Cloak native audio layout is unsupported.')
          const receivedAt = performance.now()
          if (admitFrame(receivedAt) !== true) return
          if (queue.length >= 100) throw new Error('Cloak media audio capture queue exhausted; capture was stopped.')
          bytes = info.samplesPerChannel * AUDIO_FRAME_BYTES; frame = { samplesPerChannel: info.samplesPerChannel, receivedAt }
        }
        const data = client.copyBuffer(info.dataPtr, bytes)
        if (!(data instanceof Uint8Array) || data.byteLength !== bytes) throw new Error('Cloak native media copy was incomplete.')
        queue.push({ ...frame, data }); wake()
      } catch (error) { fail(error, acquiringOwnership) }
      finally {
        if (frameHandle) try { frameHandle.dispose() } catch (error) { fail(error, true) }
      }
    }
    client.on('ffi_event', onEvent)
    return {
      take() { if (failure) throw failure; return queue.shift() ?? null },
      async next(signal) {
        abort(signal)
        if (!queue.length && !closing) await new Promise((resolveValue, reject) => {
          const canceled = () => { waiter = null; signal.removeEventListener('abort', canceled); reject(reason(signal.reason)) }
          waiter = () => { signal.removeEventListener('abort', canceled); resolveValue() }
          signal.addEventListener('abort', canceled, { once: true })
        })
        abort(signal)
        if (failure) throw failure
        return queue.shift() ?? null
      },
      close() { return close() },
    }
  }
  return { openVideo: (track, options) => openReader('video', track, options),
    openAudio: (track, options) => openReader('audio', track, options) }
}
