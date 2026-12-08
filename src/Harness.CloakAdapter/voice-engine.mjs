import { readFile } from 'node:fs/promises'

const RTC_VERSION = '1.2.1'
const FFI_VERSION = '0.13.1'

// Upstream's pinned setKey omits its required key argument. Use Cloak's engine
// injection seam, never modify vendor files/prototypes. roomHandle is a known
// TypeScript-private runtime field: exact pins and guards make drift fail closed.
//
// rtc-node 1.2.1 Room.connect registers its onFfiEvent arrow on the process-wide
// FfiClient (room.ts:329). After a server-initiated disconnect (every voice
// leave, SDK rejoin or moderator removal), cleanupOnDisconnect leaves it there
// and disconnect() returns at room.ts:398, before the removal at room.ts:416, so
// the dropped Room stays reachable for the process lifetime. ffiEvents is that
// client (from ffi_client.cjs) and event name; disposal removes exactly this
// room's registered function. A no-op when rtc-node already removed it.
export function createHarnessVoiceEngine(rtc, ffi, { ownResource = () => {}, inputOwner = null, onRoom = () => {}, ffiEvents } = {}) {
  if (typeof rtc?.Room !== 'function'
      || typeof rtc.TrackKind?.KIND_AUDIO !== 'number' || typeof rtc.TrackSource?.SOURCE_SCREENSHARE_AUDIO !== 'number'
      || !['FfiRequest', 'FfiResponse', 'E2eeRequest', 'SetKeyRequest']
        .every(name => typeof ffi?.[name] === 'function')
      || typeof ffi.livekitFfiRequest !== 'function'
      || typeof ffiEvents?.client !== 'function' || typeof ffiEvents.event !== 'string')
    throw new Error('Unsupported Cloak voice engine compatibility contract.')

  // Speech is a participant's microphone (or unlabelled) audio. Their stream (screen share and its audio) and camera
  // are media the bot receives only while a capture holds them: room-scope autoSubscribe would otherwise receive and
  // decrypt every video, and the SDK's one speech tap per participant would replace a streamer's microphone with
  // their stream's audio, transcribing the stream as their speech.
  const speech = publication => publication?.kind === rtc.TrackKind.KIND_AUDIO
    && publication.source !== rtc.TrackSource.SOURCE_SCREENSHARE_AUDIO
  const speechEvents = new Set(['trackSubscribed', 'trackUnsubscribed'])

  class HarnessVoiceRoom {
    #room = new rtc.Room()
    // Media publications a capture holds subscribed, with their hold counts.
    #holds = new Map()
    // The SDK's speech listeners, by event, see speech tracks only.
    #speechListeners = new Map()
    #ffiListener = this.#room.onFfiEvent
    #ffiListening = false
    #provider = null
    #disconnecting = null
    #disconnected = false
    #mediaGap = false
    constructor() {
      if (typeof this.#ffiListener !== 'function')
        throw new Error('Cloak voice engine room-event layout changed; refusing unreleasable native rooms.')
      ownResource(this, 'room')
      this.#room.on('trackSubscribed', (track, publication) => {
        if (!speech(publication) && !this.#holds.has(publication)) publication.setSubscribed(false)
      })
      const room = this
      // The capture tool's view: every track's events, and holds on media publications.
      this.media = Object.freeze({
        get remoteParticipants() { return room.#room.remoteParticipants },
        on: (...args) => { this.#room.on(...args) },
        off: (...args) => { this.#room.off(...args) },
        // Subscribes a publication until the returned release, which unsubscribes it again unless it is speech or
        // another capture still holds it.
        hold: publication => {
          const first = !this.#holds.has(publication)
          this.#holds.set(publication, (this.#holds.get(publication) ?? 0) + 1)
          // Always on the first hold: the room's own unsubscribe may still be in flight while subscribed reads true.
          if (first && !speech(publication)) publication.setSubscribed(true)
          let released = false
          return () => {
            if (released) return
            released = true
            const count = this.#holds.get(publication) - 1
            if (count > 0) { this.#holds.set(publication, count); return }
            this.#holds.delete(publication)
            if (!speech(publication) && publication.subscribed) publication.setSubscribed(false)
          }
        },
      })
      onRoom(this)
    }
    get localParticipant() { return this.#room.localParticipant }
    get remoteParticipants() { return this.#room.remoteParticipants }
    get mediaConnected() { return !this.#mediaGap && this.#room.connectionState === ffi.ConnectionState.CONN_CONNECTED }
    markMediaGap() { this.#mediaGap = true }
    refreshMediaTransport() {
      this.#mediaGap = this.#room.connectionState !== ffi.ConnectionState.CONN_CONNECTED
      return this.mediaConnected
    }
    get e2eeManager() {
      return this.#provider ? { keyProvider: this.#provider } : undefined
    }
    on(name, listener) {
      if (!speechEvents.has(name)) { this.#room.on(name, listener); return }
      const listeners = this.#speechListeners.get(name) ?? new Map()
      this.#speechListeners.set(name, listeners)
      if (listeners.has(listener)) return
      const filtered = (track, publication, participant) => {
        if (speech(publication)) listener(track, publication, participant)
      }
      listeners.set(listener, filtered)
      this.#room.on(name, filtered)
    }
    off(name, listener) {
      const filtered = this.#speechListeners.get(name)?.get(listener)
      if (filtered) { this.#speechListeners.get(name).delete(listener); this.#room.off(name, filtered) }
      else this.#room.off(name, listener)
    }
    async connect(...args) {
      if (this.#disconnecting) throw new Error('Cloak voice room cleanup is still in progress.')
      this.#disconnected = false
      this.#ffiListening = true
      try {
        // Native connect can fail after allocating/connecting the room (for
        // example while acknowledging readiness). Cleanup owns that path too.
        await this.#room.connect(...args)
        const provider = this.#room.e2eeManager?.keyProvider
        if (typeof provider?.roomHandle !== 'bigint' || provider.roomHandle <= 0n)
          throw new Error('Cloak voice engine room-key layout changed; refusing unencrypted or incomplete key setup.')
        const roomHandle = provider.roomHandle
        const adapted = {
          setKey: (participantIdentity, key, keyIndex) => {
            if (this.#provider !== adapted)
              throw new Error('Cloak voice key provider is no longer connected.')
            if (typeof participantIdentity !== 'string' || !participantIdentity
                || participantIdentity.length > 256 || !(key instanceof Uint8Array)
                || key.byteLength !== 32 || keyIndex !== 0)
              throw new Error('Invalid Cloak voice frame-key request.')
            const request = new ffi.FfiRequest({ message: {
              case: 'e2ee', value: new ffi.E2eeRequest({ roomHandle, message: {
                case: 'setKey', value: new ffi.SetKeyRequest({
                  participantIdentity, key, keyIndex,
                }),
              } }),
            } })
            const response = ffi.FfiResponse.fromBinary(ffi.livekitFfiRequest(request.toBinary()))
            if (response.message.case !== 'e2ee'
                || response.message.value.message.case !== 'setKey')
              throw new Error('Cloak voice engine returned an unexpected key-install response.')
          },
        }
        this.#provider = adapted
      } catch (error) {
        this.#provider = null
        try { await this.disconnect() }
        catch (cleanup) { throw new AggregateError([error, cleanup], 'Cloak voice setup and cleanup failed.') }
        throw error
      }
    }
    disconnect() {
      this.#mediaGap = true
      this.#provider = null
      if (this.#disconnected) return Promise.resolve()
      if (this.#disconnecting) return this.#disconnecting
      this.#disconnecting = Promise.resolve().then(() => this.#room.disconnect()).then(() => {
        // Only after the room settled: a failed disconnect keeps its live
        // listener for the owner's retry. The client exists once connect ran.
        if (this.#ffiListening) ffiEvents.client().off(ffiEvents.event, this.#ffiListener)
        this.#ffiListening = false
        this.#disconnected = true
      }).finally(() => { this.#disconnecting = null })
      return this.#disconnecting
    }
  }
  // SDK 0.7.1 still swallows AudioSource.close failures, both in detach and when
  // the engine drops the room under a session. Retain the actual injected
  // native owner, not the SDK's already-detached boolean.
  const AudioSource = typeof rtc.AudioSource === 'function' ? class extends rtc.AudioSource {
    #closing = null
    #closed = false
    constructor(...args) { super(...args); ownResource(this, 'source') }
    close() {
      if (this.#closed) return Promise.resolve()
      if (this.#closing) return this.#closing
      this.#closing = Promise.resolve().then(() => super.close()).then(() => {
        this.#closed = true
      }).finally(() => { this.#closing = null })
      return this.#closing
    }
  } : rtc.AudioSource
  return { ...rtc, Room: HarnessVoiceRoom, AudioSource,
    ...(inputOwner ? { AudioStream: inputOwner.AudioStream } : {}),
  }
}

// rtc-node's push source does not observe ReadableStream backpressure. Compose
// its pinned source/controller seam rather than mutating vendor code. A frame
// is one bounded native allocation before admission; queued/borrowed copies are
// charged until the Harness consumer releases them or joined detach completes.
export function createVoiceInputOwner(Source, budget, maximumReaders = 64, {
  getEpoch = () => null,
  getIdentity = () => null,
  getSpeakerEpoch = () => null,
  now = () => Math.trunc(performance.timeOrigin + performance.now()),
} = {}) {
  if (typeof Source !== 'function' || typeof budget?.reserve !== 'function'
      || typeof budget?.release !== 'function' || !Number.isSafeInteger(maximumReaders)
      || maximumReaders < 1 || maximumReaders > 64
      || [getEpoch, getIdentity, getSpeakerEpoch, now].some(value => typeof value !== 'function'))
    throw new Error('Unsupported Cloak bounded native-input contract.')
  const streams = new Set()
  const frames = new Map()
  const ownedSources = new WeakSet()
  const sourcesByConsumer = new WeakMap()
  let requestingSource = null
  const releaseFrame = data => {
    const metadata = frames.get(data)
    if (!metadata) return
    frames.delete(data)
    budget.release(metadata.bytes)
    metadata.sourceId.frameData.delete(data)
    if (metadata.sourceId.frameCount === 0)
      for (const notify of [...metadata.sourceId.drainObservers]) notify()
  }
  let closing = false, failureReason = null, rejectFailure
  const failure = new Promise((_, reject) => { rejectFailure = reject })
  // Attach may fail before a consumer exists. The owner still retains the
  // original rejected promise for the later consumer/cleanup result.
  void failure.catch(() => {})
  const fail = reason => {
    if (failureReason) return
    failureReason = reason instanceof Error ? reason : new Error('Cloak native input failed.')
    closing = true
    rejectFailure(failureReason)
    for (const stream of streams) void stream.cancel().catch(() => {})
  }
  class AudioStream {
    #stream
    constructor(track, options) {
      if (closing || streams.size >= maximumReaders) {
        const reason = new Error('Cloak native-reader admission exhausted or closed; the whole receive stream failed.')
        fail(reason)
        throw reason
      }
      if (options?.sampleRate !== 16_000 || options?.numChannels !== 1)
        throw new Error('Cloak bounded native input requires16kHz mono.')
      let source
      let identity
      try {
        identity = getIdentity(track)
        source = new Source(track, { ...options, frameSizeMs: 20 })
      }
      catch (reason) { fail(reason); throw reason }
      let canceling = null, canceled = false, controllerClosed = false, sourceEnded = false, cancellationFailure = null
      let streamController
      const queuedFrames = new Set()
      const reads = new Set()
      const owned = {
        frameData: new Set(),
        get frameCount() { return this.frameData.size },
        drainObservers: new Set(),
        cancel() {
          if (canceled) return Promise.resolve()
          if (canceling) return canceling
          if (cancellationFailure) return Promise.reject(cancellationFailure)
          controllerClosed = true
          // Owner shutdown can reach us without reader.cancel(). Error that
          // queue too, so native settlement never frees still-readable frames.
          streamController?.error(new Error('Cloak native reader admission is closing.'))
          canceling = Promise.resolve().then(() => sourceEnded ? undefined : source.cancel()).then(async () => {
            // ReadableStream cancellation closes its queue before calling us.
            // Reads already fulfilled still own their frames; let their handoff
            // observers run before retiring only the unreachable queued frames.
            await Promise.all([...reads])
            for (const data of queuedFrames) {
              releaseFrame(data)
            }
            queuedFrames.clear()
            canceled = true
            streams.delete(owned)
          }).catch(reason => {
            // The pinned native source sets disposed before fallible handle
            // disposal. Its later no-op cancel cannot independently prove a
            // failed first disposal completed: retain until bridge settlement.
            cancellationFailure = new Error('Cloak native reader cleanup is unconfirmed; bridge restart is required.', { cause: reason })
            fail(cancellationFailure)
            throw cancellationFailure
          })
            .finally(() => { canceling = null })
          return canceling
        },
      }
      ownedSources.add(owned)
      if (requestingSource !== null) {
        const consumerSources = sourcesByConsumer.get(requestingSource) ?? new Set()
        consumerSources.add(owned)
        sourcesByConsumer.set(requestingSource, consumerSources)
      }
      streams.add(owned)
      this.#stream = new ReadableStream({
        start(controller) {
          streamController = controller
          source.start({
            enqueue(frame) {
              if (controllerClosed || canceled) return
              try {
                if (!(frame?.data instanceof Int16Array) || frame.sampleRate !== 16_000
                    || frame.channels !== 1 || !Number.isSafeInteger(frame.samplesPerChannel)
                    || frame.samplesPerChannel < 1 || frame.samplesPerChannel > 320
                    || frame.data.length !== frame.samplesPerChannel || frames.has(frame.data))
                  throw new Error('Cloak native input returned an invalid or oversized20ms frame; the whole receive stream failed.')
                const receivedAt = now()
                if (!Number.isSafeInteger(receivedAt) || !Number.isFinite(new Date(receivedAt).getTime()))
                  throw new Error('Cloak native input receiver clock is invalid.')
                const metadata = { bytes: frame.data.byteLength, epoch: getEpoch(), receivedAt,
                  identity, speakerEpoch: getSpeakerEpoch(identity), sourceId: owned, consumerOwned: false }
                budget.reserve(frame.data.byteLength)
                frames.set(frame.data, metadata)
                owned.frameData.add(frame.data)
                queuedFrames.add(frame.data)
                controller.enqueue(frame)
              } catch (reason) {
                controllerClosed = true
                controller.error(reason)
                fail(reason)
              }
            },
            close() {
              // Pinned AudioStreamSource.teardown closes only after removing
              // its FFI listener and disposing its native handle. Buffered
              // frames remain readable; only active reader admission retires.
              sourceEnded = true
              if (!canceling) streams.delete(owned)
              if (!controllerClosed) { controllerClosed = true; controller.close() }
            },
            error(reason) {
              if (!controllerClosed) { controllerClosed = true; controller.error(reason) }
              fail(reason)
            },
          })
        },
        cancel() { controllerClosed = true; return owned.cancel() },
      })
      this.getReader = () => {
        const reader = this.#stream.getReader()
        return {
          get closed() { return reader.closed },
          read() {
            const result = reader.read().then(item => {
              if (!item.done) queuedFrames.delete(item.value.data)
              return item
            })
            const settled = result.then(() => {}, () => {})
            reads.add(settled)
            void settled.then(() => reads.delete(settled))
            return result
          },
          cancel: reason => reader.cancel(reason),
          releaseLock: () => reader.releaseLock(),
        }
      }
    }
  }
  return {
    AudioStream, failure,
    readFromSource(sourceId, read) {
      if (requestingSource !== null) throw new Error('Cloak native source opening is unexpectedly reentrant.')
      requestingSource = sourceId
      // SDK 0.7.1 opens its injected AudioStream synchronously in tap.next/pull.
      // This preparation binding ends before the asynchronous read settles.
      try { return read() }
      finally { requestingSource = null }
    },
    claimFrame(data) {
      const metadata = frames.get(data)
      if (!metadata) throw new Error('Cloak voice handoff has no native input reservation.')
      metadata.consumerOwned = true
    },
    async retireSourceHandoffs(sourceId) {
      const nativeSources = sourcesByConsumer.get(sourceId)
      if (!nativeSources) return
      const results = await Promise.allSettled([...nativeSources].map(source => source.cancel()))
      const errors = results.filter(result => result.status === 'rejected').map(result => result.reason)
      if (errors.length) throw new AggregateError(errors, 'Cloak native source handoff cleanup is unconfirmed.')
      // Public tap return and its pending read joined before this call. The SDK
      // can no longer publish an unclaimed handoff discarded during unsubscribe.
      for (const source of nativeSources)
        for (const data of source.frameData)
          if (!frames.get(data).consumerOwned) releaseFrame(data)
      sourcesByConsumer.delete(sourceId)
    },
    frameMetadata(data) {
      const metadata = frames.get(data)
      if (!metadata) throw new Error('Cloak voice frame has no native input reservation.')
      return metadata
    },
    releaseFrame,
    sourceHasFrames(sourceId) {
      if (!ownedSources.has(sourceId)) throw new Error('Cloak native source identity is not owned.')
      return sourceId.frameCount !== 0
    },
    observeSourceDrain(sourceId, callback) {
      if (!ownedSources.has(sourceId) || typeof callback !== 'function')
        throw new Error('Cloak native source drain observation is invalid.')
      let observing = true
      const notify = () => { if (observing) callback() }
      if (sourceId.frameCount === 0) queueMicrotask(notify)
      else sourceId.drainObservers.add(notify)
      return () => { observing = false; sourceId.drainObservers.delete(notify) }
    },
    async cleanup() {
      closing = true
      const results = await Promise.allSettled([...streams].map(stream => stream.cancel()))
      const errors = results.filter(result => result.status === 'rejected').map(result => result.reason)
      if (errors.length) throw new AggregateError(errors, 'Cloak native-reader cleanup is unconfirmed; owners remain retained.')
    },
    releaseJoinedFrames() {
      if (streams.size !== 0) throw new Error('Cloak input cannot release frames before native-reader cleanup settles.')
      for (const data of frames.keys()) releaseFrame(data)
    },
  }
}

export async function* observeVoiceInputFailure(frames, failure) {
  const iterator = frames[Symbol.asyncIterator]()
  let rejectPending = null
  let failed = false
  let failureReason
  let primary, hasPrimary = false
  // One owner-failure subscription for the whole consumer, not one retained
  // reaction on the same pending failure promise for each healthy PCM frame.
  const onFailure = reason => {
    failed = true
    failureReason = reason
    rejectPending?.(reason)
  }
  void Promise.resolve(failure).then(
    () => onFailure(new Error('Cloak native input failure channel resolved unexpectedly.')),
    onFailure)
  try {
    while (true) {
      if (failed) throw failureReason
      const item = await new Promise((resolve, reject) => {
        rejectPending = reject
        Promise.resolve().then(() => iterator.next()).then(resolve, reject)
      }).finally(() => { rejectPending = null })
      if (item.done) return
      yield item.value
    }
  } catch (error) { primary = error; hasPrimary = true; throw error }
  finally {
    rejectPending = null
    try { await iterator.return?.() }
    catch (cleanup) {
      if (hasPrimary) throw new AggregateError([primary, cleanup], 'Cloak receive and public/native source cleanup failed.')
      throw cleanup
    }
  }
}

export function bindVoiceTransportEvents(room, onUnavailable, onAvailable) {
  const unavailable = () => { room.markMediaGap(); onUnavailable() }
  const refresh = () => { if (room.refreshMediaTransport()) onAvailable(); else onUnavailable() }
  room.on('reconnecting', unavailable)
  room.on('disconnected', unavailable)
  // The FFI's reconnected and connection-state updates have separate events.
  // Either order must recover immediately once current native state is ready.
  room.on('reconnected', refresh)
  room.on('connectionStateChanged', refresh)
}

export function createVoiceResourceOwner() {
  const resources = new Map()
  let cleanup = null
  let closing = false
  return {
    async waitForPlayout() {
      const source = resources.get('source')
      const room = resources.get('room')
      if (closing || !room?.mediaConnected || typeof source?.waitForPlayout !== 'function')
        throw new Error('Cloak native playback source is unavailable or cannot prove playout settlement.')
      await source.waitForPlayout()
      if (closing || !room.mediaConnected)
        throw new Error('Cloak native voice transport changed before playout completed.')
    },
    queuedMs() {
      const queued = resources.get('source')?.queuedDuration
      return Number.isFinite(queued) && queued > 0 ? queued : 0
    },
    // Waits out the audio queued in the owned source now, for audio mixed into a stream that keeps
    // the queue full (waitForPlayout would wait for the stream to end).
    async waitForQueuedAudio(sleep = ms => new Promise(resolve => setTimeout(resolve, ms))) {
      const room = resources.get('room')
      if (closing || !room?.mediaConnected) throw new Error('Cloak native voice transport is unavailable.')
      await sleep(this.queuedMs())
      if (closing || !room.mediaConnected)
        throw new Error('Cloak native voice transport changed before playout completed.')
    },
    // Drops the PCM still queued in the owned source (music that was stopped) and returns how many
    // milliseconds of it there were.
    takeQueuedMs() {
      const source = resources.get('source')
      if (closing || typeof source?.clearQueue !== 'function') return 0
      const queued = source.queuedDuration
      source.clearQueue()
      return Number.isFinite(queued) && queued > 0 ? queued : 0
    },
    ownResource(resource, kind) {
      if (closing || !['room', 'source'].includes(kind) || resources.has(kind))
        throw new Error('Cloak voice native-resource admission is closed or exhausted.')
      resources.set(kind, resource)
    },
    cleanup() {
      closing = true
      if (cleanup) return cleanup
      cleanup = (async () => {
        const failures = []
        for (const [kind, resource] of [...resources].reverse()) {
          try {
            await (kind === 'room' ? resource.disconnect() : resource.close())
            resources.delete(kind)
          } catch (reason) { failures.push(reason) }
        }
        if (failures.length) throw new AggregateError(failures, 'Cloak voice native cleanup is unconfirmed; resources remain owned.')
      })().finally(() => { cleanup = null })
      return cleanup
    },
  }
}

export async function playAndDrainVoiceResource(player, resource, owner) {
  await player.play(resource)
  // captureFrame completion admits PCM to the source queue. Only the owned
  // source's supported playout wait establishes that its queue has drained.
  await owner.waitForPlayout()
}

// The voice engine and media capture both reach into these exact vendor
// layouts (package.json pins the same versions). Returns rtc-node's entry URL.
export async function resolvePinnedRtc(component) {
  const rtcUrl = import.meta.resolve('@livekit/rtc-node')
  const ffiUrl = import.meta.resolve('@livekit/rtc-ffi-bindings')
  const [rtcPackage, ffiPackage] = await Promise.all([
    readFile(new URL('../package.json', rtcUrl), 'utf8'),
    readFile(new URL('./package.json', ffiUrl), 'utf8'),
  ])
  if (JSON.parse(rtcPackage).version !== RTC_VERSION
      || JSON.parse(ffiPackage).version !== FFI_VERSION)
    throw new Error(`Cloak ${component} requires rtc-node ${RTC_VERSION} and rtc-ffi-bindings ${FFI_VERSION}.`)
  return rtcUrl
}

export async function loadHarnessVoiceEngine(options = {}) {
  const rtcUrl = await resolvePinnedRtc('voice compatibility')
  const [rtc, ffi, sourceModule, clientModule] = await Promise.all([
    import('@livekit/rtc-node'), import('@livekit/rtc-ffi-bindings'),
    // The ESM entry re-exports index.cjs. Its source must use the same CJS
    // FfiClient singleton as Room, never a separately initialized native engine.
    import(new URL('./audio_stream.cjs', rtcUrl).href),
    import(new URL('./ffi_client.cjs', rtcUrl).href),
  ])
  const { FfiClient, FfiClientEvent } = clientModule
  if (typeof FfiClient !== 'function' || typeof FfiClientEvent?.FfiEvent !== 'string')
    throw new Error('Cloak voice engine FFI client layout changed.')
  const inputOwner = options.bufferBudget ? createVoiceInputOwner(sourceModule.AudioStreamSource,
    options.bufferBudget, 64, { getEpoch: options.inputEpoch,
      getIdentity: options.inputIdentity, getSpeakerEpoch: options.inputSpeakerEpoch }) : null
  options.onInputOwner?.(inputOwner)
  // FfiClient.instance initializes the native runtime; read it only on disposal.
  return createHarnessVoiceEngine(rtc, ffi, { ...options, inputOwner,
    ffiEvents: { client: () => FfiClient.instance, event: FfiClientEvent.FfiEvent } })
}
