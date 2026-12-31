import { fileURLToPath } from 'node:url'
import { createHash, randomUUID } from 'node:crypto'
import { createWriteStream } from 'node:fs'
import { spawn } from 'node:child_process'
import { lstat, readFile, rm, unlink, writeFile } from 'node:fs/promises'
import { dirname, join, relative, resolve } from 'node:path'
import { TextDecoder } from 'node:util'
import { bindVoiceTransportEvents, createVoiceResourceOwner, loadHarnessVoiceEngine, observeVoiceInputFailure, playAndDrainVoiceResource } from './voice-engine.mjs'
import { createMediaCaptureRuntime, loadNativeMediaReaders } from './media-capture.mjs'
import { createVoiceContextPublisher, voiceTrackIdentity } from './voice-context.mjs'
import { createDirectoryCommandRuntime } from './directory-discovery.mjs'
import { createThreadRecoveryRuntime } from './thread-recovery.mjs'
import { VisibleNameCache, cleanName, createNamedLane, createVisibleNameResolver, visibleName } from './visible-names.mjs'
import { createVoiceFrameReceiver } from './voice-receiver.mjs'
import { TURN_MAXIMUM_SILENCE_MS, TURN_MINIMUM_SILENCE_MS, TURN_MINIMUM_SPEECH_MS, TURN_RETAINED_SILENCE_MS, VOICE_TURN_MODES, VoiceTurnModels } from './voice-turn.mjs'
import { TURN_WINDOW_SAMPLES } from './voice-turn-features.mjs'
import { MUSIC_PLAYED_KEPT, MUSIC_QUEUE_MAX, createMusicDecoder, createMusicPlayer, createMusicVolumes, createOEmbedDescriber, createYtDlpDownloader, createYtDlpPlaylistReader, createYtDlpSearch, firstPlayable, formatMusicTime, formatNowPlaying, formatQueue, musicPlaylistUrl, musicWatchUrl, youtubeLink, parseMusicCommand, prepareMusicDirectory } from './voice-music.mjs'
import { createCheckedKeystore, createDurableFileKeystore, loginWithCanonicalKeystore } from './keystore.mjs'
import {
  ChannelType, Client, CloakActionError, CloakComponentError, CloakEmbedError, CloakRestError,
  CloakSendTimeoutError,
  BotState, Op, VoiceMediaSession,
  assertCardMessage, encodeBotEmbed,
  channelTypeName, ffmpegResource, pcmFrameBytes,
  parseFileRefs, parseMentions, userMention,
} from '@cloak-software/bot-sdk'

const MAX_LINE_BYTES = 8_388_608
const MAX_CONTENT_CHARS = 1_048_576
const MAX_INBOUND_CONTENT_CHARS = 20_000
// What a longer message ends with: the sender gets an answer that says so, where the whole message used to vanish.
export const INBOUND_CONTENT_CUT_NOTE = '\n\n[Harness received only the first part of this message: it is longer than 20,000 characters.]'
// Core's text plus what the projection adds: mention prefixes (at most 100 ids) and the
// skipped-attachment note (at most MAX_OUTBOUND_ATTACHMENT_FILES lines).
const MAX_PROJECTED_CONTENT_CHARS = MAX_CONTENT_CHARS + 131_072
const MAX_CONTROL_ARGUMENT_CHARS = 500
// Server-supplied native registrations (registry built-ins). Cloak caps a bot at 50;
// names and option names use its command grammar, descriptions 1-100 characters.
const MAX_NATIVE_COMMANDS = 40
const COMMAND_NAME_PATTERN = /^[a-z0-9][a-z0-9_-]{0,31}$/
const MAX_VOICE_PARTICIPANTS = 10_000
const MAX_VOICE_AUDIO_BYTES = 25 * 1024 * 1024
const MAX_VOICE_PCM_BYTES = MAX_VOICE_AUDIO_BYTES - 44
export const MAX_AGGREGATE_PCM_BYTES = 64 * 1024 * 1024
const PCM_ACCUMULATION_CHUNK_BYTES = 64 * 1_024
// Both directions' limits arrive from Core at startup (AttachmentLimits, CloakOutboundAttachmentLimits).
// SDK 0.7.1 reads a whole download body into memory, so Core's inbound per-file limit is bounded here.
const MAX_INBOUND_ATTACHMENT_LIMIT_BYTES = 256 * 1024 * 1024
// Upper bounds on Core's configured outbound limits: every file is read into memory per send.
const MAX_OUTBOUND_ATTACHMENT_FILES = 32
const MAX_OUTBOUND_ATTACHMENT_TOTAL_BYTES = 256 * 1024 * 1024
const SKIPPED_ATTACHMENT_REASONS = new Set(['file_size', 'total_size', 'file_count'])
const MAX_SEND_CHUNK_BYTES = 524_288
const VOICE_RECEIVE_SAMPLE_RATE = 16_000
const VOICE_RECEIVE_CHANNELS = 1
const VOICE_VAD_THRESHOLD = 500
const VOICE_PRE_ROLL_MS = 250
const VOICE_MIN_SPEECH_MS = 200
const VOICE_TRAILING_SILENCE_MS = 750
const VOICE_MAX_UTTERANCE_MS = 60_000
const MAX_VOICE_TURN_RECORD_CHARS = 2_048
const VOICE_TURN_WINDOW_BYTES = TURN_WINDOW_SAMPLES * 2
const HOST_IS_LITTLE_ENDIAN = new Uint8Array(new Uint16Array([1]).buffer)[0] === 1
const MAX_RECENT_MESSAGES = 1_000
const FORUM_POLL_INTERVAL_MS = 2_000
const FORUM_POLL_OVERLAP_MS = 60_000
const MAX_FORUM_TARGETS = 100
const MAX_BINDING_TARGETS = 100
const MAX_BINDING_THREAD_DISCOVERY_PAGES = 100
const BINDING_VISIBILITY_RETRY_DELAYS_MS = Object.freeze([1_000, 5_000, 30_000])
const MAX_VOICE_TARGETS = 100
const MAX_DISCONNECT_RECOVERY_MS = 60 * 60_000
// Wire pages per recovery across the account's targets: at most 1,000 rows.
const MAX_DISCONNECT_RECOVERY_PAGES = 40
// SDK 0.7.1 pageHistory still uses strictly-newer timestamp cursors, including for
// Message cursors, and internally advances after 25-row wire batches. Neither
// a full SDK page nor a shorter internally-paged result proves tied rows were
// exhausted. A read with this limit is exactly one wire batch, so its caller owns
// the cursor. Keep this aligned with the pinned SDK when upgrading it.
const HISTORY_WIRE_PAGE_SIZE = 25
const VOICE_FOLLOW_RECONCILE_WINDOW_MS = 10_000
const VOICE_FOLLOW_MIN_POLL_INTERVAL_MS = 1_000
const MAX_THREAD_DISCOVERY_PAGES = 100
const MAX_FORUM_ACTIVITY_RECOVERY_PAGES = 100
// Wire pages of one post's history per pass: about 10,000 rows.
const MAX_FORUM_HISTORY_RECOVERY_PAGES = 400
const ACTIVITY_PHASE_REACTIONS = Object.freeze({
  seen: '👀', thinking: '🧠', using_tools: '🛠️', compacting: '🗜️', responding: '✍️',
})
const ACTIVITY_DIGITS = Object.freeze(['0️⃣', '1️⃣', '2️⃣', '3️⃣', '4️⃣', '5️⃣', '6️⃣', '7️⃣', '8️⃣', '9️⃣'])
const DELAY_REACTION = '⏳'
const OVERFLOW_REACTION = '➕'
const ACTIVITY_COUNTER_REACTIONS = Object.freeze([
  ...ACTIVITY_DIGITS.slice(1), OVERFLOW_REACTION,
])
const ALL_ACTIVITY_REACTIONS = Object.freeze([
  ...Object.values(ACTIVITY_PHASE_REACTIONS), DELAY_REACTION,
  ...ACTIVITY_COUNTER_REACTIONS,
])

export const REQUIRED_PERMISSIONS = Object.freeze([
  'view_text', 'message_send', 'embed_link', 'upload_file', 'send_in_thread', 'reaction_add',
  'message_read_history', 'commands', 'voice_connect', 'voice_listen', 'voice_speak',
])

let client = null
let checkedKeystore = null
let stopping = false
let terminalFailure = false
let inputStarted = false
// Replies, typing, activity reactions, question retirement and provider-outage notices: a
// conversation sees them in the order Core sent them.
const sendQueue = createBoundedSerialQueue(64)
// Reads nothing on sendQueue is ordered against, each on its own chain so neither holds back a
// reply nor the other: attachment downloads (up to 90 s each, one body in memory at a time) and
// binding-save channel resolution (Core waits 30 s).
const attachmentQueue = createBoundedSerialQueue(64)
const channelResolveQueue = createBoundedSerialQueue(64)
const directoryQueue = createBoundedSerialQueue(4)
// Core admits at most 16 voice operations (MaxPendingSends); the bridge's own room-lifecycle
// work has separate admission so a full command backlog can never drop a media release.
const voiceQueue = createBoundedSerialQueue(16, 16)
const voiceStatusQueue = createBoundedSerialQueue(16)
// Activity-state writes ("Thinking…" on the bot's member row and voice tile); the SDK paces them.
const botStateQueue = createBoundedSerialQueue(16)
const playbackStatusQueue = createBoundedSerialQueue(16)
// Every command queue: shutdown closes their admission and joins their admitted work.
const commandQueues = [sendQueue, attachmentQueue, channelResolveQueue, directoryQueue, voiceQueue, voiceStatusQueue,
  botStateQueue, playbackStatusQueue]
let quiescing = null
let shutdownTask = null
let credentialToRedact = null
let mediaRoot = null
// Core owns the Cloak outbound attachment limits (CloakOutboundAttachmentLimits) and sends
// them at startup, so Core's partition and this boundary check cannot disagree.
let outboundAttachmentLimits = null
// Core's per-file limit for downloads (AttachmentLimits.MaxFileBytes): Cloak's download path has
// no tier limit, so a file over it is reported too large by size and Core names it as not attached.
let inboundAttachmentMaxBytes = null
// One account/startup owns this bridge process. Set before any voice action;
// the endpoint policy stays fixed until that process and its media owners exit.
let voiceAllowInsecure = false
let voiceTurnMode = 'off'
let voiceTurnModels = null
const voiceTurnDirectory = fileURLToPath(new URL('./voice-turn-models/', import.meta.url))
let voiceMedia = null
// Music in the bot's voice channel (voice-music.mjs); runtime mode only.
let voiceMusic = null
let musicVolumes = null
let musicPlaylists = null
let musicSearch = null
let musicDescribe = null
const handledMusicMessages = new Set()
// Music commands and agent music actions still running: shutdown joins them before the client goes
// (their searches are aborted and their lookups abandoned by then), so no reply or result is lost.
const musicOperations = new Set()
function trackMusicOperation(operation) {
  const settled = Promise.resolve(operation).catch(reason => emit({ type: 'error', error: safeError(reason) }))
  musicOperations.add(settled)
  void settled.finally(() => musicOperations.delete(settled))
}
// The SDK membership (VoiceConnection object) the current media was attached for.
let voiceMediaConnection = null
let voiceNativeOwner = null
let voiceInputOwner = null
let voiceReceiveTask = null
let voiceReceiveFrames = null
let voiceReceiveError = null
let voiceDecoder = null
let voiceCaptureRoom = null
let voiceCaptureGeneration = 0
let voiceCaptureReady = false
// Per-speaker voice receive counters of the current attachment, reported to Core as 'diagnostic'
// events when they change (counts and identities only, never audio or text).
const voiceDiagnostics = new Map()
let voiceDiagnosticsReported = ''
let voiceDiagnosticsTimer = null
export function countVoiceDiagnostic(kind, identity = '-') {
  const key = `${kind}:${identity}`
  voiceDiagnostics.set(key, (voiceDiagnostics.get(key) ?? 0) + 1)
  if (voiceDiagnosticsTimer === null) {
    voiceDiagnosticsTimer = setInterval(reportVoiceDiagnostics, 30_000)
    voiceDiagnosticsTimer.unref?.()
  }
}
// Peak sample level per speaker (decrypted silence or a muted microphone stays near zero) and how
// many frames reach the speech threshold. Returns the frame's RMS level for the segmenter, from the
// same pass over its samples.
const voiceLevels = new Map()
function recordVoiceLevel(identity, frame) {
  const data = frame?.data
  if (!(data instanceof Int16Array)) return undefined
  let peak = 0
  let squareSum = 0
  for (let index = 0; index < data.length; index++) {
    const value = data[index]
    squareSum += value * value
    const magnitude = Math.abs(value)
    if (magnitude > peak) peak = magnitude
  }
  const rms = Math.sqrt(squareSum / data.length)
  const now = performance.now()
  voiceLastFrameAt.set(identity, now)
  voiceLevels.set(identity, Math.max(voiceLevels.get(identity) ?? 0, peak))
  if (rms >= VOICE_VAD_THRESHOLD) {
    voiceLastLoudAt.set(identity, now)
    voiceRoomSpeechAt = now
    countVoiceDiagnostic('speech-frame', identity)
  }
  return rms
}

// Receive repair. A participant whose frame key never got installed (the SDK installs the keys of
// the roster it sees at attach and of later joins, so someone it missed at attach stays
// undecryptable) or whose subscription produced no stream is otherwise silent for the whole call:
// LiveKit drops undecryptable frames without any event. A working subscribed track delivers frames
// continuously, silence included, and the SFU reports speaking from the unencrypted audio level.
// So an allowed, unmuted, publishing participant with no frames for VOICE_SILENT_STREAM_MS, or one
// the SFU says is speaking while no frame has reached speech level for VOICE_UNDECRYPTED_SPEECH_MS,
// gets every frame key re-installed and their audio re-subscribed, with a doubling per-identity
// backoff.
const VOICE_REPAIR_CHECK_MS = 5_000
const VOICE_SILENT_STREAM_MS = 15_000
const VOICE_UNDECRYPTED_SPEECH_MS = 8_000
const VOICE_REPAIR_FIRST_BACKOFF_MS = 30_000
const VOICE_REPAIR_MAX_BACKOFF_MS = 300_000
// livekit.proto TrackKind.KIND_AUDIO and TrackSource.SOURCE_SCREENSHARE_AUDIO (a stream's audio, never speech:
// HarnessVoiceRoom keeps it from the speech tap).
const LIVEKIT_TRACK_KIND_AUDIO = 1
const LIVEKIT_TRACK_SOURCE_SCREENSHARE_AUDIO = 4
const voiceLastFrameAt = new Map()
const voiceLastLoudAt = new Map()
// Who is speaking in the bot's room right now (the SFU's active speakers, from the unencrypted audio
// level, without the bot), and when anyone last spoke (that list or a decoded frame at speech level).
let voiceRoomSpeakers = new Set()
let voiceRoomSpeechAt = Number.NEGATIVE_INFINITY

// A reply's first chunk waits for dead air: nobody speaking for VOICE_DEAD_AIR_MS. A room that never
// falls quiet still gets its answer after VOICE_DEAD_AIR_MAX_WAIT_MS.
const VOICE_DEAD_AIR_MS = 700
const VOICE_DEAD_AIR_MAX_WAIT_MS = 30_000
export async function waitForVoiceDeadAir({
  isCurrent,
  now = () => performance.now(),
  sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
  speaking = () => voiceRoomSpeakers.size > 0,
  lastSpeechAt = () => voiceRoomSpeechAt,
  quietMs = VOICE_DEAD_AIR_MS,
  maxWaitMs = VOICE_DEAD_AIR_MAX_WAIT_MS,
} = {}) {
  const startedAt = now()
  let waited = false
  for (;;) {
    if (!isCurrent()) return 'interrupted'
    const at = now()
    if (!speaking() && at - lastSpeechAt() >= quietMs) return waited ? 'waited' : 'quiet'
    if (at - startedAt >= maxWaitMs) return 'timeout'
    waited = true
    await sleep(100)
  }
}
const voiceSubscribedAt = new Map()
const voiceRepairBackoff = new Map()

export function voiceReceiveNeedsRepair({ now, startedAt, subscribedAt = 0, lastFrameAt = 0, lastLoudAt = 0,
  sfuSpeakingAt = Number.NEGATIVE_INFINITY }) {
  if (now - Math.max(startedAt, subscribedAt, lastFrameAt) >= VOICE_SILENT_STREAM_MS) return 'no-frames'
  if (now - sfuSpeakingAt <= VOICE_REPAIR_CHECK_MS
      && now - Math.max(startedAt, subscribedAt, lastLoudAt) >= VOICE_UNDECRYPTED_SPEECH_MS) return 'undecrypted'
  return null
}

function startVoiceReceiveRepair(session, connection, room, speakerAllowed) {
  const startedAt = performance.now()
  const sfuSpeakingAt = new Map()
  voiceRoomSpeakers = new Set()
  const onSpeakers = (speakers) => {
    if (session !== voiceMedia) return
    const now = performance.now()
    const speaking = new Set()
    for (const participant of Array.isArray(speakers) ? speakers : [])
      if (validString(participant?.identity) && participant.identity !== session.identity) {
        sfuSpeakingAt.set(participant.identity, now)
        speaking.add(participant.identity)
      }
    // Speech that just ended still counts as speech now, so dead air starts at this moment.
    if (speaking.size > 0 || voiceRoomSpeakers.size > 0) voiceRoomSpeechAt = now
    voiceRoomSpeakers = speaking
  }
  room.on?.('activeSpeakersChanged', onSpeakers)
  const timer = setInterval(() => {
    if (session !== voiceMedia || session.isClosed) {
      clearInterval(timer)
      room.off?.('activeSpeakersChanged', onSpeakers)
      return
    }
    const now = performance.now()
    for (const participant of room.remoteParticipants?.values?.() ?? []) {
      const identity = participant?.identity
      if (!validString(identity) || identity === session.identity || !speakerAllowed(identity)
          || voiceRuntime?.speakerMuted(identity) === true) continue
      // Speech only: a stream's audio sends no speech frames, and cycling its owner would end a capture holding it.
      const publishing = [...(participant.trackPublications?.values?.() ?? [])]
        .some(publication => publication?.kind === LIVEKIT_TRACK_KIND_AUDIO && publication.muted !== true
          && publication.source !== LIVEKIT_TRACK_SOURCE_SCREENSHARE_AUDIO)
      if (!publishing) continue
      const reason = voiceReceiveNeedsRepair({ now, startedAt, subscribedAt: voiceSubscribedAt.get(identity),
        lastFrameAt: voiceLastFrameAt.get(identity), lastLoudAt: voiceLastLoudAt.get(identity),
        sfuSpeakingAt: sfuSpeakingAt.get(identity) })
      if (reason === null) continue
      const backoff = voiceRepairBackoff.get(identity)
      if (backoff && now < backoff.until) continue
      const delay = backoff ? Math.min(VOICE_REPAIR_MAX_BACKOFF_MS, backoff.delay * 2) : VOICE_REPAIR_FIRST_BACKOFF_MS
      voiceRepairBackoff.set(identity, { until: now + delay, delay })
      countVoiceDiagnostic(`repair-${reason}`, identity)
      emitVoiceEvent('receive_repair', connection, { userId: identity, reason })
      void voiceQueue.runInternal(async () => {
        if (session !== voiceMedia || session.isClosed) return
        const key = client?.voiceKeys?.getVoiceKey(connection.serverId)
        if (key) await session.setVoiceKey(key)
        await session.setSubscribed(identity, false)
        await session.setSubscribed(identity, true)
        voiceSubscribedAt.set(identity, performance.now())
      }).catch((failure) => emit({ type: 'error', error: safeError(failure) }))
    }
  }, VOICE_REPAIR_CHECK_MS)
  timer.unref?.()
}
// A durable voice moment for Core's activity log (ChannelVoiceActivityLog): identities and times only.
function emitVoiceEvent(kind, connection, fields = {}) {
  emit({ type: 'voice_event', kind, scopeId: connection?.serverId ?? null,
    conversationId: connection?.channelId ?? null, occurredAt: new Date().toISOString(), ...fields })
}
// Receive state belongs to one attachment: its counters are reported and their periodic report
// stops (the next session's first counter starts it again), then everything per speaker is
// forgotten, so the maps stay bounded by one membership's speakers, a repair backoff never
// carries into the next session, and speech heard before a detach never holds a later reply.
export function resetVoiceReceiveState() {
  reportVoiceDiagnostics()
  clearInterval(voiceDiagnosticsTimer)
  voiceDiagnosticsTimer = null
  voiceDiagnostics.clear()
  voiceDiagnosticsReported = ''
  voiceLevels.clear()
  voiceLastFrameAt.clear()
  voiceLastLoudAt.clear()
  voiceSubscribedAt.clear()
  voiceRepairBackoff.clear()
  voiceRoomSpeakers = new Set()
  voiceRoomSpeechAt = Number.NEGATIVE_INFINITY
}
function reportVoiceDiagnostics() {
  for (const [identity, peak] of voiceLevels) voiceDiagnostics.set(`peak:${identity}`, peak)
  voiceLevels.clear()
  const summary = [...voiceDiagnostics].sort().map(([key, count]) => `${key}=${count}`).join(' ')
  if (summary === voiceDiagnosticsReported) return
  voiceDiagnosticsReported = summary
  emit({ type: 'diagnostic', message: `voice receive: ${summary}`.slice(0, 4_000) })
}
let mediaCaptureRuntime = null
let mediaCommandRuntime = null
let mediaCaptureLoading = null
let configureForumTargets = null
let bindingRuntime = null
let threadRecoveryRuntime = null
let voiceRuntime = null
let directoryRuntime = null
let directoryEpoch = { ready: false }
let voiceContext = null
let voiceContextReceiving = false
let voiceContextEpoch = {}
let voiceSpeakerInvalidation = null
let forumRuntime = null
// Visible names (visible-names.mjs) and the lane that keeps message-ordered events in
// order while an envelope waits for a name.
let nameResolver = null
let inboundLane = null
let activityReactionIds = null
// The current client's caches of its own question cards (set by start()).
let questionCardRuntime = null
const forumParentKeys = new Set()
const recentMessages = new Map()
let topologySequence = 0
const MIN_NATIVE_OBSERVED_AT = -62_135_596_800_000
const MAX_NATIVE_OBSERVED_AT = 253_402_300_799_999
let nativeObservedAt = MIN_NATIVE_OBSERVED_AT - 1
let outputStream = null

const OUTPUT_LIMIT_FATAL_LINE = `${JSON.stringify({
  type: 'fatal', error: 'Cloak bridge output exceeded its size limit.',
})}\n`
const OUTPUT_LIMIT_FATAL_BYTES = Buffer.byteLength(OUTPUT_LIMIT_FATAL_LINE, 'utf8') - 1

export class VoicePlaybackInterlock {
  #generation = 0
  #stops = 0
  #departures = 0
  #waiting = null

  // The play queue admits one command at a time. The scope ends before any player or mixer handoff.
  async waitBeforeFirstAudio(command, media, wait) {
    if (!command.firstDeliveryId) return wait()
    this.#waiting = { command, media }
    try { return await wait() }
    finally { this.#waiting = null }
  }

  unstartedDelivery(media, connection) {
    const waiting = this.#waiting
    if (!waiting || waiting.media !== media
        || normalizedCloakId(waiting.command.scopeId) !== normalizedCloakId(connection.serverId)
        || normalizedCloakId(waiting.command.conversationId) !== normalizedCloakId(connection.channelId)) return null
    return waiting.command.firstDeliveryId
  }

  begin() { return this.#generation }

  interrupt(session) {
    this.#generation++
    session?.player.stop()
  }

  // The voice stop word: an interruption that playback reports as a stop, not a session change.
  stop(session) {
    this.#stops++
    this.interrupt(session)
  }

  stopMark() { return this.#stops }

  stoppedSince(mark) { return mark !== this.#stops }

  // The bot is leaving the room (a leave or join elsewhere, its followed person left, it was removed, shutdown). A
  // reconnect or a key update interrupts only what is playing; this also ends a reply that has not started, which
  // would otherwise hold the leave back until the room fell quiet and the whole reply had been spoken.
  depart(session) {
    this.#departures++
    this.interrupt(session)
  }

  departureMark() { return this.#departures }

  departedSince(mark) { return mark !== this.#departures }

  interrupted(generation) { return generation !== this.#generation }
}

const voicePlaybackInterlock = new VoicePlaybackInterlock()

export function serializeOutboundLine(value, maximum = MAX_LINE_BYTES) {
  if (!Number.isSafeInteger(maximum) || maximum < 1)
    throw new Error('Invalid Cloak bridge output limit.')
  const serialized = JSON.stringify(value)
  if (typeof serialized !== 'string')
    throw new Error('Invalid Cloak bridge output envelope.')
  if (Buffer.byteLength(serialized, 'utf8') > maximum)
    throw new Error('Cloak bridge output exceeded its size limit.')
  return `${serialized}\n`
}

export function createOutboundEmitter(write, stop, maximum = MAX_LINE_BYTES) {
  if (typeof write !== 'function' || typeof stop !== 'function')
    throw new Error('Invalid Cloak bridge output target.')
  if (!Number.isSafeInteger(maximum) || maximum < OUTPUT_LIMIT_FATAL_BYTES)
    throw new Error('Invalid Cloak bridge output limit.')
  let failed = false
  return (value) => {
    if (failed) return false
    let line
    try { line = serializeOutboundLine(value, maximum) }
    catch {
      // Never send a partial or oversized record to the line-oriented supervisor.
      // This constant is intrinsically bounded and the guard prevents shutdown
      // diagnostics or process-level handlers from recursively emitting failures.
      failed = true
      try { write(OUTPUT_LIMIT_FATAL_LINE) } catch { /* stdout failed */ }
      try { stop() } catch { /* process-level handlers own stop failures */ }
      return false
    }
    try {
      if (write(line) !== false) return true
      // Writable backpressure means the complete triggering record is already
      // queued. Do not append a misleading fatal record or admit more output.
      failed = true
      try { stop() } catch { /* process-level handlers own stop failures */ }
      return false
    } catch {
      failed = true
      try { stop() } catch { /* process-level handlers own stop failures */ }
      return false
    }
  }
}

const emit = createOutboundEmitter(
  (line) => (outputStream ?? process.stdout).write(line), () => { void shutdown(1) })

function safeError(reason) {
  let message = reason instanceof Error ? reason.message : String(reason ?? 'Unknown Cloak error')
  if (typeof message !== 'string' || !message.isWellFormed() || message.includes('\0'))
    return 'Cloak error contained invalid text.'
  if (credentialToRedact) message = message.replaceAll(credentialToRedact, '[credential]')
  message = message
    .replace(/\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b/g, '[credential]')
    .replace(/(?:[0-9a-f-]{8,}\.){2}[A-Za-z0-9_-]{8,}/gi, '[credential]')
    .slice(0, 1_000)
  const last = message.charCodeAt(message.length - 1)
  return last >= 0xD800 && last <= 0xDBFF ? message.slice(0, -1) : message
}

function nextNativeObservedAt(value) {
  if (!Number.isSafeInteger(value) || value < MIN_NATIVE_OBSERVED_AT
      || value > MAX_NATIVE_OBSERVED_AT) {
    throw new Error('Invalid Cloak native observation timestamp.')
  }
  const observedAt = Math.max(value, nativeObservedAt + 1)
  if (observedAt > MAX_NATIVE_OBSERVED_AT)
    throw new Error('Cloak native observation clock is exhausted.')
  nativeObservedAt = observedAt
  return observedAt
}

export function seedNativeObservedAt(floor) {
  if (floor == null) return
  if (!Number.isSafeInteger(floor) || floor < MIN_NATIVE_OBSERVED_AT || floor > MAX_NATIVE_OBSERVED_AT)
    throw new Error('Invalid Cloak native observation timestamp floor.')
  if (floor === MAX_NATIVE_OBSERVED_AT)
    throw new Error('Cloak native observation clock is exhausted.')
  nativeObservedAt = Math.max(nativeObservedAt, floor)
}

export function fatalEnvelope(reason) {
  const loginCode = reason && typeof reason === 'object' && Number.isInteger(reason.loginCode)
    ? reason.loginCode : null
  return {
    type: 'fatal',
    category: loginCode === -2 ? 'credentials_rejected'
      : loginCode === -12 ? 'sdk_outdated' : 'unavailable',
    error: safeError(reason),
  }
}

export function terminalDisconnectEnvelope(reason) {
  const envelope = fatalEnvelope(reason)
  return envelope.category === 'credentials_rejected' || envelope.category === 'sdk_outdated'
    ? envelope : null
}

export function shouldStopAfterStartupFailure(mode, envelope) {
  return mode !== 'runtime'
    || !['credentials_rejected', 'sdk_outdated'].includes(envelope?.category)
}

export function readyEnvelope(user) {
  if (!user || typeof user !== 'object' || !trimStableString(user.id, 500)
      || user.username != null && user.username !== ''
        && !trimStableString(user.username, 500)) {
    throw new Error('Cloak returned an invalid ready identity.')
  }
  return {
    type: 'ready',
    botId: user.id,
    displayName: validString(user.username) ? user.username : user.id,
  }
}

export async function publishRuntimePresence(activeClient, mode) {
  if (mode === 'verify') return
  if (mode !== 'runtime' || typeof activeClient?.setStatus !== 'function')
    throw new Error('Invalid Cloak runtime presence target.')
  // Cloak persists this account-level base status. `online` is deliberately
  // chosen because it alone defers the displayed state to connection liveness;
  // pinned away/busy/dnd/invisible states could outlive a crashed process.
  try { await activeClient.setStatus('online') }
  catch (reason) {
    throw new Error(`Cloak runtime presence publication failed: ${safeError(reason)}`,
      { cause: reason })
  }
}

export function permissionsEnvelope(permissions, observedAt = null) {
  if (!permissions || typeof permissions !== 'object'
      || !trimStableString(permissions.serverId, 500)) {
    throw new Error('Cloak returned an invalid permissions server identity.')
  }
  if (['administrator', ...REQUIRED_PERMISSIONS]
    .some((name) => typeof permissions[name] !== 'boolean'))
    throw new Error('Cloak returned invalid permissions metadata.')
  if (observedAt !== null && (typeof observedAt !== 'string'
      || !Number.isFinite(Date.parse(observedAt)) || new Date(observedAt).toISOString() !== observedAt))
    throw new Error('Cloak returned an invalid permissions observation time.')
  const granted = (value) => permissions.administrator === true || value === true
  return {
    type: 'permissions',
    ...(observedAt === null ? {} : { observedAt }),
    serverId: permissions.serverId,
    viewText: granted(permissions.view_text),
    messageSend: granted(permissions.message_send),
    embedLink: granted(permissions.embed_link),
    uploadFile: granted(permissions.upload_file),
    sendInThread: granted(permissions.send_in_thread),
    reactionAdd: granted(permissions.reaction_add),
    messageReadHistory: granted(permissions.message_read_history),
    commands: granted(permissions.commands),
    voiceConnect: granted(permissions.voice_connect),
    voiceListen: granted(permissions.voice_listen),
    voiceSpeak: granted(permissions.voice_speak),
  }
}

function validString(value, maximum = 500) {
  return typeof value === 'string' && value.length > 0 && value.length <= maximum
    && !value.includes('\0') && value.isWellFormed()
}

export function safeCorrelationId(value) {
  return trimStableString(value, 100) && /^[A-Za-z0-9._:-]+$/.test(value)
    ? value : null
}

class CloakInputEncodingError extends Error { }

export class BoundedLineDecoder {
  #buffer
  #decoder = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true })
  #length = 0
  #maximum

  constructor(maximum = MAX_LINE_BYTES) {
    if (!Number.isSafeInteger(maximum) || maximum < 1 || maximum > MAX_LINE_BYTES)
      throw new Error('Invalid Cloak bridge line limit.')
    this.#maximum = maximum
    this.#buffer = Buffer.allocUnsafe(Math.min(4_096, maximum + 1))
  }

  get retainedChunkCount() { return this.#length === 0 ? 0 : 1 }

  #ensureCapacity(length) {
    if (length <= this.#buffer.length) return
    let capacity = this.#buffer.length
    while (capacity < length)
      capacity = Math.min(this.#maximum + 1, capacity * 2)
    const replacement = Buffer.allocUnsafe(capacity)
    this.#buffer.copy(replacement, 0, 0, this.#length)
    this.#buffer = replacement
  }

  #decode(length) {
    try { return this.#decoder.decode(this.#buffer.subarray(0, length)) }
    catch (reason) {
      this.discard()
      throw new CloakInputEncodingError(
        'Cloak bridge input was not valid UTF-8.', { cause: reason })
    }
  }

  push(chunk, onLine = null) {
    if (!(chunk instanceof Uint8Array))
      throw new Error('Invalid Cloak bridge input chunk.')
    if (onLine !== null && typeof onLine !== 'function')
      throw new Error('Invalid Cloak bridge line consumer.')
    const bytes = Buffer.isBuffer(chunk)
      ? chunk : Buffer.from(chunk.buffer, chunk.byteOffset, chunk.byteLength)
    const lines = onLine === null ? [] : null
    let start = 0
    while (start < bytes.length) {
      const newline = bytes.indexOf(0x0a, start)
      const end = newline < 0 ? bytes.length : newline
      const fragmentLength = end - start
      const length = this.#length + fragmentLength
      const lastByte = fragmentLength > 0
        ? bytes[end - 1]
        : this.#length > 0 ? this.#buffer[this.#length - 1] : undefined
      const terminalCr = newline >= 0 && lastByte === 0x0d
      const retainedLimit = this.#maximum + (lastByte === 0x0d ? 1 : 0)
      if (terminalCr ? length - 1 > this.#maximum : length > retainedLimit) {
        this.discard()
        throw new Error('Cloak bridge input exceeded its size limit.')
      }
      this.#ensureCapacity(length)
      if (fragmentLength > 0)
        bytes.copy(this.#buffer, this.#length, start, end)
      this.#length = length
      if (newline < 0) break
      const lineLength = this.#length - (terminalCr ? 1 : 0)
      const line = this.#decode(lineLength)
      this.discard()
      start = newline + 1
      if (onLine === null) lines.push(line)
      else if (onLine(line) === false) return undefined
    }
    return lines
  }

  finish() {
    if (this.#length === 0) return []
    const lineLength = this.#length - (this.#buffer[this.#length - 1] === 0x0d ? 1 : 0)
    const line = this.#decode(lineLength)
    this.discard()
    return [line]
  }

  discard() {
    this.#length = 0
  }
}

function trimStableString(value, maximum) {
  return validString(value, maximum) && value.trim() === value
}

function validatePresentation(presentation) {
  if (presentation == null) return null
  const kinds = ['turn_update', 'turn_result', 'command_result', 'question', 'notice']
  const tones = ['neutral', 'informational', 'success', 'warning', 'error']
  const sectionKinds = ['reasoning', 'answer', 'detail']
  if (!presentation || typeof presentation !== 'object'
      || !kinds.includes(presentation.kind)
      || !tones.includes(presentation.tone)
      || !trimStableString(presentation.title, 256)
      || !trimStableString(presentation.summary, 1_000)
      || presentation.footer != null && !trimStableString(presentation.footer, 256)
      || !Array.isArray(presentation.sections) || presentation.sections.length > 8
      || presentation.sections.some((section) => !section || typeof section !== 'object'
        || !sectionKinds.includes(section.kind)
        || !trimStableString(section.heading, 128)
        || !trimStableString(section.content, 20_000)
        || typeof section.collapsible !== 'boolean'
        || typeof section.initiallyExpanded !== 'boolean'
        || typeof section.truncated !== 'boolean')
      || !Array.isArray(presentation.metrics) || presentation.metrics.length > 8
      || presentation.metrics.some((metric) => !metric || typeof metric !== 'object'
        || !trimStableString(metric.label, 100) || !trimStableString(metric.unit, 100)
        || !Number.isSafeInteger(metric.current) || metric.current < 0
        || metric.maximum != null && (!Number.isSafeInteger(metric.maximum)
          || metric.maximum < 1))) {
    throw new Error('Invalid Cloak semantic presentation.')
  }
  const question = presentation.question
  if (presentation.kind === 'question') {
    if (!question || typeof question !== 'object'
        || !trimStableString(question.id, 50)
        || !trimStableString(question.prompt, 2_000)
        || typeof question.allowMultiple !== 'boolean'
        || typeof question.allowCustomResponse !== 'boolean'
        || question.allowSkip != null && typeof question.allowSkip !== 'boolean'
        || !Array.isArray(question.choices) || question.choices.length > 12
        // A question without choices is answered in the user's own words.
        || question.choices.length < 2 && !(question.choices.length === 0 && question.allowCustomResponse)
        || question.choices.some((choice) => !choice || typeof choice !== 'object'
          || !trimStableString(choice.id, 50)
          || !trimStableString(choice.label, 200)
          || choice.description != null && !trimStableString(choice.description, 500))
        || new Set(question.choices.map((choice) => choice.id)).size
          !== question.choices.length) {
      throw new Error('Invalid Cloak semantic question.')
    }
  } else if (question != null) {
    throw new Error('Only a question presentation may contain a question.')
  }
  if (presentation.sections.length === 0 && question == null)
    throw new Error('Cloak semantic presentation has no visible content.')
  return presentation
}

function inboundError(message, dropReason = 'invalid_inbound') {
  return Object.assign(new Error(message), { dropReason })
}

function endpoint(raw, label, secureProtocol, insecureProtocol, insecureAllowed, rejectQuery = false) {
  if (raw == null) return undefined
  if (!validString(raw, 2_048) || raw.trim() !== raw)
    throw new Error(`Invalid Cloak ${label} URL.`)
  let parsed
  try { parsed = new URL(raw) } catch { throw new Error(`Invalid Cloak ${label} URL.`) }
  if (!parsed.hostname || parsed.username || parsed.password || parsed.hash
      || rejectQuery && parsed.search
      || parsed.protocol !== secureProtocol
        && !(parsed.protocol === insecureProtocol && insecureAllowed(parsed))) {
    throw new Error(`Invalid or insecure Cloak ${label} URL.`)
  }
  return raw
}

export function validateVoiceEndpoint(raw, allowInsecure = false) {
  const validated = endpoint(raw, 'LiveKit', 'wss:', 'ws:', () => allowInsecure)
  if (validated === undefined) throw new Error('Invalid Cloak LiveKit URL.')
  return validated
}

export function parseStartup(value) {
  const tokenParts = validString(value?.token, 8_192) ? value.token.split('.') : []
  if (!value || typeof value !== 'object' || !['runtime', 'verify'].includes(value.mode)
      || !validString(value.token, 8_192) || tokenParts.length !== 3
      || tokenParts.some((part) => !validString(part, 4_096))
      || /\s/.test(value.token) || !validString(value.keystorePath, 4_096)
      || Object.hasOwn(value, 'requireExistingIdentity') && typeof value.requireExistingIdentity !== 'boolean'
      || Object.hasOwn(value, 'nativeObservedAtFloor') && value.nativeObservedAtFloor !== null
        && (!Number.isSafeInteger(value.nativeObservedAtFloor) || value.nativeObservedAtFloor < MIN_NATIVE_OBSERVED_AT
          || value.nativeObservedAtFloor > MAX_NATIVE_OBSERVED_AT)
      || !validString(value.mediaRoot, 4_096)
      || !validNativeCommands(value.commands)
      || !validOutboundAttachmentLimits(value.outboundAttachmentLimits)
      || !validInboundAttachmentLimit(value.inboundAttachmentMaxBytes)) {
    throw new Error('Invalid Cloak bridge startup message.')
  }
  if (value.nativeObservedAtFloor === MAX_NATIVE_OBSERVED_AT)
    throw new Error('Cloak native observation clock is exhausted.')
  const allowInsecure = value.allowInsecure === true
  const voiceTurnDetection = value.voiceTurnDetection ?? 'off'
  if (!VOICE_TURN_MODES.includes(voiceTurnDetection))
    throw new Error('Invalid Cloak voice turn detection mode.')
  const gatewayUrl = endpoint(value.gatewayUrl, 'gateway', 'wss:', 'ws:',
    () => allowInsecure)
  const restUrl = endpoint(value.restUrl, 'REST', 'https:', 'http:',
    (url) => ['localhost', '127.0.0.1', '[::1]', '::1'].includes(url.hostname), true)
  const livekitUrl = endpoint(value.livekitUrl, 'LiveKit', 'wss:', 'ws:',
    () => allowInsecure)
  if (gatewayUrl && !restUrl) {
    throw new Error('A self-hosted Cloak gateway requires its explicit REST URL.')
  }
  return {
    mode: value.mode,
    token: value.token,
    requireExistingIdentity: value.requireExistingIdentity === true,
    nativeObservedAtFloor: value.nativeObservedAtFloor ?? null,
    keystorePath: value.keystorePath,
    mediaRoot: resolve(value.mediaRoot),
    gatewayUrl,
    restUrl,
    livekitUrl,
    allowInsecure,
    voiceTurnDetection,
    commands: nativeCommandTable(value.commands),
    inboundAttachmentMaxBytes: value.inboundAttachmentMaxBytes,
    outboundAttachmentLimits: Object.freeze({
      maxFiles: value.outboundAttachmentLimits.maxFiles,
      maxFileBytes: value.outboundAttachmentLimits.maxFileBytes,
      maxTotalBytes: value.outboundAttachmentLimits.maxTotalBytes,
    }),
  }
}

function validOutboundAttachmentLimits(limits) {
  return limits != null && typeof limits === 'object'
    && Number.isSafeInteger(limits.maxFiles)
    && limits.maxFiles >= 1 && limits.maxFiles <= MAX_OUTBOUND_ATTACHMENT_FILES
    && Number.isSafeInteger(limits.maxFileBytes) && limits.maxFileBytes >= 1
    && Number.isSafeInteger(limits.maxTotalBytes) && limits.maxTotalBytes >= limits.maxFileBytes
    && limits.maxTotalBytes <= MAX_OUTBOUND_ATTACHMENT_TOTAL_BYTES
}

function validInboundAttachmentLimit(maxBytes) {
  return Number.isSafeInteger(maxBytes) && maxBytes >= 1 && maxBytes <= MAX_INBOUND_ATTACHMENT_LIMIT_BYTES
}

// Install the startup-validated limits; start() and the tests both go through these.
export function configureInboundAttachmentLimit(maxBytes) {
  if (!validInboundAttachmentLimit(maxBytes)) throw new Error('Invalid Cloak inbound attachment limit.')
  inboundAttachmentMaxBytes = maxBytes
}

export function configureOutboundAttachmentLimits(limits) {
  if (!validOutboundAttachmentLimits(limits))
    throw new Error('Invalid Cloak outbound attachment limits.')
  outboundAttachmentLimits = Object.freeze({ maxFiles: limits.maxFiles,
    maxFileBytes: limits.maxFileBytes, maxTotalBytes: limits.maxTotalBytes })
}

function validNativeCommands(commands) {
  if (!Array.isArray(commands) || commands.length > MAX_NATIVE_COMMANDS) return false
  const names = new Set()
  for (const command of commands) {
    if (!command || typeof command !== 'object'
        || typeof command.name !== 'string' || !COMMAND_NAME_PATTERN.test(command.name)
        || names.has(command.name)
        || !validString(command.description, 100) || command.description !== command.description.trim()
        || !['control', 'turn'].includes(command.kind)
        || command.option != null && (typeof command.option !== 'object'
            || typeof command.option.name !== 'string' || !COMMAND_NAME_PATTERN.test(command.option.name)
            || !validString(command.option.description, 100)))
      return false
    names.add(command.name)
  }
  return true
}

// name -> { name, description, kind, option } for the parsers and native registration.
export function nativeCommandTable(commands) {
  return new Map(commands.map((command) => [command.name, Object.freeze({
    name: command.name, description: command.description, kind: command.kind,
    option: command.option == null ? null
      : Object.freeze({ name: command.option.name, description: command.option.description }),
  })]))
}

export function validateSendCommand(command) {
  if (!command || typeof command !== 'object'
      || !validString(command.deliveryId, 100)
      || !validString(command.content, MAX_CONTENT_CHARS)
      || !validString(command.conversationId)
      || !['direct', 'group'].includes(command.conversationKind)
      || command.threadId != null && !validString(command.threadId)
      || command.replyTo != null && (!validString(command.replyTo?.messageId)
          || !validString(command.replyTo?.userId)
          || !validString(command.replyTo?.occurredAt, 100)
          || !Number.isFinite(Date.parse(command.replyTo.occurredAt)))
      || !Array.isArray(command.mentions) || command.mentions.length > 100
      || command.mentions.some((mention) => mention?.kind !== 'user'
          || !validString(mention.nativeId))
      || !validOutboundAttachments(command.attachments)
      || !validSkippedAttachments(command.skippedAttachments)) {
    throw new Error('Invalid Cloak send command.')
  }
  validatePresentation(command.presentation)
  if (command.conversationKind === 'direct') {
    if (!validString(command.targetUserId) || command.scopeId != null
        || command.groupId != null || command.threadId != null)
      throw new Error('Invalid direct Cloak delivery target.')
  } else if (!validString(command.scopeId) || command.targetUserId != null
      || command.groupId != null && !validString(command.groupId)) {
    throw new Error('Invalid group Cloak delivery target.')
  }
  return command
}

function validOutboundAttachments(attachments) {
  if (attachments == null) return true
  if (!Array.isArray(attachments)) return false
  if (attachments.length === 0) return true
  // Core partitions by these same limits; anything over them is a protocol violation.
  const limits = outboundAttachmentLimits
  if (limits == null || attachments.length > limits.maxFiles) return false
  let total = 0
  for (const attachment of attachments) {
    if (!attachment
        || !validString(attachment.path, 4_096)
        || !validString(attachment.fileName, 255)
        || !['file', 'image', 'video', 'audio'].includes(attachment.kind)
        || attachment.mediaType != null && !validString(attachment.mediaType, 200)
        || !Number.isSafeInteger(attachment.byteLength)
        || attachment.byteLength < 0 || attachment.byteLength > limits.maxFileBytes
        || attachment.leading != null && typeof attachment.leading !== 'boolean')
      return false
    total += attachment.byteLength
  }
  return total <= limits.maxTotalBytes
}

function validSkippedAttachments(skipped) {
  return skipped == null || Array.isArray(skipped)
    && skipped.length <= MAX_OUTBOUND_ATTACHMENT_FILES
    && skipped.every((attachment) => attachment != null && typeof attachment === 'object'
      && validString(attachment.fileName, 255)
      && Number.isSafeInteger(attachment.byteLength) && attachment.byteLength >= 0
      && SKIPPED_ATTACHMENT_REASONS.has(attachment.reason))
}

function formatAttachmentBytes(bytes) {
  const mebibytes = bytes / (1024 * 1024)
  if (mebibytes >= 1) return `${mebibytes.toFixed(1).replace(/\.0$/, '')} MiB`
  return bytes < 1024 ? `${bytes} B` : `${Math.ceil(bytes / 1024)} KiB`
}

function skippedAttachmentReason(attachment, limits) {
  switch (attachment.reason) {
    case 'file_size': return `larger than Cloak's ${formatAttachmentBytes(limits.maxFileBytes)} per-file limit`
    case 'total_size': return `would pass Cloak's ${formatAttachmentBytes(limits.maxTotalBytes)} per-message limit`
    case 'file_count': return `over Cloak's ${limits.maxFiles}-file per-message limit`
    default: return attachment.errorCode
      ? `Cloak refused the upload (${attachment.errorCode})` : 'Cloak refused the upload as too large'
  }
}

// The visible record of every file a delivery left out, appended to the text it carries.
export function withSkippedAttachmentNote(content, skipped, limits = outboundAttachmentLimits) {
  if (skipped.length === 0) return content
  const lines = skipped.map((attachment) =>
    `- ${attachment.fileName} (${formatAttachmentBytes(attachment.byteLength)}): ${skippedAttachmentReason(attachment, limits)}`)
  const noun = skipped.length === 1 ? 'file was' : 'files were'
  return `${content}\n\n[${skipped.length} ${noun} not attached:\n${lines.join('\n')}]`
}

// SDK 0.7.1 uploads every file over REST before the message send starts and deletes its earlier
// uploads when one fails, so a 413 from sendFiles proves no message was sent. The per-file and
// storage limits are the bot owner's Cloak tier, which no API states in advance.
function uploadRefusedAsTooLarge(reason) {
  return reason instanceof CloakRestError && reason.status === 413
}

export function messageMutationEnvelope(event, kind, observationId = randomUUID()) {
  if (!event || !['edit', 'delete'].includes(kind)
      || !validString(event.messageId)
      || event.serverId != null && !validString(event.serverId)
      || !validString(event.channelId)
      || !validString(observationId, 100)
      || kind === 'edit' && typeof event.content !== 'string')
    throw inboundError('Cloak did not provide a valid message mutation.')
  let content = null
  let attachments = []
  if (kind === 'edit') {
    attachments = inboundAttachments({ content: event.content })
    content = attachmentMessageContent(event.content, attachments)
    if (!validString(content, MAX_INBOUND_CONTENT_CHARS))
      throw inboundError('Cloak message edit is empty, undecryptable, or too large.')
  }
  // Cloak does not expose a native edit revision. A content-only key would
  // incorrectly suppress a legitimate B -> C -> B edit, so each live edit
  // observation gets an identity while deletes remain naturally idempotent.
  const fingerprint = createHash('sha256').update(JSON.stringify([
    kind, event.messageId, event.serverId, event.channelId, content,
    kind === 'edit' ? observationId : 'deleted',
  ]), 'utf8').digest('hex')
  return {
    type: 'message_mutation',
    eventKey: `message_${kind}:${fingerprint}`,
    kind,
    messageId: event.messageId,
    scopeId: event.serverId,
    conversationId: event.channelId,
    content,
    attachments,
  }
}

export function validateAttachmentCommand(command) {
  if (!command || typeof command !== 'object'
      || typeof command.operationId !== 'string'
      || !/^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i
        .test(command.operationId)
      || !validString(command.nativeId)
      || command.scopeId != null && !validString(command.scopeId)) {
    throw new Error('Invalid Cloak attachment command.')
  }
  return command
}

export function validateTypingCommand(command) {
  const direct = command?.conversationKind === 'direct'
  if (!command || typeof command !== 'object'
      || !validString(command.indicatorId, 100)
      || command.stateId != null && !validString(command.stateId, 100)
      || (direct ? command.scopeId != null || !validString(command.targetUserId)
        || command.threadId != null || command.groupId != null : !validString(command.scopeId))
      || command.conversationKind != null && !['direct', 'group'].includes(command.conversationKind)
      || !validString(command.conversationId)
      || command.threadId != null && !validString(command.threadId)
      || command.groupId != null && !validString(command.groupId)
      || typeof command.isTyping !== 'boolean') {
    throw new Error('Invalid Cloak typing command.')
  }
  return command
}

export function validateChannelResolveCommand(command) {
  if (!command || typeof command !== 'object'
      || !validString(command.operationId, 100)
      || !validString(command.scopeId)
      || !validString(command.conversationId)
      || command.threadId != null && !validString(command.threadId)) {
    throw new Error('Invalid Cloak channel-resolution command.')
  }
  return command
}

export function validateForumTargetsCommand(command) {
  if (!command || typeof command !== 'object' || !Array.isArray(command.targets)
      || command.targets.length > MAX_FORUM_TARGETS) {
    throw new Error('Invalid Cloak forum-target command.')
  }
  const keys = new Set()
  for (const target of command.targets) {
    if (!target || typeof target !== 'object' || !validString(target.scopeId)
        || !validString(target.conversationId)) {
      throw new Error('Invalid Cloak forum target.')
    }
    const key = JSON.stringify([target.scopeId, target.conversationId])
    if (keys.has(key)) throw new Error('Duplicate Cloak forum target.')
    keys.add(key)
  }
  return command
}

export function reconcileForumTargets(
  forumTargets, command, configuredAt = Date.now(),
) {
  if (!(forumTargets instanceof Map) || !Number.isFinite(configuredAt))
    throw new Error('Invalid Cloak forum target state.')
  validateForumTargetsCommand(command)
  const desired = new Set(command.targets.map(
    (target) => forumParentKey(target.scopeId, target.conversationId)))
  for (const key of forumTargets.keys())
    if (!desired.has(key)) forumTargets.delete(key)
  for (const target of command.targets) {
    const key = forumParentKey(target.scopeId, target.conversationId)
    if (!forumTargets.has(key)) {
      forumTargets.set(key, {
        ...target, scanFloor: configuredAt,
        postCursors: new Map(), starterIds: new Set(), reported: false, lastError: null,
      })
    }
  }
  return desired
}

export function createForumPollingRuntime(poll, hasTargets, {
  intervalMs = FORUM_POLL_INTERVAL_MS,
  setTimer = (operation, delay) => globalThis.setTimeout(operation, delay),
  clearTimer = (timer) => globalThis.clearTimeout(timer),
  onError = (reason) => emit({ type: 'error', error: safeError(reason) }),
} = {}) {
  if (typeof poll !== 'function' || typeof hasTargets !== 'function'
      || !Number.isSafeInteger(intervalMs) || intervalMs < 1
      || typeof setTimer !== 'function' || typeof clearTimer !== 'function'
      || typeof onError !== 'function') {
    throw new Error('Invalid Cloak forum polling runtime.')
  }
  let stopped = false
  let hasInitialReady = false
  let connected = false
  let generation = 0
  let timer = null
  let running = null
  let pollRequested = false

  const cancelTimer = () => {
    if (timer !== null) clearTimer(timer)
    timer = null
  }
  const schedule = (delay = intervalMs) => {
    if (stopped || !connected || timer !== null || !hasTargets()) return false
    if (running !== null) {
      pollRequested = true
      return false
    }
    timer = setTimer(() => {
      timer = null
      if (stopped || !connected || !hasTargets()) return
      const observedGeneration = generation
      const isCurrent = () => !stopped && connected
        && generation === observedGeneration
      let task
      task = Promise.resolve().then(() => poll(isCurrent))
        .catch((reason) => { if (isCurrent()) onError(reason) })
        .finally(() => {
          const wasCurrent = isCurrent()
          if (running === task) running = null
          if (stopped || !connected) return
          if (pollRequested) {
            pollRequested = false
            schedule(0)
          } else if (wasCurrent) schedule()
        })
      running = task
    }, delay)
    timer?.unref?.()
    return true
  }
  const reset = () => {
    generation++
    pollRequested = false
    cancelTimer()
  }

  return {
    configurationChanged() {
      if (stopped) return false
      reset()
      schedule(0)
      return true
    },
    initialReady() {
      if (stopped || hasInitialReady) return false
      hasInitialReady = true
      connected = true
      reset()
      schedule(0)
      return true
    },
    disconnected() {
      if (stopped || !hasInitialReady || !connected) return false
      connected = false
      reset()
      return true
    },
    reconnected() {
      if (stopped || !hasInitialReady) return false
      connected = true
      reset()
      schedule(0)
      return true
    },
    stop() {
      stopped = true
      connected = false
      reset()
    },
    async settled() {
      if (running !== null) await running
    },
  }
}

export function validateBindingTargetsCommand(command) {
  if (!command || typeof command !== 'object' || command.type !== 'binding_targets'
      || !Array.isArray(command.targets)
      || command.targets.length > MAX_BINDING_TARGETS) {
    throw new Error('Invalid Cloak binding-target command.')
  }
  const keys = new Set()
  for (const target of command.targets) {
    if (!target || typeof target !== 'object'
        || !['group', 'direct'].includes(target.conversationKind)
        || !['single', 'subconversation'].includes(target.routingMode)
        || !['text', 'voice'].includes(target.channelMode)
        || !validString(target.conversationId)
        || target.threadId !== null && !validString(target.threadId)
        || target.conversationKind === 'group' && !validString(target.scopeId)
        || target.conversationKind === 'direct' && target.scopeId !== null
        || target.conversationKind === 'direct'
          && (target.threadId !== null || target.routingMode !== 'single'
            || target.channelMode !== 'text')
        || target.routingMode === 'subconversation'
          && (target.conversationKind !== 'group' || target.threadId !== null
            || target.channelMode !== 'text')
        || target.channelMode === 'voice'
          && (target.conversationKind !== 'group' || target.threadId !== null
            || target.routingMode !== 'single')) {
      throw new Error('Invalid Cloak binding target.')
    }
    const key = JSON.stringify([
      target.scopeId === null ? null : normalizedCloakId(target.scopeId),
      normalizedCloakId(target.conversationId),
      target.threadId === null ? null : normalizedCloakId(target.threadId),
    ])
    if (keys.has(key)) throw new Error('Duplicate Cloak binding target.')
    keys.add(key)
  }
  return command
}

function bindingObservation(target, available, reason = null) {
  return {
    scopeId: target.scopeId,
    conversationId: target.conversationId,
    threadId: target.threadId,
    available,
    reason: available ? null : reason,
  }
}

function expectedChannelType(target) {
  if (target.channelMode === 'voice') return ChannelType.VOICE
  if (target.routingMode === 'subconversation') return ChannelType.FORUM
  return ChannelType.TEXT
}

function bindingThreadKey(parentChannelId, threadId) {
  return JSON.stringify([
    normalizedCloakId(parentChannelId), normalizedCloakId(threadId),
  ])
}

export async function inspectBindingThreads(activeClient, scopeId, targets, pageBudget) {
  const results = new Map()
  if (targets.length === 0) return results
  if (typeof activeClient.fetchThreads !== 'function')
    throw new Error('Cloak thread visibility is unavailable.')
  if (!pageBudget || !Number.isSafeInteger(pageBudget.remaining)
      || pageBudget.remaining < 0
      || pageBudget.allowance != null
        && (!Number.isSafeInteger(pageBudget.allowance) || pageBudget.allowance < 0)) {
    throw new Error('Invalid Cloak binding thread-discovery budget.')
  }
  const parents = new Map()
  for (const target of targets) {
    const parentKey = normalizedCloakId(target.conversationId)
    let state = parents.get(parentKey)
    if (!state) {
      state = {
        parentChannelId: target.conversationId,
        threadIds: new Map(), before: undefined,
        pager: createActivityPager((thread) => thread?.threadId, 'thread discovery'),
      }
      parents.set(parentKey, state)
    }
    state.threadIds.set(normalizedCloakId(target.threadId), target.threadId)
  }
  const pending = [...parents.values()]
  let allowance = Math.min(
    pageBudget.remaining, pageBudget.allowance ?? pageBudget.remaining)
  while (pending.length > 0 && pageBudget.remaining > 0 && allowance > 0) {
    const state = pending.shift()
    pageBudget.remaining--
    allowance--
    const page = await activeClient.fetchThreads(scopeId, state.parentChannelId, {
      sort: 'activity', includeArchived: true, limit: 50,
      ...(state.before === undefined ? {} : { before: state.before }),
    })
    if (!page || !Array.isArray(page.threads) || page.threads.length > 50
        || typeof page.hasMore !== 'boolean')
      throw new Error('Cloak returned an invalid thread page.')
    for (const thread of page.threads) {
      if (!validString(thread?.threadId)) continue
      const normalizedThreadId = normalizedCloakId(thread?.threadId)
      if (!state.threadIds.has(normalizedThreadId)) continue
      if (!validString(thread.serverId) || !validString(thread.parentChannelId)
          || normalizedCloakId(thread.serverId) !== normalizedCloakId(scopeId)
          || normalizedCloakId(thread.parentChannelId)
            !== normalizedCloakId(state.parentChannelId)) {
        throw new Error('Cloak returned a thread under the wrong parent channel.')
      }
      results.set(bindingThreadKey(
        state.parentChannelId, state.threadIds.get(normalizedThreadId)), true)
      state.threadIds.delete(normalizedThreadId)
    }
    if (state.threadIds.size === 0) continue
    if (!page.hasMore) {
      for (const threadId of state.threadIds.values())
        results.set(bindingThreadKey(state.parentChannelId, threadId), false)
      continue
    }
    state.before = state.pager.next(page.threads)
    pending.push(state)
  }
  return results
}

export async function inspectBindingScope(
  activeClient, scopeId, targets,
  threadPageBudget = { remaining: MAX_BINDING_THREAD_DISCOVERY_PAGES },
) {
  if (!activeClient || typeof activeClient.fetchChannels !== 'function'
      || !validString(scopeId) || !Array.isArray(targets)
      || targets.length > MAX_BINDING_TARGETS
      || !threadPageBudget || !Number.isSafeInteger(threadPageBudget.remaining)
      || threadPageBudget.remaining < 0
      || threadPageBudget.allowance != null
        && (!Number.isSafeInteger(threadPageBudget.allowance)
          || threadPageBudget.allowance < 0)
      || targets.some((target) => normalizedCloakId(target?.scopeId)
          !== normalizedCloakId(scopeId)
        || target.conversationKind !== 'group')) {
    throw new Error('Invalid Cloak binding visibility probe.')
  }
  const channels = await activeClient.fetchChannels(scopeId)
  if (!Array.isArray(channels))
    throw new Error('Cloak returned invalid channel metadata.')
  const channelById = new Map()
  for (const channel of channels) {
    if (!validString(channel?.id) || !Number.isSafeInteger(channel.type))
      throw new Error('Cloak returned invalid channel metadata.')
    const id = normalizedCloakId(channel.id)
    if (channelById.has(id))
      throw new Error('Cloak returned duplicate channel metadata.')
    channelById.set(id, channel)
  }
  const fixedThreadVisibility = await inspectBindingThreads(
    activeClient, scopeId, targets.filter((target) => {
      if (target.threadId === null) return false
      const channel = channelById.get(normalizedCloakId(target.conversationId))
      return channel !== undefined
        && channel.type === expectedChannelType(target)
    }), threadPageBudget)
  const observations = []
  for (const target of targets) {
    const channel = channelById.get(normalizedCloakId(target.conversationId))
    if (!channel) {
      observations.push(bindingObservation(
        target, false, 'conversation_unavailable'))
      continue
    }
    if (channel.type !== expectedChannelType(target)) {
      observations.push(bindingObservation(
        target, false, 'conversation_type_mismatch'))
      continue
    }
    if (target.threadId !== null) {
      const available = fixedThreadVisibility.get(bindingThreadKey(
        target.conversationId, target.threadId))
      if (available !== true) {
        observations.push(bindingObservation(target, false,
          available === false ? 'subconversation_unavailable' : 'visibility_unknown'))
        continue
      }
    }
    observations.push(bindingObservation(target, true))
  }
  return observations
}

export function selectDisconnectRecoveryMessages(messages, from, through) {
  if (!Array.isArray(messages) || !Number.isFinite(from)
      || !Number.isFinite(through) || from > through) {
    throw new Error('Invalid Cloak disconnect recovery window.')
  }
  const seen = new Set()
  return messages.filter((message) => {
    const at = message?.createdAt instanceof Date
      ? message.createdAt.getTime() : NaN
    if (!validString(message?.messageId) || seen.has(message.messageId)
        || !Number.isFinite(at) || at < from || at > through) return false
    seen.add(message.messageId)
    return true
  }).sort((left, right) => left.createdAt - right.createdAt)
}

export async function recoverDisconnectWindow(
  activeClient, targets, disconnectedAt, reconnectedAt, ingest,
  shouldContinue = () => true,
) {
  if (!activeClient || typeof activeClient.fetchMessages !== 'function'
      || !Array.isArray(targets) || typeof ingest !== 'function'
      || typeof shouldContinue !== 'function' || !Number.isFinite(disconnectedAt)
      || !Number.isFinite(reconnectedAt) || disconnectedAt > reconnectedAt) {
    throw new Error('Invalid Cloak disconnect recovery request.')
  }
  const eligible = targets.filter((target) => target.channelMode === 'text'
    && target.routingMode === 'single')
  if (!shouldContinue()) return null
  if (eligible.length === 0)
    return { complete: true, recovered: 0, warning: null }
  const windowStart = Math.max(
    disconnectedAt, reconnectedAt - MAX_DISCONNECT_RECOVERY_MS)
  const warnings = []
  if (windowStart !== disconnectedAt) warnings.push(
    'Cloak disconnect recovery was limited to the most recent hour; older messages may have been missed.')
  let recovered = 0
  let pages = 0
  let failedTargets = 0
  let firstFailure = null
  let stalledTargets = 0
  // Each target's history cursor, as a forum post's: one wire page per read, so a millisecond that a page boundary
  // splits is read to its end, once.
  const pending = eligible.map((target) => ({
    target, cursor: historyCursor(windowStart - 1),
  }))
  while (pending.length > 0 && pages < MAX_DISCONNECT_RECOVERY_PAGES) {
    if (!shouldContinue()) return null
    const state = pending.shift()
    const { target } = state
    pages++
    try {
      const page = await readHistoryPage(activeClient, target, state.cursor,
        target.threadId === null ? {} : { threadId: target.threadId }, 'disconnect recovery history')
      if (!shouldContinue()) return null
      for (const message of selectDisconnectRecoveryMessages(
        page.messages, windowStart, reconnectedAt)) {
        if (ingest(message, true)) recovered++
      }
      // A millisecond with a whole page of rows cannot be passed: it fails closed, as an incomplete recovery.
      if (page.stalled) stalledTargets++
      else if (!page.complete && page.cursor.at <= reconnectedAt)
        pending.push({ target, cursor: page.cursor })
    } catch (reason) {
      failedTargets++
      firstFailure ??= safeError(reason).slice(0, 200)
    }
  }
  if (!shouldContinue()) return null
  if (failedTargets > 0) warnings.push(
    `Cloak disconnect recovery could not read ${failedTargets} configured target(s); `
      + `messages may have been missed. First failure: ${firstFailure}`)
  if (stalledTargets > 0) warnings.push(
    `Cloak disconnect recovery could not advance ${stalledTargets} configured target cursor(s); messages may have been missed.`)
  if (pending.length > 0) warnings.push(
    'Cloak disconnect recovery reached the account-wide limit of 40 history pages/1,000 rows; messages may remain.')
  const complete = warnings.length === 0
  return {
    complete, recovered,
    warning: complete ? null : warnings.join(' ').slice(0, 1_000),
  }
}

export function createBindingRuntime(activeClient, {
  emitEvent = emit,
  emitError = (reason) => emit({ type: 'error', error: safeError(reason) }),
  ingest = () => false,
  now = () => Date.now(),
  setTimer = (operation, delay) => globalThis.setTimeout(operation, delay),
  clearTimer = (timer) => globalThis.clearTimeout(timer),
} = {}) {
  if (!activeClient || typeof emitEvent !== 'function'
      || typeof emitError !== 'function' || typeof ingest !== 'function'
      || typeof now !== 'function' || typeof setTimer !== 'function'
      || typeof clearTimer !== 'function') {
    throw new Error('Invalid Cloak binding runtime.')
  }
  let targets = []
  let signature = null
  let stopped = false
  let hasInitialReady = false
  let connected = false
  let openWindow = null
  let pendingWindow = null
  let activeWindow = null
  let replayCoversOpenWindow = false
  let recoveryGeneration = 0
  let recoveryTask = null
  const permissionVerdicts = new Map()
  const dirtyScopes = new Set()
  const unresolvedScopes = new Set()
  const probingScopes = new Set()
  const scopeGenerations = new Map()
  let retryAttempt = 0
  let retryTimer = null
  let visibilityGeneration = 0
  let reconcileChain = Promise.resolve()
  let reconcileQueued = false

  const groupTargets = (scopeId) => targets.filter((target) =>
    target.conversationKind === 'group'
      && normalizedCloakId(target.scopeId) === normalizedCloakId(scopeId))
  const allScopes = () => [...targets.reduce((scopes, target) => {
    if (target.conversationKind === 'group')
      scopes.set(normalizedCloakId(target.scopeId), target.scopeId)
    return scopes
  }, new Map()).values()]
  const configuredScope = (normalizedScopeId) => allScopes().find(
    (scopeId) => normalizedCloakId(scopeId) === normalizedScopeId) ?? null
  const scopeIsDirty = (normalizedScopeId) => [...dirtyScopes].some(
    (scopeId) => normalizedCloakId(scopeId) === normalizedScopeId)
  const clearRetryTimer = () => {
    if (retryTimer !== null) clearTimer(retryTimer)
    retryTimer = null
  }
  let queueReconcile
  const runRetryWave = () => {
    if (stopped || !connected
        || retryAttempt >= BINDING_VISIBILITY_RETRY_DELAYS_MS.length) return false
    const ready = allScopes().filter((scopeId) =>
      unresolvedScopes.has(normalizedCloakId(scopeId)))
    if (ready.length === 0) return false
    retryAttempt++
    queueReconcile(ready)
    return true
  }
  const scheduleRetry = () => {
    if (stopped || !connected || unresolvedScopes.size === 0
        || retryAttempt >= BINDING_VISIBILITY_RETRY_DELAYS_MS.length
        || retryTimer !== null || reconcileQueued || dirtyScopes.size > 0
        || probingScopes.size > 0) return false
    const delay = BINDING_VISIBILITY_RETRY_DELAYS_MS[retryAttempt]
    retryTimer = setTimer(() => {
      retryTimer = null
      runRetryWave()
    }, delay)
    retryTimer?.unref?.()
    return true
  }
  const establishRetryEpoch = () => {
    retryAttempt = 0
    clearRetryTimer()
  }
  const finishReconcile = (scopeId, observations) => {
    const normalizedScopeId = normalizedCloakId(scopeId)
    if (observations.some(
      (observation) => observation.reason === 'visibility_unknown')) {
      unresolvedScopes.add(normalizedScopeId)
      return
    }
    unresolvedScopes.delete(normalizedScopeId)
    if (unresolvedScopes.size === 0) clearRetryTimer()
  }
  const retryNow = (scopeId) => {
    const normalizedScopeId = normalizedCloakId(scopeId)
    if (stopped || !connected || !unresolvedScopes.has(normalizedScopeId)
        || retryAttempt >= BINDING_VISIBILITY_RETRY_DELAYS_MS.length
        || probingScopes.size > 0
        || [...unresolvedScopes].some(scopeIsDirty)) return false
    clearRetryTimer()
    return runRetryWave()
  }
  queueReconcile = (scopeIds) => {
    if (stopped || !connected) return reconcileChain
    for (const scopeId of scopeIds)
      if (groupTargets(scopeId).length > 0) dirtyScopes.add(scopeId)
    if (reconcileQueued) return reconcileChain
    reconcileQueued = true
    reconcileChain = reconcileChain.then(async () => {
      let threadPagesRemaining = MAX_BINDING_THREAD_DISCOVERY_PAGES
      while (!stopped && connected && dirtyScopes.size > 0) {
        const scopes = [...dirtyScopes]
        dirtyScopes.clear()
        const fixedParentCounts = scopes.map((scopeId) => new Set(
          groupTargets(scopeId)
            .filter((target) => target.threadId !== null)
            .map((target) => normalizedCloakId(target.conversationId))).size)
        for (let scopeIndex = 0; scopeIndex < scopes.length; scopeIndex++) {
          // A stop or disconnect discards whatever the rest of the batch would observe; reconnecting
          // probes again.
          if (stopped || !connected) break
          const scopeId = scopes[scopeIndex]
          const normalizedScopeId = normalizedCloakId(scopeId)
          const generation = visibilityGeneration
          const scopeGeneration = scopeGenerations.get(normalizedScopeId) ?? 0
          const scopeTargets = groupTargets(scopeId).map((target) => ({ ...target }))
          const remainingParents = fixedParentCounts.slice(scopeIndex)
            .reduce((total, count) => total + count, 0)
          const sharedExtra = Math.max(
            0, threadPagesRemaining - remainingParents)
          const threadPageBudget = {
            remaining: threadPagesRemaining,
            allowance: fixedParentCounts[scopeIndex] + Math.ceil(
              sharedExtra / (scopes.length - scopeIndex)),
          }
          probingScopes.add(normalizedScopeId)
          try {
            const observations = await inspectBindingScope(
              activeClient, scopeId, scopeTargets, threadPageBudget)
            if (!stopped && connected && generation === visibilityGeneration
                && scopeGeneration === (scopeGenerations.get(normalizedScopeId) ?? 0)
                && observations.length > 0) {
              emitEvent({
                type: 'binding_visibility', observations,
                observedAt: new Date(nextNativeObservedAt(now())).toISOString(),
              })
              finishReconcile(scopeId, observations)
            }
          } catch (reason) {
            if (stopped || !connected || generation !== visibilityGeneration
                || scopeGeneration !== (scopeGenerations.get(normalizedScopeId) ?? 0))
              continue
            try {
              if (scopeTargets.length === 0)
                throw new Error('No configured targets remain for this scope.')
              const observations = scopeTargets.map((target) =>
                bindingObservation(target, false, 'visibility_unknown'))
              emitEvent({
                type: 'binding_visibility',
                observations,
                observedAt: new Date(nextNativeObservedAt(now())).toISOString(),
              })
              finishReconcile(scopeId, observations)
            } catch (structuredReason) {
              emitError(
                `Cloak binding visibility probe failed for ${scopeId}: ${safeError(reason)}; `
                + `the structured visibility warning also failed: ${safeError(structuredReason)}`)
            }
          } finally {
            probingScopes.delete(normalizedScopeId)
          }
          threadPagesRemaining = threadPageBudget.remaining
        }
      }
    }).finally(() => {
      reconcileQueued = false
      if (!stopped && connected && dirtyScopes.size > 0) queueReconcile([])
      scheduleRetry()
    })
    return reconcileChain
  }
  const mergeWindows = (...windows) => {
    const present = windows.filter(Boolean)
    return present.length === 0 ? null : {
      from: Math.min(...present.map((window) => window.from)),
      through: Math.max(...present.map((window) => window.through)),
    }
  }
  const pumpRecovery = () => {
    if (stopped || !connected || recoveryTask !== null || pendingWindow === null)
      return recoveryTask
    const window = pendingWindow
    pendingWindow = null
    activeWindow = window
    const generation = recoveryGeneration
    const recoveryTargets = targets.map((target) => ({ ...target }))
    const canContinue = () => !stopped && connected
      && recoveryGeneration === generation && activeWindow === window
    let task
    task = (async () => {
      const result = await recoverDisconnectWindow(
        activeClient, recoveryTargets, window.from, window.through,
        (...args) => canContinue() && ingest(...args), canContinue)
      if (result === null || !canContinue()) return
      emitEvent({
        type: 'disconnect_recovery', complete: result.complete,
        recoveredCount: result.recovered, warning: result.warning,
      })
    })().catch((reason) => {
      if (canContinue())
        emitError(`Cloak disconnect recovery manager failed: ${safeError(reason)}`)
    }).finally(() => {
      if (activeWindow === window) activeWindow = null
      if (recoveryTask === task) recoveryTask = null
      pumpRecovery()
    })
    recoveryTask = task
    return task
  }

  return {
    configure(command) {
      validateBindingTargetsCommand(command)
      const nextSignature = JSON.stringify(command.targets)
      if (nextSignature === signature) return false
      signature = nextSignature
      targets = command.targets.map((target) => ({ ...target }))
      visibilityGeneration++
      dirtyScopes.clear()
      const configured = new Set(allScopes().map(normalizedCloakId))
      for (const normalizedScopeId of unresolvedScopes)
        if (!configured.has(normalizedScopeId)) unresolvedScopes.delete(normalizedScopeId)
      for (const [normalizedScopeId, verdict] of permissionVerdicts)
        if (!configured.has(normalizedScopeId)) {
          if (verdict.visibleChannelsKnown) verdict.signature = null
          else permissionVerdicts.delete(normalizedScopeId)
        }
      for (const normalizedScopeId of scopeGenerations.keys())
        if (!configured.has(normalizedScopeId)) scopeGenerations.delete(normalizedScopeId)
      recoveryGeneration++
      if (connected && activeWindow !== null)
        pendingWindow = mergeWindows(pendingWindow, activeWindow)
      if (connected) establishRetryEpoch()
      queueReconcile(allScopes())
      pumpRecovery()
      return true
    },
    initialReady() {
      if (stopped || hasInitialReady) return false
      hasInitialReady = true
      connected = true
      visibilityGeneration++
      establishRetryEpoch()
      queueReconcile(allScopes())
      return true
    },
    permissionVerdict(scopeId, verdictSignature = null, visibleChannelsKnown = false) {
      if (!validString(scopeId)) return false
      const normalized = normalizedCloakId(scopeId)
      if (verdictSignature !== null && !validString(verdictSignature, 10_000))
        return false
      const previous = permissionVerdicts.get(normalized)
      const sameVerdict = verdictSignature !== null
        && previous?.signature === verdictSignature
      if (sameVerdict) {
        const scopeId = configuredScope(normalized)
        return scopeId === null ? false : retryNow(scopeId)
      }
      const matchingScopes = allScopes().filter(
        (candidate) => normalizedCloakId(candidate) === normalized)
      if (matchingScopes.length === 0) {
        if (visibleChannelsKnown || previous?.visibleChannelsKnown)
          permissionVerdicts.set(normalized, { signature: null, visibleChannelsKnown: true })
        return false
      }
      permissionVerdicts.set(normalized, { signature: verdictSignature,
        visibleChannelsKnown: visibleChannelsKnown || previous?.visibleChannelsKnown === true })
      establishRetryEpoch()
      scopeGenerations.set(normalized, (scopeGenerations.get(normalized) ?? 0) + 1)
      queueReconcile(matchingScopes)
      return true
    },
    hasChannelVisibilityVerdict(scopeId) {
      return permissionVerdicts.get(normalizedCloakId(scopeId))?.visibleChannelsKnown === true
    },
    forgetScopePermissions(scopeId) {
      // A watched-list deletion may leave SDK catalogs intact. A known-empty
      // catalog ends only when the SDK actually retires this server authority.
      if (activeClient.permissions(scopeId) != null || activeClient.visibleChannelIds(scopeId).length !== 0) return false
      return permissionVerdicts.delete(normalizedCloakId(scopeId))
    },
    mediaCommandChannelMode(command) {
      if (stopped || !connected) return null
      const matching = targets.filter(target => target.conversationKind === 'group'
        && normalizedCloakId(target.scopeId) === normalizedCloakId(command.scopeId)
        && normalizedCloakId(target.conversationId) === normalizedCloakId(command.conversationId))
      // Media requests identify the parent channel, not a thread. A voice
      // target is always unthreaded; every thread target is text by validation.
      return (matching.find(target => target.threadId === null) ?? matching[0])?.channelMode ?? null
    },
    threadRecoveryAllowed(thread) {
      if (stopped || !connected) return false
      return targets.some(target => target.conversationKind === 'group' && target.channelMode === 'text'
        && normalizedCloakId(target.scopeId) === normalizedCloakId(thread.serverId)
        && normalizedCloakId(target.conversationId) === normalizedCloakId(thread.parentChannelId)
        && (target.routingMode === 'subconversation'
          || target.threadId !== null && normalizedCloakId(target.threadId) === normalizedCloakId(thread.threadId)))
    },
    refreshScope(scopeId, conversationId = null, threadId = null) {
      if (!validString(scopeId)
          || conversationId !== null && !validString(conversationId)
          || threadId !== null && !validString(threadId)) return false
      const normalizedScope = normalizedCloakId(scopeId)
      const matching = targets.filter((target) =>
        target.conversationKind === 'group'
        && normalizedCloakId(target.scopeId) === normalizedScope
        && (conversationId === null
          || normalizedCloakId(target.conversationId)
            === normalizedCloakId(conversationId))
        && (threadId === null
          || normalizedCloakId(target.threadId) === normalizedCloakId(threadId)))
      if (matching.length === 0) return false
      const matchingScopes = [...new Set(matching.map((target) => target.scopeId))]
      for (const matchingScope of matchingScopes) {
        const normalized = normalizedCloakId(matchingScope)
        scopeGenerations.set(normalized, (scopeGenerations.get(normalized) ?? 0) + 1)
      }
      establishRetryEpoch()
      queueReconcile(matchingScopes)
      return true
    },
    disconnected(at = now()) {
      if (stopped || !hasInitialReady || !Number.isFinite(at)) return false
      recoveryGeneration++
      visibilityGeneration++
      connected = false
      // A successful SDK resume covers this socket's gap, not an older
      // interrupted backfill that was merged into it.
      replayCoversOpenWindow = openWindow === null && pendingWindow === null && activeWindow === null
      openWindow = mergeWindows(
        openWindow, pendingWindow, activeWindow, { from: at, through: at })
      pendingWindow = null
      // SDK permission/visibility catalogs survive reconnect. Reset probe
      // signatures, while retaining whether its empty catalog is authoritative.
      for (const [scopeId, verdict] of permissionVerdicts) {
        if (verdict.visibleChannelsKnown) verdict.signature = null
        else permissionVerdicts.delete(scopeId)
      }
      dirtyScopes.clear()
      retryAttempt = 0
      clearRetryTimer()
      return true
    },
    reconnected(at = now(), resumed = false) {
      if (stopped || !hasInitialReady || !Number.isFinite(at)) return false
      visibilityGeneration++
      connected = true
      establishRetryEpoch()
      queueReconcile(allScopes())
      if (openWindow !== null && !(resumed === true && replayCoversOpenWindow)) {
        pendingWindow = mergeWindows(pendingWindow, {
          from: openWindow.from, through: Math.max(openWindow.through, at),
        })
      }
      openWindow = null
      replayCoversOpenWindow = false
      pumpRecovery()
      return true
    },
    stop() {
      stopped = true
      connected = false
      recoveryGeneration++
      visibilityGeneration++
      openWindow = null
      pendingWindow = null
      activeWindow = null
      dirtyScopes.clear()
      unresolvedScopes.clear()
      retryAttempt = 0
      clearRetryTimer()
    },
    async settled() {
      while (true) {
        const visibility = reconcileChain
        const recovery = recoveryTask
        await visibility
        if (recovery) await recovery
        if (visibility === reconcileChain && recoveryTask === null) return
      }
    },
  }
}

export function resumeBindingAfterReconnect(runtime, emitEvent = emit, resumed = false) {
  if (runtime != null && typeof runtime.reconnected !== 'function'
      || typeof emitEvent !== 'function') {
    throw new Error('Invalid Cloak reconnect completion target.')
  }
  if (runtime?.reconnected(undefined, resumed) === false) return false
  emitEvent({ type: 'lifecycle', status: 'ready' })
  return true
}

export function handleBindingTargetsCommand(command, runtime, mediaRuntime, onFatal) {
  try {
    if (runtime?.configure(command) !== true) return false
    // configure publishes the new targets synchronously and queues visibility
    // reconciliation. Abort old media owners before yielding to that work;
    // an unchanged polling refresh must leave those owners running.
    mediaRuntime?.cancelAll('Cloak channel bindings changed.')
    return true
  } catch (reason) {
    // The dispatcher's fatal path closes admission and joins media owners.
    onFatal(reason)
    return false
  }
}

export function validateVoiceConfigurationCommand(command) {
  if (!command || typeof command !== 'object'
      || command.type !== 'voice_configuration'
      || command.followUserId !== null && !validString(command.followUserId)
      || command.collectRoomContext !== undefined && typeof command.collectRoomContext !== 'boolean'
      || !Array.isArray(command.targets)
      || command.targets.length > MAX_VOICE_TARGETS) {
    throw new Error('Invalid Cloak voice configuration command.')
  }
  const keys = new Set()
  for (const target of command.targets) {
    if (!target || typeof target !== 'object' || !validString(target.scopeId)
        || !validString(target.conversationId)) {
      throw new Error('Invalid Cloak voice target.')
    }
    const key = voiceFollowTargetKey(target)
    if (keys.has(key)) throw new Error('Duplicate Cloak voice target.')
    keys.add(key)
  }
  return command
}

function normalizedCloakId(value) {
  return String(value).replaceAll('-', '').toLowerCase()
}

export function voiceFollowTargetKey(target) {
  return JSON.stringify([target.scopeId, target.conversationId])
}

export function voiceFollowTargetPresent(activeClient, target, userId) {
  if (!activeClient || typeof activeClient.voiceRoster !== 'function'
      || !target || !validString(target.conversationId) || !validString(userId)) {
    throw new Error('Invalid Cloak voice-follow presence query.')
  }
  const expected = normalizedCloakId(userId)
  const roster = activeClient.voiceRoster(target.conversationId)
  if (!Array.isArray(roster)) throw new Error('Cloak returned an invalid voice roster.')
  return roster.some((participant) => validString(participant?.userId)
    && normalizedCloakId(participant.userId) === expected)
}

export function channelEnvelope(channel) {
  if (!channel || !validString(channel.id) || !validString(channel.name)
      || !validString(channel.groupId)
      || !Number.isSafeInteger(channel.type)) {
    throw new Error('Cloak returned invalid channel metadata.')
  }
  const topology = channel.type === ChannelType.TEXT ? 'text'
    : channel.type === ChannelType.FORUM ? 'forum'
      : channel.type === ChannelType.VOICE ? 'voice' : 'unsupported'
  return {
    id: channel.id,
    name: channel.name,
    groupId: channel.groupId,
    type: channel.type,
    typeName: channelTypeName(channel.type) ?? `UNKNOWN_${channel.type}`,
    topology,
  }
}

export function topologyEnvelope(kind, value, now = Date.now()) {
  if (![
    'scope_available', 'scope_changed', 'scope_unavailable',
    'conversation_available', 'conversation_changed', 'conversation_unavailable',
    'subconversation_available', 'subconversation_changed',
    'subconversation_unavailable', 'group_changed',
  ].includes(kind))
    throw new Error('Invalid Cloak topology event kind.')
  const scopeId = value?.serverId ?? value?.id ?? null
  const conversationId = value?.forumChannelId ?? value?.channelId
    ?? value?.parentChannelId ?? null
  const subconversationId = value?.postId ?? value?.threadId ?? null
  const groupId = value?.groupId ?? null
  if (!validString(scopeId)
      || kind.startsWith('conversation_') && !validString(conversationId)
      || kind.startsWith('subconversation_')
          && (!validString(conversationId) || !validString(subconversationId))
      || kind === 'group_changed' && !validString(groupId))
    throw new Error('Invalid Cloak topology event identity.')
  topologySequence = topologySequence >= Number.MAX_SAFE_INTEGER ? 1 : topologySequence + 1
  const observedAt = nextNativeObservedAt(now)
  return {
    type: 'topology',
    eventKey: `topology:${kind}:${observedAt.toString(36)}:${topologySequence.toString(36)}`,
    kind, scopeId, conversationId, subconversationId, groupId,
    occurredAt: new Date(observedAt).toISOString(),
  }
}

export function refreshBindingAfterTopology(runtime, envelope) {
  if (runtime == null) return false
  if (typeof runtime.refreshScope !== 'function' || !envelope
      || typeof envelope !== 'object' || !validString(envelope.kind)) {
    throw new Error('Invalid Cloak binding topology refresh target.')
  }
  if (['scope_available', 'scope_changed'].includes(envelope.kind))
    return runtime.refreshScope(envelope.scopeId)
  if (['conversation_available', 'conversation_changed', 'conversation_unavailable']
    .includes(envelope.kind)) {
    return runtime.refreshScope(envelope.scopeId, envelope.conversationId)
  }
  if (['subconversation_changed', 'subconversation_unavailable']
    .includes(envelope.kind)) {
    return runtime.refreshScope(
      envelope.scopeId, envelope.conversationId, envelope.subconversationId)
  }
  return false
}

export function validateActivityCommand(command) {
  if (!command || typeof command !== 'object'
      || !validString(command.activityId, 100)
      || !validString(command.conversationId)
      || !['direct', 'group'].includes(command.conversationKind)
      || command.threadId != null && !validString(command.threadId)
      || command.groupId != null && !validString(command.groupId)
      || !validString(command.messageId)
      || !validString(command.userId)
      || command.occurredAt != null && (!validString(command.occurredAt, 100)
          || !Number.isFinite(Date.parse(command.occurredAt)))
      || command.phase != null && !Object.hasOwn(ACTIVITY_PHASE_REACTIONS, command.phase)
      || typeof command.isProviderDelayed !== 'boolean'
      || !Number.isSafeInteger(command.activeSubagentCount)
      || command.activeSubagentCount < 0) {
    throw new Error('Invalid Cloak activity command.')
  }
  if (command.conversationKind === 'direct') {
    if (command.scopeId != null || command.threadId != null || command.groupId != null)
      throw new Error('Invalid direct Cloak activity target.')
  } else if (!validString(command.scopeId)) {
    throw new Error('Invalid group Cloak activity target.')
  }
  return command
}

export function validateVoiceCommand(command) {
  if (!command || typeof command !== 'object'
      || !validString(command.operationId, 100)
      || !['voice_status', 'voice_join', 'voice_leave', 'voice_play', 'voice_stop'].includes(command.type)) {
    throw new Error('Invalid Cloak voice command.')
  }
  if (Object.hasOwn(command, 'refreshRoster')
      && (command.type !== 'voice_status' || typeof command.refreshRoster !== 'boolean'))
    throw new Error('Invalid Cloak voice roster refresh setting.')
  if (Object.hasOwn(command, 'awaitQuiet')
      && (command.type !== 'voice_play' || typeof command.awaitQuiet !== 'boolean'))
    throw new Error('Invalid Cloak voice playback wait setting.')
  if (Object.hasOwn(command, 'firstDeliveryId')
      && (command.type !== 'voice_play' || command.awaitQuiet !== true || typeof command.firstDeliveryId !== 'string'
        || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(command.firstDeliveryId)))
    throw new Error('Invalid Cloak first playback delivery.')
  if (Object.hasOwn(command, 'continues')
      && (command.type !== 'voice_play' || typeof command.continues !== 'boolean'))
    throw new Error('Invalid Cloak voice playback continuation setting.')
  if (command.type === 'voice_join' || command.type === 'voice_leave') {
    // A leave names the room it is for (a binding's): the bot leaves only that room.
    if (!validString(command.scopeId) || !validString(command.conversationId) || command.audioPath != null)
      throw new Error('Invalid Cloak voice target.')
  } else if (command.type === 'voice_play') {
    if (!validString(command.audioPath, 4_096)
        || !validString(command.scopeId) || !validString(command.conversationId))
      throw new Error('Invalid Cloak voice playback command.')
  } else if (command.scopeId != null || command.conversationId != null
      || command.audioPath != null) {
    throw new Error('Unexpected Cloak voice target.')
  }
  return command
}

export async function prepareVoiceStatus(activeClient, command, mediaAttached, attachMedia) {
  const current = activeClient.voiceConnection()
  if (!current) return
  if (!mediaAttached) await attachMedia(current)
  // Playback needs current local readiness, not a network roster. Cold media
  // recovery retains the existing attachment and fresh-roster path.
  if (command.refreshRoster !== false || !mediaAttached)
    await activeClient.refreshVoiceRoster(current.serverId)
}

export function enqueueVoiceStatus(command, hasMedia, handle,
  statusQueue = voiceStatusQueue, mediaQueue = voiceQueue,
  readinessQueue = playbackStatusQueue) {
  const run = () => handle(command)
  if (command.refreshRoster === false) {
    if (!hasMedia()) return mediaQueue.run(run)
    // Only local snapshots occupy this queue. If media disappeared, release
    // the queue before waiting for serialized cold recovery elsewhere.
    return readinessQueue.run(async () => {
      if (!hasMedia()) return false
      await run()
      return true
    }).then((handled) => handled ? undefined : mediaQueue.run(run))
  }
  // A queued readiness read can outlive the media it observed at admission.
  // Recheck before dispatch so cold attachment remains a membership operation.
  return hasMedia()
    ? statusQueue.run(() => hasMedia() ? run() : mediaQueue.run(run))
    : mediaQueue.run(run)
}

export function validateVoicePlaybackTarget(command, connection) {
  if (!connection || connection.serverId !== command.scopeId
      || connection.channelId !== command.conversationId)
    throw new Error('Cloak voice playback target is no longer connected.')
}

export function voiceMediaReadiness(media, receiveError, room) {
  const mediaReady = media !== null && receiveError === null && room?.mediaConnected === true
  const canListen = mediaReady && media.scope === 'room'
  return { mediaReady, canListen, canSpeak: mediaReady,
    mediaState: !mediaReady ? 'unavailable' : canListen ? 'duplexReady' : 'publishReady' }
}

export function voiceSessionEnvelope(activeClient) {
  const connection = activeClient.voiceConnection()
  if (!connection) return { status: 'disconnected' }
  const roster = activeClient.voiceRoster(connection.channelId)
  if (!Array.isArray(roster)) throw new Error('Cloak returned an invalid voice roster.')
  if (roster.length > MAX_VOICE_PARTICIPANTS)
    throw new Error('Cloak voice roster exceeds the Harness participant limit.')
  if (!validString(connection.serverId) || !validString(connection.channelId)
      || !(connection.joinedAt instanceof Date)
      || !Number.isFinite(connection.joinedAt.getTime()))
    throw new Error('Cloak returned an invalid voice session.')
  const participantIds = new Set()
  for (const participant of roster) {
    if (!validString(participant?.userId) || participantIds.has(participant.userId)
        || ['muted', 'deafened', 'serverMuted', 'serverDeafened', 'reconnecting']
          .some((field) => typeof participant[field] !== 'boolean'))
      throw new Error('Cloak returned an invalid voice participant.')
    participantIds.add(participant.userId)
  }
  const readiness = voiceMediaReadiness(voiceMedia, voiceReceiveError, voiceCaptureRoom)
  const session = {
    status: 'connected',
    scopeId: connection.serverId,
    conversationId: connection.channelId,
    joinedAt: connection.joinedAt.toISOString(),
    participants: roster.map((participant) => ({
      nativeUserId: participant.userId,
      muted: participant.muted,
      deafened: participant.deafened,
      serverMuted: participant.serverMuted,
      serverDeafened: participant.serverDeafened,
      reconnecting: participant.reconnecting,
    })),
    ...readiness,
  }
  try {
    // Reserve the largest valid operation-id wrapper used by handleVoice so an
    // oversized provider roster becomes a normal failed result, not a fatal
    // line-protocol violation at the final emission boundary.
    serializeOutboundLine({
      type: 'voice_result', operationId: '\0'.repeat(100),
      succeeded: true, session,
    })
  } catch (reason) {
    if (reason?.message === 'Cloak bridge output exceeded its size limit.')
      throw new Error('Cloak voice roster exceeds the Harness output limit.')
    throw reason
  }
  return session
}

function invalidateMediaCaptures(reason) {
  voiceCaptureReady = false
  voiceCaptureGeneration++
  mediaCommandRuntime?.cancelAll(reason)
  mediaCaptureRuntime?.cancelAll(reason)
}

function invalidateCaptureAuthorization(reason) {
  // Permission notifications do not publish physical media readiness. Actual
  // attach/rekey/reconnect owners retain that independent lifetime.
  voiceCaptureGeneration++
  mediaCaptureRuntime?.cancelAll(reason)
}

function invalidateVoiceContext() {
  voiceContextReceiving = false
  voiceContextEpoch = {}
  voiceSpeakerInvalidation?.(true)
  voiceContext?.invalidate()
}

function currentCaptureSession() {
  const connection = client?.voiceConnection()
  if (!voiceCaptureReady || !voiceCaptureRoom || !voiceMedia
      || !voiceCaptureRoom.mediaConnected
      || voiceReceiveError || voiceMedia.scope !== 'room'
      || !connection || connection.selfDeafened
      || client.can('voice_listen', connection.serverId) !== true
      || voiceRuntime?.mediaTargetAllowed(connection) !== true) return null
  return {
    room: voiceCaptureRoom.media,
    generation: voiceCaptureGeneration,
    scopeId: connection.serverId,
    conversationId: connection.channelId,
    scope: voiceMedia.scope,
    canListen: true,
  }
}

async function ensureMediaCaptureRuntime() {
  if (mediaCaptureRuntime) return mediaCaptureRuntime
  if (!mediaCaptureLoading) {
    mediaCaptureLoading = (async () => {
      const readers = await loadNativeMediaReaders()
      mediaCaptureRuntime = createMediaCaptureRuntime({
        mediaRoot: resolve(mediaRoot, 'captures'),
        getSession: currentCaptureSession,
        readers,
      })
      return mediaCaptureRuntime
    })().finally(() => { mediaCaptureLoading = null })
  }
  return await mediaCaptureLoading
}

async function detachVoiceMedia() {
  const session = voiceMedia
  if (session) emitVoiceEvent('bot_detached', voiceMediaConnection)
  invalidateVoiceContext()
  const framesClosed = voiceReceiveFrames?.close().then(() => null, reason => reason)
  invalidateMediaCaptures('Cloak voice media is detaching.')
  await mediaCommandRuntime?.settled()
  await mediaCaptureRuntime?.settled()
  interruptVoicePlayback()
  const failures = []
  if (session) {
    try { await session.detach() } catch (reason) { failures.push(reason) }
  }
  // SDK detach sets its boolean before fallible native cleanup and suppresses
  // source-close failures. Only these independently retained owners prove release.
  try { await voiceNativeOwner?.cleanup() }
  catch (reason) {
    voiceReceiveError = reason
    throw new AggregateError([...failures, reason], 'Cloak voice cleanup is unconfirmed; the session remains owned.')
  }
  const frameCloseFailure = await framesClosed
  if (frameCloseFailure) failures.push(frameCloseFailure)
  try { await voiceReceiveTask } catch (reason) { failures.push(reason) }
  // The models exist only while attached: no voice room, no worker and no model sessions.
  // A worker slow to stop still leaves by itself and holds no voice state, so detach does not fail.
  try { await voiceTurnModels?.close() }
  catch (reason) { emit({ type: 'diagnostic', message: `voice turn models: ${safeError(reason)}`.slice(0, 4_000) }) }
  voiceTurnModels = null
  try { await voiceInputOwner?.cleanup() }
  catch (reason) {
    voiceReceiveError = reason
    throw new AggregateError([...failures, reason], 'Cloak native input cleanup is unconfirmed; owners remain retained.')
  }
  voiceInputOwner?.releaseJoinedFrames()
  try { await voiceDecoder?.settled() } catch (reason) { failures.push(reason) }
  voiceMedia = null
  voiceMediaConnection = null
  voiceNativeOwner = null
  voiceInputOwner = null
  voiceReceiveTask = null
  voiceReceiveFrames = null
  voiceReceiveError = null
  voiceDecoder = null
  voiceCaptureRoom = null
  if (session) resetVoiceReceiveState()
  if (failures.length) throw new AggregateError(failures, 'Cloak voice detach completed with an operation failure.')
}

// The voice stop word (docs/channels.md#voice-stop-word), in the order that leaves nothing audible: the music
// queue first (so no track starts under the stop), then whatever the player is pumping (a reply, a clip or a mix),
// its decoder, and the PCM already queued in the native source. Returns what was stopped, synchronously.
export function stopVoiceOutput({ music, interlock, media, decoder, nativeOwner }) {
  const stoppedMusic = music?.stopAll?.() === true
  const playing = decoder != null
  interlock.stop(media)
  decoder?.stop()
  const droppedMs = media ? (nativeOwner?.takeQueuedMs?.() ?? 0) : 0
  return { music: stoppedMusic, speech: playing, droppedMs }
}

// Voice media work runs in order behind the serialized voice queue. A voice_play takes its stop and departure marks when
// the bridge receives it, not when the queue reaches it: a voice_stop (handled at once, ahead of the queue) or a departure
// that arrives after it ends it even while it is still waiting behind other voice work.
export function enqueueVoiceMedia(queue, interlock, command, handle) {
  const received = command?.type === 'voice_play'
    ? { stopMark: interlock.stopMark(), departureMark: interlock.departureMark() } : {}
  return queue.run(() => handle(command, received))
}

function interruptVoicePlayback({ departing = false } = {}) {
  voiceMusic?.interrupted()
  if (departing) voicePlaybackInterlock.depart(voiceMedia)
  else voicePlaybackInterlock.interrupt(voiceMedia)
  voiceDecoder?.stop()
}

async function attachVoiceMedia(connection) {
  // SDK 0.7.1 may select a regional URL from the server's join reply. Apply the
  // same transport policy as configured URLs before sending its media token.
  const url = validateVoiceEndpoint(connection.url, voiceAllowInsecure)
  await detachVoiceMedia()
  const owner = createVoiceResourceOwner()
  const bufferBudget = new PcmBufferBudget()
  voiceNativeOwner = owner
  let session
  // Capture may become ready only once this attach has finished cycling subscriptions; a
  // transport event during that await (FFI 'reconnected', 'connectionStateChanged') must not
  // advertise it early. The final assignment below reads the state at that point.
  let attached = false
  // Media that ended (its room dropped, its receive stream failed) is released, so voice-follow's repair, a join or the
  // next voice status attaches again; kept, it would leave the bot deaf and mute until it left the room.
  const releaseEnded = () => {
    if (stopping || voiceMedia !== session) return
    void voiceQueue.runInternal(() => voiceMedia === session ? detachVoiceMedia() : undefined)
      .catch((reason) => emit({ type: 'error', error: safeError(reason) }))
  }
  try {
    const engine = await loadHarnessVoiceEngine({ ownResource: owner.ownResource, bufferBudget,
      inputEpoch: () => voiceContextEpoch,
      inputIdentity: track => voiceTrackIdentity(voiceCaptureRoom, track),
      inputSpeakerEpoch: identity => voiceRuntime?.speakerEpoch(identity) ?? null,
      onInputOwner: input => { voiceInputOwner = input },
      onRoom: room => {
        voiceCaptureRoom = room
        bindVoiceTransportEvents(room, () => {
          if (voiceCaptureRoom === room) {
            invalidateVoiceContext()
            interruptVoicePlayback()
            invalidateMediaCaptures('Cloak media is reconnecting.')
          }
        }, () => {
          if (voiceCaptureRoom === room && voiceMedia?.scope === 'room') {
            if (!voiceContextReceiving) {
              voiceCaptureGeneration++
              voiceContextEpoch = {}
              voiceContextReceiving = true
            }
            if (attached) voiceCaptureReady = true
            voiceRuntime?.refreshContextRoster()
          }
        })
      } })
    const voiceKey = await client.voiceKeys.acquireVoiceKey(connection.serverId)
    session = await VoiceMediaSession.attach({
      engine,
      url,
      token: connection.token,
      botId: client.user.id,
      serverId: connection.serverId,
      voiceKey,
      keys: client.voiceKeys,
      deafened: connection.selfDeafened,
      connectionReporter: client.voiceConnectionReporter(),
      sampleRate: 48_000,
      channels: 1,
      receiveSampleRate: VOICE_RECEIVE_SAMPLE_RATE,
      receiveChannels: VOICE_RECEIVE_CHANNELS,
    })
    // The room's disconnected event already made capture, context and playback unavailable.
    observeVoiceRoomLoss(session, releaseEnded)
  } catch (reason) {
    try {
      await owner.cleanup()
      await voiceInputOwner?.cleanup()
      voiceInputOwner?.releaseJoinedFrames()
      voiceNativeOwner = null
      voiceInputOwner = null
    }
    catch (cleanup) { throw new AggregateError([reason, cleanup], 'Cloak voice attach and native cleanup failed.') }
    throw reason
  }
  voiceMedia = session
  voiceMediaConnection = connection
  voiceCaptureGeneration++
  voiceContextEpoch = {}
  voiceContextReceiving = session.scope === 'room'
  voiceRuntime?.refreshContextRoster()
  voiceContext?.publish()
  if (session.scope === 'room') {
    const inputOwner = voiceInputOwner
    const speakerAllowed = (identity) => session === voiceMedia
      && voiceContextReceiving
      && voiceCaptureRoom?.mediaConnected === true
      && voiceRuntime?.speakerAllowed(connection, identity) === true
    const receiver = createVoiceFrameReceiver(session, { releaseFrame: data => inputOwner.releaseFrame(data),
      claimFrame: data => inputOwner.claimFrame(data),
      readFromSource: (sourceId, read) => inputOwner.readFromSource(sourceId, read),
      retireSourceHandoffs: sourceId => inputOwner.retireSourceHandoffs(sourceId) })
    voiceReceiveFrames = receiver
    // The public listener is installed before cycling all current eligible
    // native participants, including peers whose frame-key install is pending.
    // SDK false-subscribe synchronously ends its old tap; replacements/future
    // taps therefore arrive on our listener, without the SDK's retained races.
    try {
      await refreshAllowedVoiceSubscriptions(session, speakerAllowed,
        [...voiceCaptureRoom.remoteParticipants.values()].map(participant => participant.identity))
    }
    catch (reason) {
      try { await detachVoiceMedia() }
      catch (cleanup) { throw new AggregateError([reason, cleanup], 'Cloak voice subscription and media cleanup failed.') }
      throw reason
    }
    voiceTurnModels = new VoiceTurnModels({ mode: voiceTurnMode, directory: voiceTurnDirectory,
      onUnavailable: reason => {
        countVoiceDiagnostic('turn-models-unavailable')
        emit({ type: 'diagnostic', message: `voice turn models unavailable, using the fixed silence rule and retrying: ${safeError(reason)}`.slice(0, 4_000) })
      } })
    voiceReceiveTask = consumeVoiceFrames(observeVoiceInputFailure(receiver, inputOwner.failure), speakerAllowed,
      (identity, pcm, timing) => spoolVoiceUtterance(session, connection, identity, pcm, bufferBudget, timing),
      { bufferBudget, inputOwner, speakerVersion: () => voiceRuntime?.speakerVersion,
        speakerEpoch: identity => voiceRuntime?.speakerEpoch(identity) ?? null,
        isSpeakerMuted: identity => voiceRuntime?.speakerMuted(identity) === true,
        enqueueControl: event => receiver.control(event),
        muteObservedAt: sourceId => receiver.muteObservedAt(sourceId),
        streamVersion: () => voiceContextEpoch,
        registerInvalidation: callback => { voiceSpeakerInvalidation = callback },
        turnModels: voiceTurnModels })
      .catch((reason) => {
        voiceReceiveError = reason
        invalidateVoiceContext()
        interruptVoicePlayback()
        emit({ type: 'error', error: safeError(reason) })
        // The failed stream has returned/cleared its owned buffers. Readiness stays
        // off until the detach has joined the native owners and fresh media attached.
        releaseEnded()
      })
    startVoiceReceiveRepair(session, connection, voiceCaptureRoom, speakerAllowed)
  }
  // Initial SDK refresh intentionally cycles allowed microphone subscriptions.
  // Media capture must not observe that intermediate state or alter its taps.
  attached = true
  voiceCaptureReady = session.scope === 'room' && voiceReceiveError === null
  emitVoiceEvent('bot_attached', connection, { participants: voiceCaptureRoom?.remoteParticipants?.size ?? null })
}

// SDK 0.7.1 ends a session for good when the engine drops its room: every voice
// leave (including its own reconnect/rehome rejoin), an SFU loss or a failed
// resume. Its taps end normally and it is never revived; only the 'detached'
// reason is an owner's own detach.
export function observeVoiceRoomLoss(session, onLost) {
  if (typeof session?.closed?.then !== 'function' || typeof onLost !== 'function')
    throw new Error('Invalid Cloak voice session lifecycle.')
  void session.closed.then((closed) => { if (closed?.reason === 'disconnected') onLost(closed) })
}

// SDK 0.7.1 leaves and rejoins voice for the bot (transport reconnect, drain hop,
// op-801 rehome) and announces each success with voiceRejoined. That leave
// removes the bot from the LiveKit room, so media attached with the previous
// token is dead. Attach the announced membership while it is still current; a
// later leave, rejoin or disconnect event owns any newer membership.
export async function restoreVoiceMediaAfterRejoin(
  activeClient, connection, attachedConnection, detach, attach,
) {
  if (!activeClient || typeof activeClient.voiceConnection !== 'function'
      || !connection || typeof attachedConnection !== 'function'
      || typeof detach !== 'function' || typeof attach !== 'function') {
    throw new Error('Invalid Cloak voice rejoin handoff.')
  }
  const current = activeClient.voiceConnection()
  if (current !== connection || attachedConnection() === current) return false
  await detach()
  await attach(current)
  return true
}

export async function releaseVoiceMediaAfterDisconnect(activeClient, detach) {
  if (!activeClient || typeof activeClient.voiceConnection !== 'function'
      || typeof detach !== 'function') {
    throw new Error('Invalid Cloak voice disconnect handoff.')
  }
  // The SDK clears voiceConnection() before emitting voiceDisconnect. If a
  // rejoin was already queued ahead of this callback, it may have established
  // a replacement session by the time this ordered cleanup runs; never tear
  // that fresh media session back down.
  if (activeClient.voiceConnection()) return false
  await detach()
  return true
}

export async function validateVoiceAudioPath(path, root = mediaRoot) {
  if (!validString(path, 4_096) || !validString(root, 4_096))
    throw new Error('Invalid Cloak voice audio path.')
  const absolute = resolve(path)
  const rel = relative(resolve(root), absolute)
  if (!rel || rel.startsWith('..') || resolve(dirname(absolute)) !== resolve(root))
    throw new Error('Cloak voice audio must be an immediate child of its media spool.')
  const info = await lstat(absolute)
  if (!info.isFile() || info.isSymbolicLink() || info.size <= 0
      || info.size > MAX_VOICE_AUDIO_BYTES)
    throw new Error('Cloak voice audio file is invalid.')
  return absolute
}

export function voiceUtteranceEnvelope(input) {
  if (!input || typeof input !== 'object'
      || !validString(input.eventKey) || !validString(input.messageId)
      || !validString(input.scopeId) || !validString(input.conversationId)
      || !validString(input.userId)
      || input.sessionId != null && (typeof input.sessionId !== 'string'
        || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(input.sessionId))
      || input.timingSource != null && input.timingSource !== 'receiver'
      || [input.startedAt, input.endedAt].some(value => value != null
        && (!validString(value, 100) || !Number.isFinite(Date.parse(value))))
      || input.startedAt != null && input.endedAt != null
        && Date.parse(input.startedAt) > Date.parse(input.endedAt)
      || input.userDisplayName != null && !validString(input.userDisplayName)
      || input.userName != null && !validString(input.userName)
      || !validString(input.audioPath, 4_096)
      || !validString(input.mediaType, 100) || !input.mediaType.startsWith('audio/')
      || input.occurredAt != null && (!validString(input.occurredAt, 100)
          || !Number.isFinite(Date.parse(input.occurredAt)))
      || input.turn != null && (typeof input.turn !== 'object' || JSON.stringify(input.turn).length > MAX_VOICE_TURN_RECORD_CHARS))
    throw new Error('Invalid Cloak voice utterance.')
  return { ...input, type: 'voice_utterance' }
}

function millisecondsToSamples(milliseconds, sampleRate) {
  return Math.ceil(milliseconds * sampleRate / 1_000)
}

function frameRms(frame) {
  let squareSum = 0
  for (const sample of frame.data) squareSum += sample * sample
  return Math.sqrt(squareSum / frame.data.length)
}

// Copy active utterances into adaptive blocks: exact initial storage, geometric
// growth to 64 KiB, then fixed-size blocks. The linear ingest copy bounds
// long-utterance object count and replaces the equally large temporary map;
// final WAV construction still needs one copy.
export class PcmBufferBudget {
  #maximum
  #retained = 0
  #peak = 0
  constructor(maximum = MAX_AGGREGATE_PCM_BYTES) {
    if (!Number.isSafeInteger(maximum) || maximum < 1 || maximum > MAX_AGGREGATE_PCM_BYTES)
      throw new Error('Invalid Cloak aggregate PCM budget.')
    this.#maximum = maximum
  }
  get retainedBytes() { return this.#retained }
  get peakBytes() { return this.#peak }
  reserve(bytes) {
    if (!Number.isSafeInteger(bytes) || bytes < 0) throw new Error('Invalid Cloak PCM reservation.')
    if (bytes > this.#maximum - this.#retained)
      throw Object.assign(new Error('Cloak voice aggregate PCM resource limit exceeded; the receive stream failed, not completed.'), { resourceLimit: true })
    this.#retained += bytes
    this.#peak = Math.max(this.#peak, this.#retained)
  }
  release(bytes) {
    if (!Number.isSafeInteger(bytes) || bytes < 0 || bytes > this.#retained)
      throw new Error('Invalid Cloak PCM release.')
    this.#retained -= bytes
  }
}

// An active utterance only grows: chunks are appended and read back by toBuffer and tailSamples.
class PcmByteAccumulator {
  #chunks = []
  #tailLength = 0
  #length = 0
  #maximum
  #budget

  constructor(maximum = MAX_VOICE_PCM_BYTES, budget = null) {
    if (!Number.isSafeInteger(maximum) || maximum < 0 || maximum > MAX_VOICE_PCM_BYTES)
      throw new Error('Invalid Cloak PCM accumulation limit.')
    this.#maximum = maximum
    this.#budget = budget
  }

  get byteLength() { return this.#length }
  get chunkCount() { return this.#chunks.length }
  get allocatedBytes() {
    return this.#chunks.reduce((total, chunk) => total + chunk.length, 0)
  }

  append(bytes) {
    if (!(bytes instanceof Uint8Array)
        || bytes.length > this.#maximum - this.#length)
      throw new Error('Cloak PCM utterance exceeds the media limit.')
    let offset = 0
    while (offset < bytes.length) {
      let tail = this.#chunks.at(-1)
      if (!tail || this.#tailLength === tail.length) {
        const previousCapacity = tail?.length ?? 0
        const capacity = Math.min(
          PCM_ACCUMULATION_CHUNK_BYTES, this.#maximum - this.#length, Math.max(
          bytes.length - offset,
          previousCapacity === 0 ? bytes.length - offset : previousCapacity * 2))
        this.#budget?.reserve(capacity)
        try { tail = Buffer.allocUnsafe(capacity) }
        catch (error) { this.#budget?.release(capacity); throw error }
        this.#chunks.push(tail)
        this.#tailLength = 0
      }
      const count = Math.min(bytes.length - offset, tail.length - this.#tailLength)
      tail.set(bytes.subarray(offset, offset + count), this.#tailLength)
      this.#tailLength += count
      this.#length += count
      offset += count
    }
  }

  // Copies the first `length` bytes, which is all of them unless a caller trims trailing silence.
  toBuffer(length = this.#length) {
    if (!Number.isSafeInteger(length) || length < 0 || length > this.#length)
      throw new Error('Invalid Cloak PCM read length.')
    this.#budget?.reserve(length)
    let result
    try { result = Buffer.allocUnsafe(length) }
    catch (error) { this.#budget?.release(length); throw error }
    let offset = 0
    for (let index = 0; index < this.#chunks.length && offset < length; index++) {
      const chunk = this.#chunks[index]
      const end = Math.min(index === this.#chunks.length - 1 ? this.#tailLength : chunk.length, length - offset)
      chunk.copy(result, offset, 0, end)
      offset += end
    }
    return result
  }

  // An owned copy of the newest bytes as samples, for transfer to the model worker. Its size is
  // capped by the caller and one is in flight per speaker, so the total stays small and bounded.
  tailSamples(maximumBytes) {
    const length = Math.min(maximumBytes, this.#length)
    const bytes = Buffer.from(new ArrayBuffer(length))
    let remaining = length
    for (let index = this.#chunks.length - 1; index >= 0 && remaining > 0; index--) {
      const chunk = this.#chunks[index]
      const end = index === this.#chunks.length - 1 ? this.#tailLength : chunk.length
      const count = Math.min(remaining, end)
      chunk.copy(bytes, remaining - count, end - count, end)
      remaining -= count
    }
    if (!HOST_IS_LITTLE_ENDIAN) bytes.swap16()
    return new Int16Array(bytes.buffer, bytes.byteOffset, length / 2)
  }
  dispose() {
    for (const chunk of this.#chunks) this.#budget?.release(chunk.length)
    this.#chunks = []
    this.#tailLength = this.#length = 0
  }
}

// Pre-roll has different access semantics from an active utterance: it retains
// only a moving suffix. An adaptive circular buffer bounds both backing bytes
// and object count without reserving the full per-speaker allowance up front.
class PcmPreRollBuffer {
  #buffer = Buffer.alloc(0)
  #start = 0
  #length = 0
  #maximum
  #budget

  constructor(maximum, budget = null) {
    if (!Number.isSafeInteger(maximum) || maximum < 0
        || maximum > MAX_VOICE_PCM_BYTES)
      throw new Error('Invalid Cloak PCM pre-roll limit.')
    this.#maximum = maximum
    this.#budget = budget
  }

  get byteLength() { return this.#length }
  get chunkCount() { return this.#length === 0 ? 0 : 1 }
  get allocatedBytes() { return this.#buffer.length }

  #ensureCapacity(required) {
    if (required <= this.#buffer.length) return
    let capacity = Math.max(1, this.#buffer.length)
    while (capacity < required)
      capacity = Math.min(this.#maximum, capacity * 2)
    this.#budget?.reserve(capacity)
    let replacement
    try { replacement = Buffer.allocUnsafe(capacity) }
    catch (error) { this.#budget?.release(capacity); throw error }
    this.appendToBuffer(replacement)
    this.#budget?.release(this.#buffer.length)
    this.#buffer = replacement
    this.#start = 0
  }

  dropStart(length) {
    if (!Number.isSafeInteger(length) || length < 0 || length > this.#length)
      throw new Error('Invalid Cloak PCM prefix removal.')
    if (length === this.#length) {
      this.#start = 0
      this.#length = 0
      return
    }
    this.#start = (this.#start + length) % this.#buffer.length
    this.#length -= length
  }

  retainForAppend(incomingLength) {
    if (!Number.isSafeInteger(incomingLength) || incomingLength < 0)
      throw new Error('Invalid Cloak PCM suffix retention.')
    const excess = this.#length + incomingLength - this.#maximum
    if (excess > 0) this.dropStart(Math.min(excess, this.#length))
  }

  append(bytes) {
    if (!(bytes instanceof Uint8Array) || this.#maximum === 0)
      throw new Error('Invalid Cloak PCM pre-roll input.')
    if (bytes.length >= this.#maximum) {
      this.#ensureCapacity(this.#maximum)
      this.#buffer.set(bytes.subarray(bytes.length - this.#maximum), 0)
      this.#start = 0
      this.#length = this.#maximum
      return
    }
    this.retainForAppend(bytes.length)
    this.#ensureCapacity(this.#length + bytes.length)
    const end = (this.#start + this.#length) % this.#buffer.length
    const first = Math.min(bytes.length, this.#buffer.length - end)
    this.#buffer.set(bytes.subarray(0, first), end)
    this.#buffer.set(bytes.subarray(first), 0)
    this.#length += bytes.length
  }

  appendToBuffer(target) {
    if (!(target instanceof Uint8Array) || target.length < this.#length)
      throw new Error('Invalid Cloak PCM pre-roll destination.')
    if (this.#length === 0) return
    const first = Math.min(this.#length, this.#buffer.length - this.#start)
    target.set(this.#buffer.subarray(this.#start, this.#start + first), 0)
    target.set(this.#buffer.subarray(0, this.#length - first), first)
  }

  appendTo(accumulator) {
    if (!(accumulator instanceof PcmByteAccumulator))
      throw new Error('Invalid Cloak PCM accumulation destination.')
    if (this.#length === 0) return
    const first = Math.min(this.#length, this.#buffer.length - this.#start)
    accumulator.append(this.#buffer.subarray(this.#start, this.#start + first))
    if (first < this.#length)
      accumulator.append(this.#buffer.subarray(0, this.#length - first))
  }
  dispose() {
    this.#budget?.release(this.#buffer.length)
    this.#buffer = Buffer.alloc(0)
    this.#start = this.#length = 0
  }
}

export class PcmUtteranceSegmenter {
  constructor({
    sampleRate = VOICE_RECEIVE_SAMPLE_RATE,
    channels = VOICE_RECEIVE_CHANNELS,
    threshold = VOICE_VAD_THRESHOLD,
    preRollMs = VOICE_PRE_ROLL_MS,
    minimumSpeechMs = VOICE_MIN_SPEECH_MS,
    trailingSilenceMs = VOICE_TRAILING_SILENCE_MS,
    maximumUtteranceMs = VOICE_MAX_UTTERANCE_MS,
    bufferBudget = null,
    sourceFramesReserved = false,
    onSpeechStarted = null,
    turn = null,
  } = {}) {
    if (!Number.isSafeInteger(sampleRate) || sampleRate < 8_000 || sampleRate > 192_000
        || !Number.isSafeInteger(channels) || channels < 1 || channels > 8
        || !Number.isFinite(threshold) || threshold < 0
        || [preRollMs, minimumSpeechMs, trailingSilenceMs, maximumUtteranceMs]
          .some((value) => !Number.isFinite(value) || value < 0)
        || maximumUtteranceMs <= 0
        || bufferBudget !== null && !(bufferBudget instanceof PcmBufferBudget)
        || typeof sourceFramesReserved !== 'boolean'
        || onSpeechStarted !== null && typeof onSpeechStarted !== 'function'
        || turn !== null && channels !== 1) {
      throw new Error('Invalid Cloak voice segmentation settings.')
    }
    const preRollSamples = millisecondsToSamples(preRollMs, sampleRate)
    const minimumSpeechSamples = millisecondsToSamples(minimumSpeechMs, sampleRate)
    const trailingSilenceSamples = millisecondsToSamples(trailingSilenceMs, sampleRate)
    const maximumUtteranceSamples = millisecondsToSamples(maximumUtteranceMs, sampleRate)
    if (![preRollSamples, minimumSpeechSamples, trailingSilenceSamples,
      maximumUtteranceSamples].every(Number.isSafeInteger)
        || preRollSamples > maximumUtteranceSamples
        || minimumSpeechSamples > maximumUtteranceSamples
        || preRollSamples + minimumSpeechSamples > maximumUtteranceSamples
        || trailingSilenceSamples > maximumUtteranceSamples
        || maximumUtteranceSamples * channels * 2 > MAX_VOICE_PCM_BYTES) {
      throw new Error('Cloak voice segmentation settings exceed the media limit.')
    }
    this.sampleRate = sampleRate
    this.channels = channels
    this.threshold = threshold
    this.preRollSamples = preRollSamples
    this.minimumSpeechSamples = minimumSpeechSamples
    this.trailingSilenceSamples = trailingSilenceSamples
    this.maximumUtteranceSamples = maximumUtteranceSamples
    this.bytesPerSample = channels * 2
    this.maximumPreRollBytes = preRollSamples * this.bytesPerSample
    this.bufferBudget = bufferBudget
    this.sourceFramesReserved = sourceFramesReserved
    this.onSpeechStarted = onSpeechStarted
    this.turn = turn
    this.turnHoldSamples = millisecondsToSamples(TURN_MAXIMUM_SILENCE_MS, sampleRate)
    this.turnMinimumSilenceSamples = millisecondsToSamples(TURN_MINIMUM_SILENCE_MS, sampleRate)
    this.turnMinimumSpeechSamples = millisecondsToSamples(TURN_MINIMUM_SPEECH_MS, sampleRate)
    this.turnRetainedSilenceSamples = millisecondsToSamples(TURN_RETAINED_SILENCE_MS, sampleRate)
    this.completedTurn = null
    this.preRoll = new PcmPreRollBuffer(this.maximumPreRollBytes, bufferBudget)
    this.active = null
    this.continuingSpeech = false
  }

  get retainedChunkCount() {
    return this.preRoll.chunkCount + (this.active?.pcm.chunkCount ?? 0)
  }

  get retainedCapacityBytes() {
    return this.preRoll.allocatedBytes + (this.active?.pcm.allocatedBytes ?? 0)
  }

  // rms: the frame's RMS level when the caller already measured it (recordVoiceLevel).
  *push(frame, rms) {
    if (!(frame?.data instanceof Int16Array)
        || frame.sampleRate !== this.sampleRate || frame.channels !== this.channels
        || !Number.isSafeInteger(frame.samplesPerChannel)
        || frame.samplesPerChannel <= 0
        || frame.data.length !== frame.samplesPerChannel * frame.channels
        || frame.data.byteLength > MAX_VOICE_PCM_BYTES) {
      throw new Error('Cloak voice delivered an invalid PCM frame.')
    }
    // Include the borrowed native frame and its little-endian conversion while this iterator owns them.
    const borrowedBytes = frame.data.byteLength * (this.sourceFramesReserved ? 1 : 2)
    this.bufferBudget?.reserve(borrowedBytes)
    try {
    const bytes = pcmFrameBytes(frame)
    const loud = (rms ?? frameRms(frame)) >= this.threshold
    const turn = this.turn
    turn?.observe(frame.data, loud, this.active !== null)
    // Without working models, loudness and a fixed silence decide; with them, these are unused.
    const decides = turn?.decides === true
    const speech = decides ? turn.speaking : loud
    const silenceLimit = decides ? this.turnHoldSamples : this.trailingSilenceSamples
    let sampleOffset = 0
    while (sampleOffset < frame.samplesPerChannel) {
      const remainingSamples = frame.samplesPerChannel - sampleOffset
      if (this.active === null && !speech) {
        this.continuingSpeech = false
        if (this.maximumPreRollBytes > 0) {
          // append keeps only the newest maximumPreRollBytes (the buffer's own maximum).
          this.preRoll.append(bytes.subarray(sampleOffset * this.bytesPerSample))
        }
        return
      }

      let acceptedSamples
      if (this.active === null) {
        this.onSpeechStarted?.()
        const retainedSamples = this.preRoll.byteLength / this.bytesPerSample
        acceptedSamples = Math.min(
          remainingSamples, this.maximumUtteranceSamples - retainedSamples)
        const pcm = new PcmByteAccumulator(MAX_VOICE_PCM_BYTES, this.bufferBudget)
        // Owned before the appends, so a budget refusal still leaves pcm where dispose releases it.
        this.active = { pcm, totalSamples: 0, speechSamples: 0, silenceSamples: 0, admitted: this.continuingSpeech }
        this.preRoll.appendTo(pcm)
        pcm.append(bytes.subarray(
          sampleOffset * this.bytesPerSample,
          (sampleOffset + acceptedSamples) * this.bytesPerSample))
        this.active = {
          pcm,
          totalSamples: pcm.byteLength / this.bytesPerSample,
          speechSamples: acceptedSamples,
          silenceSamples: 0,
          admitted: this.continuingSpeech,
        }
        this.continuingSpeech = false
        this.preRoll.dispose()
        this.preRoll = new PcmPreRollBuffer(this.maximumPreRollBytes, this.bufferBudget)
      } else {
        acceptedSamples = Math.min(
          remainingSamples, this.maximumUtteranceSamples - this.active.totalSamples)
        if (!speech)
          acceptedSamples = Math.min(acceptedSamples,
            Math.max(0, silenceLimit - this.active.silenceSamples))
        if (acceptedSamples === 0) {
          const completed = this.finish(decides ? 'hold_cap' : 'fixed_silence')
          if (completed) yield completed
          continue
        }
        const start = sampleOffset * this.bytesPerSample
        this.active.pcm.append(bytes.subarray(
          start, start + acceptedSamples * this.bytesPerSample))
        this.active.totalSamples += acceptedSamples
        if (speech) {
          this.active.speechSamples += acceptedSamples
          this.active.silenceSamples = 0
        } else this.active.silenceSamples += acceptedSamples
      }
      sampleOffset += acceptedSamples
      const reachedMaximum = this.active.totalSamples >= this.maximumUtteranceSamples
      const reachedSilence = this.active.silenceSamples >= silenceLimit
      turn?.maybeScore(() => this.active.pcm.tailSamples(VOICE_TURN_WINDOW_BYTES))
      const called = decides && turn.done && !turn.scoring
        && this.active.silenceSamples >= this.turnMinimumSilenceSamples
      if (reachedMaximum || reachedSilence || called) {
        const completed = this.finish(reachedMaximum ? 'max_length' : called ? 'smart_turn'
          : decides ? 'hold_cap' : 'fixed_silence')
        if (reachedMaximum && speech) this.continuingSpeech = true
        if (completed) yield completed
      }
    }
    } finally { this.bufferBudget?.release(borrowedBytes) }
  }

  // `end` says why, for the record: a model's call, a limit, or the source going away.
  finish(end = 'source_end') {
    const completed = this.active
    try {
      const minimumSpeech = this.turn?.decides ? this.turnMinimumSpeechSamples : this.minimumSpeechSamples
      if (!completed || !completed.admitted && completed.speechSamples < minimumSpeech) {
        if (completed) this.turn?.noteDropped(completed.totalSamples)
        return null
      }
      this.completedTurn = this.turn?.summarize({ end, speechSamples: completed.speechSamples,
        silenceSamples: completed.silenceSamples }) ?? null
      // A wait for the speaker ends in silence that speech-to-text need not read. Any other ending
      // can also land during a wait; it keeps what the fixed rule would have.
      const retained = end === 'hold_cap' || end === 'smart_turn'
        ? this.turnRetainedSilenceSamples : this.trailingSilenceSamples
      const excess = Math.max(0, completed.silenceSamples - retained)
      // The accumulator's append already bounds it by MAX_VOICE_PCM_BYTES.
      return completed.pcm.toBuffer((completed.totalSamples - excess) * this.bytesPerSample)
    } finally { this.discard() }
  }

  discard() {
    this.turn?.reset()
    this.active?.pcm.dispose()
    this.preRoll.dispose()
    this.active = null
    this.preRoll = new PcmPreRollBuffer(this.maximumPreRollBytes, this.bufferBudget)
    this.continuingSpeech = false
  }
}

export function pcm16Wave(pcm, sampleRate = VOICE_RECEIVE_SAMPLE_RATE,
  channels = VOICE_RECEIVE_CHANNELS) {
  if (!Buffer.isBuffer(pcm) || pcm.length === 0 || pcm.length % (channels * 2) !== 0
      || !Number.isSafeInteger(sampleRate) || sampleRate < 8_000 || sampleRate > 192_000
      || !Number.isSafeInteger(channels) || channels < 1 || channels > 8
      || pcm.length + 44 > MAX_VOICE_AUDIO_BYTES) {
    throw new Error('Invalid Cloak PCM utterance.')
  }
  const wave = Buffer.allocUnsafe(44 + pcm.length)
  wave.write('RIFF', 0, 'ascii')
  wave.writeUInt32LE(36 + pcm.length, 4)
  wave.write('WAVEfmt ', 8, 'ascii')
  wave.writeUInt32LE(16, 16)
  wave.writeUInt16LE(1, 20)
  wave.writeUInt16LE(channels, 22)
  wave.writeUInt32LE(sampleRate, 24)
  wave.writeUInt32LE(sampleRate * channels * 2, 28)
  wave.writeUInt16LE(channels * 2, 32)
  wave.writeUInt16LE(16, 34)
  wave.write('data', 36, 'ascii')
  wave.writeUInt32LE(pcm.length, 40)
  pcm.copy(wave, 44)
  return wave
}

export async function consumeVoiceFrames(frames, speakerAllowed, onUtterance, {
  bufferBudget = new PcmBufferBudget(),
  inputOwner = null,
  speakerVersion = () => null,
  streamVersion = () => null,
  speakerEpoch = () => null,
  registerInvalidation = null,
  now = () => Math.trunc(performance.timeOrigin + performance.now()),
  isSpeakerMuted = () => false,
  muteObservedAt = () => null,
  enqueueControl = null,
  setTimer = (operation, delay) => globalThis.setTimeout(operation, delay),
  clearTimer = timer => globalThis.clearTimeout(timer),
  turnModels = null,
} = {}) {
  if (!frames || typeof frames[Symbol.asyncIterator] !== 'function'
      || typeof speakerAllowed !== 'function' || typeof onUtterance !== 'function'
      || !(bufferBudget instanceof PcmBufferBudget)
      || [speakerVersion, streamVersion, speakerEpoch].some(value => typeof value !== 'function')
      || registerInvalidation !== null && typeof registerInvalidation !== 'function'
      || [now, isSpeakerMuted, muteObservedAt, setTimer, clearTimer].some(value => typeof value !== 'function')
      || enqueueControl !== null && typeof enqueueControl !== 'function') {
    throw new Error('Invalid Cloak voice frame consumer.')
  }
  // Roster revisions prune departed identities before processing another frame.
  // The segmenter admission bound matches the native receive reader bound.
  const segmenters = new Map()
  let version = speakerVersion()
  let stream = streamVersion()
  let receivedAt = 0
  const clearMute = state => {
    if (state.muteTimer !== null) clearTimer(state.muteTimer)
    state.muteTimer = null
    state.stopDrain?.()
    state.stopDrain = null
    state.muteVersion = {}
  }
  const discard = state => { clearMute(state); state.segmenter.discard(); state.segmenter.turn?.forget() }
  const prune = () => {
    for (const [identity, state] of segmenters) {
      if (!state.invalid && speakerAllowed(identity)) continue
      discard(state)
      segmenters.delete(identity)
    }
  }
  // Membership events can happen while WAV preparation is suspended. Mark
  // state now, then release it at the consumer's own safe continuation point.
  // A depart/rejoin between frames must not splice two sessions' speech.
  registerInvalidation?.((all = false) => {
    for (const [identity, state] of segmenters)
      if (all || !speakerAllowed(identity)) state.invalid = true
  })
  const consume = async (identity, state, pcm) => {
    try {
      if (receivedAt < state.startedAt) throw new Error('Cloak voice receiver clock moved backwards.')
      const turn = state.segmenter.completedTurn
      if (turn) {
        // A source can end before the next frame prunes invalidated peers.
        turn.othersSpeaking = false
        for (const [peerIdentity, peer] of segmenters) {
          if (peer === state || peer.invalid || peer.segmenter.turn?.speaking !== true
              || !speakerAllowed(peerIdentity)) continue
          // A mute invalidates older VAD even after unmute. Later or tied PCM still counts as overlap.
          const mutedAt = muteObservedAt(peer.sourceId)
          if (mutedAt !== null && peer.lastReceivedAt < mutedAt && mutedAt < receivedAt) continue
          turn.othersSpeaking = true
          break
        }
      }
      await onUtterance(identity, pcm, {
        startedAt: new Date(state.startedAt).toISOString(),
        endedAt: new Date(receivedAt).toISOString(), timingSource: 'receiver',
        ...(turn ? { turn } : {}),
      })
    }
    finally { bufferBudget.release(pcm.byteLength) }
  }
  const scheduleMute = (identity, state, mutedAt = null) => {
    if (!isSpeakerMuted(identity) || !state.segmenter.active || !enqueueControl || !state.nativeSourceId) {
      if (state.muteTimer !== null || state.stopDrain || state.mutedAt !== null) clearMute(state)
      state.mutedAt = null
      return
    }
    clearMute(state)
    state.mutedAt = muteObservedAt(state.sourceId) ?? mutedAt ?? state.mutedAt ?? now()
    const remaining = (state.segmenter.trailingSilenceSamples - state.segmenter.active.silenceSamples)
      * 1_000 / state.segmenter.sampleRate
    state.muteDeadline = Math.max(state.mutedAt, state.lastReceivedAt) + remaining
    const version = state.muteVersion
    state.muteTimer = setTimer(() => {
      state.muteTimer = null
      enqueueControl({ kind: 'source_mute_deadline', identity, sourceId: state.sourceId, version })
    }, Math.max(0, Math.ceil(state.muteDeadline - now())))
    state.muteTimer?.unref?.()
  }
  try {
  for await (const item of frames) {
    try {
    const identity = item?.identity
    if (!validString(identity)) throw new Error('Cloak voice delivered an invalid identity.')
    if (item.kind === 'source_mute_changed' || item.kind === 'source_mute_deadline') {
      const state = segmenters.get(identity)
      if (!state || state.sourceId !== item.sourceId) continue
      if (item.kind === 'source_mute_changed') scheduleMute(identity, state, item.receivedAt)
      else if (item.version === state.muteVersion && isSpeakerMuted(identity) && !state.invalid
          && streamVersion() === stream && speakerAllowed(identity) && state.segmenter.active) {
        if (now() < state.muteDeadline) { scheduleMute(identity, state); continue }
        if (inputOwner.sourceHasFrames(state.nativeSourceId)) {
          state.stopDrain?.()
          state.stopDrain = inputOwner.observeSourceDrain(state.nativeSourceId, () => {
            state.stopDrain?.(); state.stopDrain = null
            enqueueControl({ ...item })
          })
        } else {
          clearMute(state)
          receivedAt = now()
          const pcm = state.segmenter.finish('mute')
          if (pcm) await consume(identity, state, pcm)
        }
      }
      continue
    }
    if (item.kind === 'source_end') {
      const state = segmenters.get(identity)
      if (!state || state.sourceId !== item.sourceId) continue
      segmenters.delete(identity)
      clearMute(state)
      if (!state.invalid && streamVersion() === stream && speakerAllowed(identity)) {
        receivedAt = item.receivedAt
        const pcm = state.segmenter.finish()
        if (pcm) await consume(identity, state, pcm)
        state.segmenter.turn?.forget()
      } else discard(state)
      continue
    }
    const metadata = inputOwner?.frameMetadata?.(item?.frame?.data)
    const nextStream = streamVersion()
    if (metadata && metadata.epoch !== nextStream) { countVoiceDiagnostic('stale-stream', identity); continue }
    if (metadata?.identity != null && normalizedCloakId(metadata.identity) !== normalizedCloakId(identity))
      throw new Error('Cloak voice frame participant does not match its native reader.')
    if (metadata && metadata.speakerEpoch !== speakerEpoch(identity)) { countVoiceDiagnostic('stale-speaker', identity); continue }
    receivedAt = metadata?.receivedAt ?? now()
    if (!Number.isSafeInteger(receivedAt) || !Number.isFinite(new Date(receivedAt).getTime()))
      throw new Error('Cloak voice receiver clock is invalid.')
    const nextVersion = speakerVersion()
    if (nextStream !== stream) {
      for (const state of segmenters.values()) discard(state)
      segmenters.clear()
      stream = nextStream
    }
    if (nextVersion !== version) { prune(); version = nextVersion }
    else if (segmenters.get(identity)?.invalid) {
      discard(segmenters.get(identity))
      segmenters.delete(identity)
    }
    if (!speakerAllowed(identity)) {
      countVoiceDiagnostic('not-allowed', identity)
      if (segmenters.has(identity)) discard(segmenters.get(identity))
      segmenters.delete(identity)
      continue
    }
    let state = segmenters.get(identity)
    if (state && state.sourceId !== item.sourceId) {
      throw new Error('Cloak voice source changed without its ordered completion fence.')
    }
    if (!state) {
      if (segmenters.size >= 64) prune()
      if (segmenters.size >= 64) throw new Error('Cloak voice segmenter admission is full.')
      state = { startedAt: receivedAt, segmenter: null, sourceId: item.sourceId,
        nativeSourceId: metadata?.sourceId, lastReceivedAt: receivedAt,
        muteTimer: null, stopDrain: null, mutedAt: null, muteVersion: {} }
      state.segmenter = new PcmUtteranceSegmenter({ bufferBudget,
        sourceFramesReserved: inputOwner !== null,
        onSpeechStarted: () => { state.startedAt = receivedAt },
        turn: turnModels?.speaker(identity, VOICE_RECEIVE_SAMPLE_RATE) ?? null,
      })
      segmenters.set(identity, state)
    }
    state.lastReceivedAt = receivedAt
    countVoiceDiagnostic('frame', identity)
    const rms = recordVoiceLevel(identity, item.frame)
    for (const pcm of state.segmenter.push(item.frame, rms)) {
      countVoiceDiagnostic('utterance', identity)
      await consume(identity, state, pcm)
      if (state.invalid) break
    }
    if (state.invalid) {
      discard(state)
      segmenters.delete(identity)
    } else scheduleMute(identity, state)
    } finally { inputOwner?.releaseFrame(item?.frame?.data) }
  }
  receivedAt = now()
  if (streamVersion() !== stream) return
  for (const [identity, state] of segmenters) {
    if (!state.invalid && speakerAllowed(identity)) {
      const pcm = state.segmenter.finish()
      if (pcm) await consume(identity, state, pcm)
    } else discard(state)
  }
  } finally {
    for (const state of segmenters.values()) discard(state)
    segmenters.clear()
    registerInvalidation?.(null)
  }
}

export async function refreshAllowedVoiceSubscriptions(session, speakerAllowed, participantIdentities = []) {
  if (!session || !Array.isArray(session.installedIdentities)
      || !validString(session.identity) || typeof session.setSubscribed !== 'function'
      || typeof speakerAllowed !== 'function' || !Array.isArray(participantIdentities)
      || participantIdentities.length > MAX_VOICE_PARTICIPANTS
      || participantIdentities.some(identity => !validString(identity))) {
    throw new Error('Invalid Cloak voice subscription refresh.')
  }
  const failures = []
  for (const identity of new Set([...session.installedIdentities, ...participantIdentities])) {
    if (identity === session.identity) continue
    if (!speakerAllowed(identity)) { countVoiceDiagnostic('subscribe-skipped', identity); continue }
    countVoiceDiagnostic('subscribe-cycled', identity)
    voiceSubscribedAt.set(identity, performance.now())
    // A participant can already have subscribed while VoiceMediaSession.attach
    // is wiring its receive callback. Re-subscribing the current authorized
    // roster once guarantees a fresh event without cycling the room.
    try { await session.setSubscribed(identity, false) }
    catch (reason) { failures.push(reason) }
    try { await session.setSubscribed(identity, true) }
    catch (reason) { failures.push(reason) }
  }
  if (failures.length > 0)
    throw new AggregateError(failures, 'Cloak could not refresh an allowed voice track.')
}

// File preparation may suspend across both room changes and participant
// depart/rejoin. Retire an invalidated complete WAV before publishing ingress;
// the allowed identity alone does not prove the same membership still owns it.
// With onDropped, a write that failed and left nothing behind (ENOSPC, EIO) loses only this
// utterance: onDropped(reason) reports it and the result is null, so receiving goes on. A failed
// cleanup or an existing file (EEXIST) still rejects: the spool's ownership is then unknown.
export async function prepareVoiceUtteranceSpool(path, pcm, bufferBudget, readFence, publish, {
  write = writeFile,
  remove = unlink,
  onDropped = null,
} = {}) {
  const admitted = readFence()
  if (!admitted?.sessionId || !admitted.speakerEpoch) {
    countVoiceDiagnostic(admitted ? (admitted.sessionId ? 'no-speaker-epoch' : 'no-session') : 'fence-refused')
    return null
  }
  bufferBudget.reserve(pcm.length + 44)
  try { await write(path, pcm16Wave(pcm), { flag: 'wx', mode: 0o600 }) }
  catch (reason) {
    // A failed write (ENOSPC, EIO) can leave the partial file it created; never publish or keep
    // it. EEXIST means this write created nothing, so the existing file is not ours to remove.
    if (reason?.code === 'EEXIST') throw reason
    try { await remove(path) }
    catch (cleanup) {
      if (cleanup?.code !== 'ENOENT')
        throw new AggregateError([reason, cleanup], 'Cloak voice spool write and its cleanup failed.')
    }
    if (onDropped === null) throw reason
    countVoiceDiagnostic('spool-write-failed')
    onDropped(reason)
    return null
  }
  finally { bufferBudget.release(pcm.length + 44) }
  const current = readFence()
  if (!current || current.sessionId !== admitted.sessionId
      || current.speakerEpoch !== admitted.speakerEpoch) {
    await remove(path)
    return null
  }
  // No suspension separates the final membership check from ingress emission.
  countVoiceDiagnostic('published')
  publish(admitted.sessionId)
  return admitted.sessionId
}

async function spoolVoiceUtterance(session, connection, identity, pcm, bufferBudget, timing) {
  if (!pcm) return
  // Emission never waits for a name (it directly follows the final membership check):
  // the utterance carries the cached name, and a miss starts a lookup for later ones.
  nameResolver?.prefetch(connection.serverId, identity)
  const id = randomUUID()
  // Preserve the actual container in the multipart filename. Some otherwise
  // OpenAI-compatible transcription endpoints use the extension as part of
  // format validation even when the media type is audio/wav.
  const path = resolve(mediaRoot, `${id}.wav`)
  await prepareVoiceUtteranceSpool(path, pcm, bufferBudget, () =>
    session === voiceMedia && voiceRuntime?.speakerAllowed(connection, identity) === true
      ? { sessionId: voiceContext?.currentId(), speakerEpoch: voiceRuntime.speakerEpoch(identity) }
      : null, sessionId => emit(voiceUtteranceEvent(id, connection, identity, sessionId, path, timing, nameResolver,
    voicePlaybackInterlock.unstartedDelivery(session, connection))),
  { onDropped: reason => emit({ type: 'error', error: `A voice utterance could not be written and was dropped: ${safeError(reason)}` }) })
}

// The speaker's visible name comes from the cache only: no lookup can delay the utterance.
export function voiceUtteranceEvent(id, connection, identity, sessionId, path, timing, resolver = null, unstartedDeliveryId = null) {
  return voiceUtteranceEnvelope({
    eventKey: `voice:${id}`,
    messageId: `voice:${id}`,
    scopeId: connection.serverId,
    conversationId: connection.channelId,
    userId: identity,
    userDisplayName: resolver?.known(connection.serverId, identity) ?? null,
    userName: resolver?.knownUsername(connection.serverId, identity) ?? null,
    sessionId,
    audioPath: path,
    mediaType: 'audio/wav',
    occurredAt: timing.endedAt,
    ...(unstartedDeliveryId ? { unstartedDeliveryId } : {}),
    ...timing,
  })
}

function normalizedEmojiCharacter(value) {
  return value.replaceAll('\uFE0F', '')
}

function canonicalReactionId(value) {
  if (Number.isSafeInteger(value) && value >= 0) return String(value)
  return validString(value) ? value : null
}

export function resolveActivityReactionIds(catalog) {
  if (!catalog || typeof catalog !== 'object' || !Array.isArray(catalog.emojis)
      || catalog.emojis.length === 0) {
    throw new Error('Cloak returned a malformed emoji catalog.')
  }
  const required = new Map(ALL_ACTIVITY_REACTIONS.map(
    (reaction) => [normalizedEmojiCharacter(reaction), reaction]))
  const resolved = {}
  const reactionsById = new Map()
  for (const entry of catalog.emojis) {
    const reactionId = canonicalReactionId(entry?.id)
    if (!entry || typeof entry !== 'object' || !validString(entry.character)
        || reactionId === null) {
      throw new Error('Cloak returned a malformed emoji catalog entry.')
    }
    const reaction = required.get(normalizedEmojiCharacter(entry.character))
    if (reaction === undefined) continue
    if (Object.hasOwn(resolved, reaction) && resolved[reaction] !== reactionId) {
      throw new Error(`Cloak returned ambiguous catalog IDs for activity reaction ${reaction}.`)
    }
    const existingReaction = reactionsById.get(reactionId)
    if (existingReaction !== undefined && existingReaction !== reaction) {
      throw new Error(
        `Cloak returned activity reactions ${existingReaction} and ${reaction} with the same catalog ID.`)
    }
    resolved[reaction] = reactionId
    reactionsById.set(reactionId, reaction)
  }
  const missing = ALL_ACTIVITY_REACTIONS.filter(
    (reaction) => !Object.hasOwn(resolved, reaction))
  if (missing.length > 0) {
    throw new Error(`Cloak emoji catalog is missing required activity reactions: ${missing.join(' ')}`)
  }
  return Object.freeze(resolved)
}

// The catalog IDs (resolveActivityReactionIds, distinct per reaction) a recovered activity
// clears. Raw-character reactions from before catalog IDs (2026-09) are not cleared: they stay.
export function activityReactionCleanupIds(resolvedIds) {
  return ALL_ACTIVITY_REACTIONS.map((reaction) => resolvedIds[reaction])
}

export function activityCounterReactionCleanupIds(resolvedIds) {
  return ACTIVITY_COUNTER_REACTIONS.map((reaction) => resolvedIds[reaction])
}

export function activityReactions(command, resolvedIds) {
  validateActivityCommand(command)
  const desired = []
  if (command.phase != null)
    desired.push(resolvedIds[ACTIVITY_PHASE_REACTIONS[command.phase]])
  if (command.isProviderDelayed) desired.push(resolvedIds[DELAY_REACTION])
  if (command.activeSubagentCount > 0 && command.activeSubagentCount < 10)
    desired.push(resolvedIds[ACTIVITY_DIGITS[command.activeSubagentCount]])
  else if (command.activeSubagentCount >= 10)
    desired.push(resolvedIds[ACTIVITY_DIGITS[9]], resolvedIds[OVERFLOW_REACTION])
  return desired
}

export function inboundEnvelope(msg, groupId) {
  if (typeof msg?.isDM !== 'boolean'
      || !validString(msg.messageId, 492)
      || !validString(msg.authorId)
      || msg.isDM && msg.serverId != null
      || !msg.isDM && !validString(msg.serverId)
      || groupId != null && !validString(groupId)
      || msg.createdAt != null
          && (!(msg.createdAt instanceof Date)
              || !Number.isFinite(msg.createdAt.getTime())))
    throw inboundError('Cloak did not provide a valid native message identity.')
  const threadId = msg.isDM ? null : msg.postId ?? msg.threadId ?? null
  const conversationId = msg.postId != null ? msg.forumChannelId
    : msg.threadId != null ? msg.threadParentId : msg.channelId
  if (!validString(conversationId) || threadId !== null && !validString(threadId)
      || msg.postId != null && msg.threadId != null)
    throw inboundError(
      'Cloak did not provide a complete native message address.',
      'invalid_native_address')
  const attachments = inboundAttachments(msg)
  const content = attachmentMessageContent(msg.content, attachments)
  if (typeof content === 'string' && !content.trim())
    throw inboundError('Cloak message content is empty.')
  if (!validString(content, MAX_INBOUND_CONTENT_CHARS))
    throw inboundError(
      'Cloak message content exceeds the Harness ingress limit.',
      typeof content === 'string' && content.length > MAX_INBOUND_CONTENT_CHARS
        ? 'content_too_large' : 'invalid_inbound')
  return {
    type: 'inbound', eventKey: `message:${msg.messageId}`, kind: 'message',
    messageId: msg.messageId, scopeId: msg.serverId, conversationId,
    threadId, conversationKind: msg.isDM ? 'direct' : 'group',
    userId: msg.authorId,
    userDisplayName: validString(msg.authorName) ? msg.authorName : null,
    content,
    occurredAt: msg.createdAt instanceof Date ? msg.createdAt.toISOString() : null,
    groupId: groupId ?? null,
    repliedTo: inboundReply(msg.repliedTo),
    mentions: inboundMentions(msg.mentions),
    attachments,
  }
}

// What a message tells about its author's names (docs/channels.md#cloak-user-names).
// Live server messages carry the username; a forum starter carries the display name or
// the username; a DM carries one of them; history pages carry none.
export function observeMessageAuthor(cache, msg) {
  if (!cache || !validString(msg?.authorId) || !validString(msg?.authorName)) return
  if (msg.isDM === true) cache.observedName(null, msg.authorId, msg.authorName)
  else if (!validString(msg.serverId)) return
  else if (msg.starter === true) cache.observedName(msg.serverId, msg.authorId, msg.authorName)
  else cache.username(msg.serverId, msg.authorId, msg.authorName)
}

// The clicker's names as the server read them at push time. An older backend sends
// null names, as does an unset name, so only a reply carrying the username counts as
// the complete profile.
export function observeInteractionUser(cache, interaction) {
  const user = interaction?.user
  if (!cache || !user || !validString(user.id) || !validString(interaction.userId)
      || normalizedCloakId(user.id) !== normalizedCloakId(interaction.userId)) return
  cache.profile(validString(interaction.serverId) ? interaction.serverId : null,
    interaction.userId, user, user.username != null)
}

// The SDK voice roster has user IDs only; look up names of the current room's
// participants ahead of their utterances (deduplicated and rate-limited by the resolver).
export function prefetchVoiceNames(activeClient, resolver) {
  const connection = activeClient?.voiceConnection?.()
  if (!resolver || !validString(connection?.serverId) || !validString(connection.channelId)) return
  const roster = activeClient.voiceRoster(connection.channelId)
  if (!Array.isArray(roster)) return
  for (const person of roster.slice(0, MAX_VOICE_PARTICIPANTS))
    if (validString(person?.userId) && person.userId !== activeClient.user?.id)
      resolver.prefetch(connection.serverId, person.userId)
}

export function inboundReply(reply) {
  if (reply == null) return null
  if (!validString(reply.messageId) || !validString(reply.authorId)
      || reply.createdAt != null && (!(reply.createdAt instanceof Date)
          || !Number.isFinite(reply.createdAt.getTime())))
    throw inboundError('Cloak returned invalid reply metadata.')
  return {
    messageId: reply.messageId,
    userId: reply.authorId,
    occurredAt: reply.createdAt instanceof Date ? reply.createdAt.toISOString() : null,
    content: validString(reply.content, 4_000) ? reply.content : null,
    // The replied-to author's visible name and username, filled by envelopeWithVisibleNames.
    userDisplayName: null,
    userName: null,
  }
}

export function inboundMentions(mentions) {
  if (!mentions || typeof mentions !== 'object') return []
  const result = []
  const seen = new Set()
  if (Array.isArray(mentions.userIds)) {
    for (const nativeId of mentions.userIds) {
      if (validString(nativeId) && !seen.has(nativeId)) {
        seen.add(nativeId)
        result.push({ kind: 'user', nativeId })
        if (result.length === 100) return result
      }
    }
  }
  if (mentions.everyone === true) result.push({ kind: 'everyone', nativeId: null })
  if (mentions.here === true) result.push({ kind: 'here', nativeId: null })
  return result.slice(0, 100)
}

export function inboundAttachments(msg) {
  const values = Array.isArray(msg?.attachments)
    ? msg.attachments : parseFileRefs(typeof msg?.content === 'string' ? msg.content : '')
  const result = []
  const seen = new Set()
  for (const value of values) {
    if (!validString(value?.fileId) || !validString(value?.name, 255))
      throw inboundError('Cloak returned invalid attachment metadata.')
    if (seen.has(value.fileId))
      throw inboundError('Cloak returned duplicate attachment metadata.')
    if (result.length === 8)
      throw inboundError('Cloak message has too many attachments.', 'too_many_attachments')
    seen.add(value.fileId)
    result.push({ nativeId: value.fileId, fileName: value.name,
      kind: cloakAttachmentKind(value.name), mediaType: null })
  }
  return result
}

export function attachmentMessageContent(content, attachments) {
  if (typeof content !== 'string') return content
  for (const attachment of attachments) {
    content = content.replaceAll(
      `[file:${attachment.nativeId}:${attachment.fileName}]`, '')
  }
  content = content.trim()
  if (content.length > MAX_INBOUND_CONTENT_CHARS) {
    // Like a file over its limit, a message over the limit is not dropped: its start is kept, cut between
    // code points, and the note tells the agent (and so the sender) that the rest never arrived.
    let end = MAX_INBOUND_CONTENT_CHARS - INBOUND_CONTENT_CUT_NOTE.length
    const last = content.charCodeAt(end - 1)
    if (last >= 0xd800 && last <= 0xdbff) end--
    content = content.slice(0, end).trimEnd() + INBOUND_CONTENT_CUT_NOTE
  }
  return content || (attachments.length > 0
    ? '[User sent attachment(s) without accompanying text.]' : content)
}

export function resolveThreadParent(msg, activeClient) {
  if (msg.isDM || msg.postId != null || msg.threadId == null
      || validString(msg.threadParentId)) return msg
  const parentId = activeClient.threadParent(msg.threadId)
  return validString(parentId) ? { ...msg, threadParentId: parentId } : msg
}

// A history cursor (a forum post's, or a disconnect recovery target's), { at, seen }: every row older than `at` was
// read, and of the rows at `at` (a millisecond that more rows can share than one page holds) those named in `seen`, or
// all of them when `seen` is null. History is read oldest first and strictly after a time, so the next page is read
// after the time through which every row was read (just before `at` while `seen` names some of its rows) and skips `seen`.
export const historyCursor = (at) => ({ at, seen: null })
const historyReadThrough = (cursor) => cursor.seen === null ? cursor.at : cursor.at - 1
const historyCursorCovers = (cursor, at, messageId) =>
  at < cursor.at || at === cursor.at && (cursor.seen === null || cursor.seen.has(messageId))

// One wire page of a target's history after `cursor` (see HISTORY_WIRE_PAGE_SIZE; `scope` names a thread or post):
// its unread rows in page order and the cursor after them. A short page is `complete`: nothing after the cursor
// remains, the rest of its millisecond included. A full page of rows already read is `stalled`: one millisecond holds
// a whole page, which no time cursor can pass.
async function readHistoryPage(activeClient, target, cursor, scope, label) {
  const messages = await activeClient.fetchMessages(target.scopeId, target.conversationId, {
    after: new Date(historyReadThrough(cursor)), limit: HISTORY_WIRE_PAGE_SIZE, ...scope,
  })
  if (!Array.isArray(messages) || messages.length > HISTORY_WIRE_PAGE_SIZE)
    throw new Error(`Cloak returned invalid ${label}.`)
  const batch = historyRecoveryBatch(messages, cursor)
  const complete = messages.length < HISTORY_WIRE_PAGE_SIZE
  return { messages: batch.messages, complete, stalled: !complete && batch.messages.length === 0,
    cursor: complete ? historyCursor(batch.cursor.at) : batch.cursor }
}

// The rows of one history page not yet read after `cursor`, oldest first, and the cursor after them.
export function historyRecoveryBatch(messages, cursor) {
  if (!Array.isArray(messages) || !Number.isFinite(cursor?.at)) return { messages: [], cursor }
  const selected = []
  let { at, seen } = cursor
  for (const message of messages) {
    const createdAt = message?.createdAt instanceof Date
      ? message.createdAt.getTime() : NaN
    if (!Number.isFinite(createdAt) || !validString(message.messageId)
        || historyCursorCovers(cursor, createdAt, message.messageId)) continue
    selected.push(message)
    if (createdAt > at) { at = createdAt; seen = new Set() }
    else if (createdAt === at && seen === cursor.seen) seen = new Set(seen)
    if (createdAt === at) seen.add(message.messageId)
  }
  return { messages: selected, cursor: { at, seen } }
}

// A thread's or forum post's activity sort key (both carry lastActiveAt and createdAt).
export function forumPostActivityAt(post) {
  const active = post?.lastActiveAt instanceof Date ? post.lastActiveAt.getTime() : NaN
  if (Number.isFinite(active)) return active
  const created = post?.createdAt instanceof Date ? post.createdAt.getTime() : NaN
  return Number.isFinite(created) ? created : null
}

// The cursor of Cloak's activity-sorted thread and forum-post pages. The server continues from
// the previous page's oldest activity time alone, and rows can share it (or its sub-millisecond
// part), so a page that stopped inside a tie would skip the rest of it. Each page therefore asks
// for everything up to and including that millisecond and counts only rows it has not seen: the
// effective cursor is (activity time, id), and it must strictly advance. Seen IDs are bounded by
// the caller's page limit.
export function createActivityPager(rowId, label) {
  const seen = new Set()
  let previous = Number.POSITIVE_INFINITY
  return {
    // The `before` for the page after `rows` (which must have more).
    next(rows) {
      let fresh = 0
      for (const row of rows) {
        const id = rowId(row)
        if (validString(id) && !seen.has(id)) { seen.add(id); fresh++ }
      }
      const cursorRow = [...rows].reverse().find((row) => row?.pinned !== true) ?? rows.at(-1)
      const cursor = forumPostActivityAt(cursorRow)
      if (cursor === null || fresh === 0 || cursor > previous)
        throw new Error(`Cloak ${label} did not advance its cursor.`)
      previous = cursor
      return new Date(cursor + 1)
    },
  }
}

// Thread and forum-post listings read by activity (most recent first, archived included, 50 rows a
// page) through createActivityPager. visit(rows, hasMore) returns the result, or undefined to read
// the next page; a listing longer than maximumPages is a permanent error.
const THREAD_LISTING = Object.freeze({ rows: 'threads', id: 'threadId', invalid: 'Cloak returned an invalid thread page.' })
const POST_LISTING = Object.freeze({ rows: 'posts', id: 'postId', invalid: 'Cloak returned an invalid forum-post page.' })
async function readActivityListing(listing, label, maximumPages, fetchPage, visit) {
  let before
  const pager = createActivityPager((row) => row?.[listing.id], label)
  for (let pageNumber = 0; pageNumber < maximumPages; pageNumber++) {
    const page = await fetchPage({
      sort: 'activity', includeArchived: true, limit: 50,
      ...(before === undefined ? {} : { before }),
    })
    const rows = page?.[listing.rows]
    if (!Array.isArray(rows) || rows.length > 50 || typeof page.hasMore !== 'boolean')
      throw new Error(listing.invalid)
    const result = visit(rows, page.hasMore)
    if (result !== undefined) return result
    before = pager.next(rows)
  }
  const error = new Error(`Cloak ${label} exceeded its bounded page limit.`)
  error.retryable = false
  throw error
}

export async function findThread(
  activeClient, serverId, parentChannelId, threadId,
  maximumPages = MAX_THREAD_DISCOVERY_PAGES,
) {
  if (!activeClient || typeof activeClient.fetchThreads !== 'function'
      || !validString(serverId) || !validString(parentChannelId) || !validString(threadId)
      || !Number.isSafeInteger(maximumPages) || maximumPages < 1) {
    throw new Error('Invalid Cloak thread-discovery target.')
  }
  return readActivityListing(THREAD_LISTING, 'thread discovery', maximumPages,
    (options) => activeClient.fetchThreads(serverId, parentChannelId, options), (threads, hasMore) => {
      const found = threads.find((thread) => thread?.threadId === threadId)
      if (!found) return hasMore ? undefined : null
      if (found.serverId !== serverId || found.parentChannelId !== parentChannelId)
        throw new Error('Cloak returned a thread under the wrong parent channel.')
      return found
    })
}

export function forumStarterMessage(post, activeClient = null) {
  if (post?.starterMessageId == null || post?.starterContent == null) return null
  if (!validString(post.postId) || !validString(post.serverId)
      || !validString(post.forumChannelId) || !validString(post.starterMessageId)
      || !validString(post.authorId) || typeof post.starterContent !== 'string'
      || post.createdAt != null
        && (!(post.createdAt instanceof Date)
          || !Number.isFinite(post.createdAt.getTime()))) {
    throw inboundError('Cloak returned an invalid forum starter message.')
  }
  const reactToStarter = (reactionId, add) => {
    if (!activeClient || typeof activeClient.reactToStarter !== 'function')
      throw new Error('Cloak forum starter actions are unavailable.')
    return activeClient.reactToStarter(
      post.serverId, post.forumChannelId, post.postId, reactionId, add)
  }
  const mentions = parseMentions(post.starterContent)
  return {
    content: post.starterContent,
    authorId: post.authorId,
    authorName: post.authorName,
    messageId: post.starterMessageId,
    serverId: post.serverId,
    channelId: post.postId,
    isDM: false,
    dmId: null,
    createdAt: post.createdAt,
    repliedTo: null,
    mentions,
    attachments: parseFileRefs(post.starterContent),
    poll: null,
    threadId: null,
    threadParentId: null,
    postId: post.postId,
    forumChannelId: post.forumChannelId,
    starter: true,
    card: null,
    mentionsMe: validString(activeClient?.user?.id)
      && mentions.userIds.includes(activeClient.user.id.replaceAll('-', '').toLowerCase()),
    react: (reactionId) => reactToStarter(reactionId, true),
    unreact: (reactionId) => reactToStarter(reactionId, false),
  }
}

export async function fetchForumRecoveryPosts(
  activeClient, serverId, forumChannelId, minimumActiveAt = null,
  maximumPages = MAX_FORUM_ACTIVITY_RECOVERY_PAGES,
) {
  if (!activeClient || typeof activeClient.fetchForumPosts !== 'function'
      || !validString(serverId) || !validString(forumChannelId)
      || minimumActiveAt != null && !Number.isFinite(minimumActiveAt)
      || !Number.isSafeInteger(maximumPages) || maximumPages < 1) {
    throw new Error('Invalid Cloak forum recovery scan.')
  }
  const posts = []
  const seen = new Set()
  return readActivityListing(POST_LISTING, 'forum recovery scan', maximumPages,
    (options) => activeClient.fetchForumPosts(serverId, forumChannelId, options), (page, hasMore) => {
      for (const post of page) {
        if (validString(post?.postId) && !seen.has(post.postId)) {
          seen.add(post.postId)
          posts.push(post)
        }
      }
      const unpinnedTimes = page
        .filter((post) => post?.pinned !== true)
        .map(forumPostActivityAt)
        .filter((timestamp) => timestamp !== null)
      return !hasMore || minimumActiveAt == null
        || unpinnedTimes.some((timestamp) => timestamp <= minimumActiveAt) ? posts : undefined
    })
}

export async function findForumPost(
  activeClient, serverId, forumChannelId, postId,
  maximumPages = MAX_FORUM_ACTIVITY_RECOVERY_PAGES,
) {
  if (!activeClient || typeof activeClient.fetchForumPosts !== 'function'
      || !validString(serverId) || !validString(forumChannelId) || !validString(postId)
      || !Number.isSafeInteger(maximumPages) || maximumPages < 1) {
    throw new Error('Invalid Cloak forum-post recovery target.')
  }
  return readActivityListing(POST_LISTING, 'forum-post recovery', maximumPages,
    (options) => activeClient.fetchForumPosts(serverId, forumChannelId, options),
    (posts, hasMore) => posts.find((post) => post?.postId === postId) ?? (hasMore ? undefined : null))
}

// A post's starter for recovery. A malformed one (forumStarterMessage's inbound error; it has both a
// starter ID and content) is dropped as live ingestion drops an invalid message and counts as no
// starter, so the caller marks it seen. A starter the post's cursor already covers was judged on an
// earlier pass and is not dropped again.
function recoveredForumStarter(post, activeClient, cursor, dropped) {
  try {
    return forumStarterMessage(post, activeClient)
  } catch (reason) {
    if (reason?.dropReason == null) throw reason
    const createdAt = post.createdAt instanceof Date ? post.createdAt.getTime() : NaN
    if (!Number.isFinite(createdAt) || !historyCursorCovers(cursor, createdAt, post.starterMessageId))
      dropped(reason, validString(post.starterMessageId) ? post.starterMessageId : null)
    return null
  }
}

// One recovery pass over a forum target: lists posts active since the scan floor, ingests each
// one's starter and the history after its cursor, then compacts the target's state. Returns null
// when isCurrent() turns false (the runtime was replaced); errors propagate and leave the floor.
// A post with more history than maximumHistoryPages keeps the cursor it reached and continues on
// the next pass, so a long backlog finishes over several polls instead of failing every poll.
// A malformed starter is handed to dropped() and marked seen; its history and the other posts are
// still recovered. Every other error (listing, history page, cursor) still fails the forum's pass.
export async function recoverForumTarget(activeClient, target, pollStartedAt, {
  isCurrent = () => true, alreadySeen, ingest, dropped,
  maximumHistoryPages = MAX_FORUM_HISTORY_RECOVERY_PAGES,
} = {}) {
  if (!Number.isFinite(pollStartedAt) || typeof alreadySeen !== 'function'
      || typeof ingest !== 'function' || typeof dropped !== 'function'
      || typeof isCurrent !== 'function'
      || !Number.isSafeInteger(maximumHistoryPages) || maximumHistoryPages < 1)
    throw new Error('Invalid Cloak forum recovery pass.')
  let recovered = 0
  let unfinishedCursor = Number.POSITIVE_INFINITY
  const posts = await fetchForumRecoveryPosts(
    activeClient, target.scopeId, target.conversationId, target.scanFloor)
  if (!isCurrent()) return null
  for (const post of posts) {
    if (!isCurrent()) return null
    const activeAt = forumPostActivityAt(post)
    if (activeAt === null) continue
    const previous = target.postCursors.get(post.postId)
      ?? historyCursor(target.scanFloor)
    // A post whose newest activity is the cursor's own millisecond is read again only while
    // rows of that millisecond may remain.
    if (activeAt < previous.at || activeAt === previous.at && previous.seen === null) continue
    let starterObservedAt = null
    if (!target.starterIds.has(post.postId)) {
      const starter = recoveredForumStarter(post, activeClient, previous, dropped)
      const starterAt = starter?.createdAt instanceof Date
        ? starter.createdAt.getTime() : NaN
      if (starter === null || !Number.isFinite(starterAt)
          || historyCursorCovers(previous, starterAt, starter.messageId)) {
        if (post.starterContent != null) target.starterIds.add(post.postId)
      } else {
        const alreadyObserved = alreadySeen(starter.messageId)
        const accepted = alreadyObserved || ingest(starter)
        target.starterIds.add(post.postId)
        starterObservedAt = starterAt
        if (!alreadyObserved && accepted) recovered++
      }
    }
    let cursor = previous
    let historyComplete = false
    for (let historyPage = 0;
      historyPage < maximumHistoryPages; historyPage++) {
      // Advance only through rows actually observed. Post metadata can
      // commit before its history row, and `after` returns the oldest
      // bounded page first; never jump directly to lastActiveAt.
      const page = await readHistoryPage(activeClient, target, cursor, { postId: post.postId }, 'forum history')
      if (!isCurrent()) return null
      for (const message of page.messages) {
        if (alreadySeen(message.messageId)) continue
        if (ingest({ ...message, postId: post.postId,
          forumChannelId: target.conversationId })) recovered++
      }
      if (page.stalled) throw new Error('Cloak forum history recovery did not advance its cursor.')
      cursor = page.cursor
      if (page.complete) {
        historyComplete = true
        break
      }
    }
    if (historyComplete) {
      target.postCursors.set(post.postId, starterObservedAt !== null && starterObservedAt > cursor.at
        ? historyCursor(starterObservedAt) : cursor)
    } else {
      // Every full page advanced the cursor past `previous`. Rows after it, and the rest of its
      // millisecond, are read on the next pass, oldest first, so none is skipped or repeated.
      target.postCursors.set(post.postId, cursor)
      unfinishedCursor = Math.min(unfinishedCursor, historyReadThrough(cursor))
    }
  }
  if (!isCurrent()) return null
  // The floor stays below an unfinished post's unread rows: that post's activity is newer, so
  // the next listing still returns it and compaction keeps its cursor.
  compactForumRecoveryState(target, posts,
    Math.min(pollStartedAt - FORUM_POLL_OVERLAP_MS, unfinishedCursor))
  return { postCount: posts.length, recovered }
}

export function compactForumRecoveryState(target, posts, nextScanFloor) {
  if (!(target?.postCursors instanceof Map) || !(target?.starterIds instanceof Set)
      || !Number.isFinite(target.scanFloor) || !Array.isArray(posts)
      || !Number.isFinite(nextScanFloor)) {
    throw new Error('Invalid Cloak forum recovery state.')
  }
  const floor = Math.max(target.scanFloor, nextScanFloor)
  const activePostIds = new Set()
  for (const post of posts) {
    const activeAt = forumPostActivityAt(post)
    if (validString(post?.postId) && activeAt !== null && activeAt > floor)
      activePostIds.add(post.postId)
  }
  for (const [postId, cursor] of target.postCursors) {
    // Keep every post still inside the overlap window, even if its message row
    // is lagging behind newer post metadata. Once that window closes, the
    // target-wide floor is the authoritative fallback and per-post state is
    // redundant.
    if (historyReadThrough(cursor) <= floor && !activePostIds.has(postId)) {
      target.postCursors.delete(postId)
      target.starterIds.delete(postId)
    }
  }
  for (const postId of target.starterIds) {
    if (!target.postCursors.has(postId) && !activePostIds.has(postId))
      target.starterIds.delete(postId)
  }
  target.scanFloor = floor
}

export function cloakAttachmentKind(fileName) {
  if (typeof fileName !== 'string') return 'file'
  const extension = /(?:\.([^.]+))?$/.exec(fileName.trim())?.[1]?.toLowerCase()
  if (['jpg', 'jpeg', 'png', 'gif', 'webp', 'avif', 'bmp', 'ico'].includes(extension))
    return 'image'
  if (['mp4', 'm4v', 'webm', 'ogv', 'mov'].includes(extension)) return 'video'
  if (['mp3', 'wav', 'ogg', 'oga', 'opus', 'flac', 'aac', 'm4a'].includes(extension))
    return 'audio'
  return 'file'
}

// Control commands become the generic `command` event (name plus optional argument);
// the server's registry resolves the name. Turn commands and templates stay messages.
export function controlEnvelope(msg, groupId, name, argument = null) {
  return { ...inboundEnvelope(msg, groupId), kind: 'command', commandName: name, content: argument }
}

// A natively registered turn command (for example /init) is delivered as its text, so
// it is ordered, edited and authorized exactly like the message it replaces.
export function commandMessageText(name, argument = null) {
  return argument === null ? `/${name}` : `/${name} ${argument}`
}

export function commandEnvelope(msg, groupId, command, argument = null) {
  return command.kind === 'turn'
    ? inboundEnvelope({ ...msg, content: commandMessageText(command.name, argument) }, groupId)
    : controlEnvelope(msg, groupId, command.name, argument)
}

// What the bridge refuses before it can deliver it still gets an answer, after Core has authorized the sender: a
// command event under a reserved name whose argument is only the reason. Nothing the person wrote is carried.
export const REJECTED_COMMAND = 'harness-rejected'

export function rejectionEnvelope(msg, groupId, reason) {
  // The address, sender and message identity of the refused message; its content and files are left out.
  return { ...inboundEnvelope({ ...msg, content: 'x', attachments: [] }, groupId), kind: 'command',
    commandName: REJECTED_COMMAND, content: reason, repliedTo: null, mentions: [], attachments: [] }
}

export function commandArgumentLimit(command) {
  return command.kind === 'turn'
    ? MAX_INBOUND_CONTENT_CHARS - command.name.length - 2 : MAX_CONTROL_ARGUMENT_CHARS
}

// Native registration is global per bot client: the server's built-ins are registered;
// templates are resolved by the server from "/name args" message text instead.
export function registerNativeCommands(registry, commands, emitCommand) {
  for (const command of commands.values()) {
    const option = command.option
      ? { name: command.option.name, description: command.option.description, type: 'string', required: false }
      : null
    registry.register(
      { name: command.name, description: command.description, ...(option ? { options: [option] } : {}) },
      (context) => emitCommand(context.message, command, option ? context.getString(option.name) : null))
  }
}

function registeredControl(content, commands) {
  if (typeof content !== 'string') return null
  const match = /^\/([a-z0-9_-]{1,32})(?:\s|$)/i.exec(content)
  const command = match ? commands.get(match[1].toLowerCase()) : null
  return command?.kind === 'control' ? command : null
}

export function parseDirectControl(content, commands) {
  const command = registeredControl(content, commands)
  if (!command) return null
  const match = /^\/[a-z0-9_-]{1,32}(?:\s+(.*))?\s*$/i.exec(content)
  if (!match) return null
  const argument = match[1]?.trim() || null
  if (argument !== null && argument.length > MAX_CONTROL_ARGUMENT_CHARS) return null
  if (!command.option && argument !== null) return null
  return { name: command.name, argument }
}

export function isRegisteredControlText(content, commands) {
  return registeredControl(content, commands) !== null
}

export function parseRecoveredServerControl(content, commands) {
  if (!isRegisteredControlText(content, commands)) return null
  return parseDirectControl(content, commands) ?? { name: 'help', argument: null }
}

export function splitForSend(content, maximumBytes = MAX_SEND_CHUNK_BYTES) {
  if (!validString(content, MAX_PROJECTED_CONTENT_CHARS) || !Number.isInteger(maximumBytes)
      || maximumBytes < 1) throw new Error('Invalid Cloak outbound content.')
  if (Buffer.byteLength(content, 'utf8') <= maximumBytes) return [content]
  // Greedy split at code point boundaries. validString admits only well-formed UTF-16, so a high
  // surrogate always starts a 4-byte pair.
  const chunks = []
  let start = 0
  let chunkBytes = 0
  for (let index = 0; index < content.length;) {
    const unit = content.charCodeAt(index)
    const units = unit >= 0xD800 && unit <= 0xDBFF ? 2 : 1
    const bytes = units === 2 ? 4 : unit < 0x80 ? 1 : unit < 0x800 ? 2 : 3
    if (bytes > maximumBytes)
      throw new Error('Cloak outbound byte ceiling cannot contain one Unicode character.')
    if (chunkBytes > 0 && chunkBytes + bytes > maximumBytes) {
      chunks.push(content.slice(start, index)); start = index; chunkBytes = 0
    }
    chunkBytes += bytes
    index += units
  }
  chunks.push(content.slice(start))
  return chunks
}

export function nativeSendProjection(command) {
  validateSendCommand(command)
  const userIds = command.conversationKind === 'group'
    ? [...new Set(command.mentions.map((mention) => mention.nativeId))] : []
  const prefix = userIds.length > 0
    ? `${userIds.map((nativeId) => userMention(nativeId)).join(' ')} ` : ''
  return {
    content: `${prefix}${command.content}`,
    mentions: userIds.map((userId) => ({ userId })),
    replyTo: command.replyTo == null ? null : {
      messageId: command.replyTo.messageId,
      authorId: command.replyTo.userId,
      createdAt: new Date(command.replyTo.occurredAt),
    },
  }
}

function presentationSection(section, content = section.content) {
  return `${section.heading}\n${content}`
}

function withEllipsis(value, maximum) {
  if (value.length <= maximum) return value
  if (maximum <= 1) return '…'.slice(0, maximum)
  let end = maximum - 1
  const preceding = value.charCodeAt(end - 1)
  const following = value.charCodeAt(end)
  if (preceding >= 0xD800 && preceding <= 0xDBFF
      && following >= 0xDC00 && following <= 0xDFFF) end--
  return `${value.slice(0, end)}…`
}

// The same words as Core's fallback text (ChannelPresentationContract.QuestionFallback), except
// that a card has a button where the text explains "skip".
function questionDescription(question) {
  if (question.choices.length === 0)
    return `${question.prompt}\n\nReply to this message with your answer, or use the button below.`
  const lines = [question.prompt, '']
  question.choices.forEach((choice, index) => {
    lines.push(`${index + 1}. ${choice.label}${choice.description == null
      ? '' : ` — ${choice.description}`}`)
  })
  const numbers = question.allowMultiple ? 'one or more numbers separated by commas' : 'one number'
  lines.push('', `Answer with ${numbers} as the next message here, or ${question.allowCustomResponse
    ? 'reply to this message in your own words' : 'as a reply to this message'}.`)
  return lines.join('\n')
}

function questionComponents(question) {
  const selectionId = `harness:q:${question.allowMultiple ? 'many' : 'one'}:${question.id}`
  const rows = question.choices.length === 0 ? [] : [{
    type: 'row',
    components: [{
      type: 'select',
      customId: selectionId,
      placeholder: question.allowMultiple ? 'Choose one or more' : 'Choose one',
      minValues: 1,
      maxValues: question.allowMultiple ? question.choices.length : 1,
      options: question.choices.map((choice) => ({
        label: withEllipsis(choice.label, 100),
        value: choice.id,
        ...(choice.description == null ? {}
          : { description: withEllipsis(choice.description, 100) }),
      })),
    }],
  }]
  const buttons = []
  if (question.allowCustomResponse) buttons.push({ type: 'button', style: 'secondary', label: 'Type an answer',
    customId: `harness:q:custom:${question.id}` })
  if (question.allowSkip) buttons.push({ type: 'button', style: 'secondary', label: 'Skip',
    customId: `harness:q:skip:${question.id}` })
  if (buttons.length > 0) rows.push({ type: 'row', components: buttons })
  return rows
}

function presentationDescription(presentation) {
  if (presentation.question) {
    const description = questionDescription(presentation.question)
    return description.length <= 2_048 ? description : null
  }
  const required = presentation.sections
    .filter((section) => section.kind !== 'reasoning')
    .map((section) => presentationSection(section)).join('\n\n')
  if (required.length > 2_048) return null
  const reasoning = presentation.sections
    .filter((section) => section.kind === 'reasoning')
    .map((section) => presentationSection(section)).join('\n\n')
  if (!reasoning) return required
  const separator = required ? '\n\n' : ''
  if (reasoning.length + separator.length + required.length <= 2_048)
    return `${reasoning}${separator}${required}`
  const budget = 2_048 - separator.length - required.length
  if (budget < 40) return required
  return `${withEllipsis(reasoning, budget)}${separator}${required}`
}

function presentationMetric(metric) {
  const current = metric.current.toLocaleString('en-US')
  if (metric.maximum == null) return `${metric.label}: ${current} ${metric.unit}`
  const percentage = metric.current / metric.maximum * 100
  const formatted = percentage === 0 ? '0' : percentage.toFixed(1).replace(/\.0$/, '')
  return `${metric.label}: ${current} / ${metric.maximum.toLocaleString('en-US')} ${metric.unit} (${formatted}%)`
}

export function cloakCardProjection(command, native = null, subconversationKind = 'thread') {
  validateSendCommand(command)
  const presentation = validatePresentation(command.presentation)
  // A card cannot carry files or the note that lists skipped ones; the text path carries both.
  if (presentation == null || (command.attachments ?? []).length > 0
      || (command.skippedAttachments ?? []).length > 0) return null
  native ??= nativeSendProjection(command)
  const description = presentationDescription(presentation)
  if (!description) return null
  const metricFooter = presentation.metrics.map(presentationMetric).join(' • ')
  const footerText = [metricFooter, presentation.footer].filter(Boolean).join(' • ')
  const boundedFooter = withEllipsis(footerText, 256)
  const color = {
    neutral: '#64748b', informational: '#3b82f6', success: '#22c55e',
    warning: '#f59e0b', error: '#ef4444',
  }[presentation.tone]
  const card = {
    // Cloak uses this for search, notifications, quoting, exports, and clients
    // without card rendering. Preserve Core's complete canonical fallback.
    content: native.content,
    embed: {
      title: presentation.title,
      description,
      color,
      ...(boundedFooter ? { footer: { text: boundedFooter } } : {}),
    },
    ...(presentation.question ? { components: questionComponents(presentation.question) } : {}),
    ...(validString(command.groupId) ? { groupId: command.groupId } : {}),
    ...(native.mentions.length > 0 ? { mentions: native.mentions } : {}),
    ...(native.replyTo ? { replyTo: native.replyTo } : {}),
    ...(command.threadId == null ? {}
      : subconversationKind === 'post'
        ? { postId: command.threadId } : { threadId: command.threadId }),
  }
  try {
    assertCardMessage(card)
    encodeBotEmbed(card.embed)
  } catch (reason) {
    if (reason instanceof CloakEmbedError || reason instanceof CloakComponentError) return null
    throw reason
  }
  return card
}

export function canSendServerCard(activeClient, serverId) {
  if (!activeClient || !validString(serverId)) return false
  const permissions = activeClient.permissions?.(serverId)
  return permissions == null || activeClient.can?.('embed_link', serverId) === true
}

export function groupSendOptions(command, native = null, subconversationKind = 'thread') {
  const groupId = validString(command.groupId) ? command.groupId : null
  const threadId = validString(command.threadId) ? command.threadId : null
  const mentions = native?.mentions?.length > 0 ? native.mentions : null
  const replyTo = native?.replyTo ?? null
  return groupId === null && threadId === null && mentions === null && replyTo === null
    ? undefined : {
    ...(groupId === null ? {} : { groupId }),
    ...(threadId === null ? {} : subconversationKind === 'post'
      ? { postId: threadId } : { threadId }),
    ...(mentions === null ? {} : { mentions }),
    ...(replyTo === null ? {} : { replyTo }),
  }
}

function forumParentKey(scopeId, conversationId) {
  return JSON.stringify([scopeId, conversationId])
}

export async function resolveSubconversationKind(command, activeClient = client, knownForumParents = forumParentKeys) {
  if (!validString(command?.threadId)) return null
  if (!validString(command.scopeId) || !validString(command.conversationId)
      || !activeClient) throw new Error('Invalid Cloak subconversation target.')
  if (activeClient.postParent?.(command.threadId) === command.conversationId)
    return 'post'
  if (activeClient.threadParent?.(command.threadId) === command.conversationId) return 'thread'
  if (activeClient.capabilities?.()?.resolveContainer === true) {
    const container = await activeClient.resolveContainer(command.scopeId, command.threadId)
    if (!container || container.parentChannelId !== command.conversationId
        || !['thread', 'post'].includes(container.kind))
      throw new Error('Cloak subconversation does not belong to the configured parent.')
    return container.kind
  }
  if (knownForumParents.has(forumParentKey(command.scopeId, command.conversationId))) return 'post'
  let channel = activeClient.getChannel?.(command.scopeId, command.conversationId)
  if (!channel && typeof activeClient.fetchChannels === 'function') {
    const channels = await activeClient.fetchChannels(command.scopeId)
    if (!Array.isArray(channels))
      throw new Error('Cloak returned invalid channel metadata.')
    channel = channels.find((candidate) => candidate.id === command.conversationId)
  }
  if (channel?.type === ChannelType.FORUM) return 'post'
  if (channel?.type === ChannelType.TEXT) return 'thread'
  throw new Error('Cloak could not resolve the subconversation parent type.')
}

export function interactionInboundEnvelope(interaction, content, activeClient) {
  if (!interaction || !validString(interaction.id) || !validString(interaction.messageId)
      || !validString(interaction.userId) || !validString(interaction.channelId)
      || interaction.serverId != null && !validString(interaction.serverId)
      || interaction.threadId != null && !validString(interaction.threadId)
      || interaction.postId != null && !validString(interaction.postId)
      || interaction.threadId != null && interaction.postId != null
      || !validString(content, MAX_INBOUND_CONTENT_CHARS)
      || interaction.createdAt != null
        && (!(interaction.createdAt instanceof Date)
          || !Number.isFinite(interaction.createdAt.getTime()))) {
    throw inboundError('Cloak did not provide a valid interaction.')
  }
  const direct = interaction.serverId == null
  const childId = direct ? null : interaction.postId ?? interaction.threadId ?? null
  const conversationId = interaction.postId != null
    ? interaction.parentChannelId ?? activeClient.postParent(interaction.postId)
    : interaction.threadId != null
      ? interaction.parentChannelId ?? activeClient.threadParent(interaction.threadId) : interaction.channelId
  if (!validString(conversationId))
    throw inboundError('Cloak did not provide a complete interaction address.',
      'invalid_native_address')
  // Core names a question by its GUID: an ask_user question in the 32-digit form (its tool
  // execution), an MCP elicitation in the hyphenated form. Core parses and checks either.
  const clicker = interaction.user != null && validString(interaction.user.id)
    && normalizedCloakId(interaction.user.id) === normalizedCloakId(interaction.userId)
  const questionId = typeof interaction.customId === 'string'
    ? /^harness:q:(?:one|many|modal|skip):([0-9a-f]{12}[1-5][0-9a-f]{3}[89ab][0-9a-f]{15}|[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12})$/i
      .exec(interaction.customId)?.[1] : null
  if (interaction.customId != null && !questionId)
    throw inboundError('Cloak did not provide a valid Harness question identity.')
  return {
    type: 'inbound', eventKey: `interaction:${interaction.id}`, kind: 'message',
    messageId: `interaction:${interaction.id}`,
    ...(questionId ? { questionId } : {}),
    scopeId: interaction.serverId,
    conversationId,
    threadId: childId,
    conversationKind: direct ? 'direct' : 'group',
    userId: interaction.userId,
    // The clicker's names as the server read them at push time (nickname is null in a DM).
    userDisplayName: clicker ? visibleName(interaction.user, direct) : null,
    userName: clicker ? cleanName(interaction.user.username) : null,
    content,
    occurredAt: interaction.createdAt instanceof Date
      ? interaction.createdAt.toISOString() : null,
    groupId: activeClient.messageLocation?.(interaction.messageId)?.groupId ?? null,
    repliedTo: null,
    mentions: [],
    attachments: [],
  }
}

export function questionSelectionContent(values, customId, message = null) {
  if (!Array.isArray(values) || values.length === 0) return null
  const select = message?.card?.components?.flatMap((row) => row.components ?? [])
    .find((component) => component.type === 'select' && component.customId === customId)
  if (!select) return values.join(', ')
  const labels = values.map((value) =>
    select.options?.find((option) => option.value === value)?.label)
  if (labels.some((label) => !validString(label, 100))) return values.join(', ')
  return values.length === 1 ? labels[0] : `Selected options: ${labels.join('; ')}`
}

export function questionTextContent(fields) {
  // The SDK also supports dropdown arrays; Harness's answer modal is text-only.
  const answer = typeof fields?.answer === 'string' ? fields.answer.trim() : null
  if (!validString(answer, 4_000)) throw inboundError('Invalid custom question response.')
  return answer
}

// The free-text answer form of a question card's "Type an answer" button.
async function showCustomResponseModal(interaction, customId) {
  const questionId = customId.slice('harness:q:custom:'.length)
  if (!validString(questionId, 50)) throw inboundError('Invalid question interaction.')
  await interaction.showModal({
    title: 'Your answer',
    customId: `harness:q:modal:${questionId}`,
    inputs: [{ customId: 'answer', label: 'Answer', style: 'paragraph',
      required: true, minLength: 1, maxLength: 4_000 }],
  })
}

export function questionInteractionAllowed(interaction, ownCard = null) {
  if (!interaction || !validString(interaction.userId)) return false
  // Harness questions are responses to an inbound turn. The own-message echo
  // therefore identifies the intended answerer through its native reply target.
  // DMs have exactly one peer and legacy messages can lack reply timestamps; a
  // server card with an echo but no target fails closed rather than letting any
  // visible member consume the controls. After a restart, Core's durable route
  // allowlist remains the authority because the bounded echo cache is absent.
  if (!ownCard) return true
  const recipient = ownCard.repliedTo?.authorId
  if (!validString(recipient)) return ownCard.isDM === true
  return recipient === interaction.userId
}

function isHarnessQuestionCard(message, botId = null) {
  return message != null
    && validString(message.messageId)
    && (botId == null || message.authorId === botId)
    && message.card?.components?.some((row) => row.components?.some(
      (component) => typeof component.customId === 'string'
        && component.customId.startsWith('harness:q:'))) === true
}

/**
 * The edit that retires a Harness question card: its text and embed without the controls (Cloak
 * removes a used card's controls this way). With an outcome from Core, the outcome also becomes
 * the embed's footer and the text's last paragraph, so the card says what became of its question.
 */
export function retiredQuestionCard(message, outcome = null) {
  const embed = message?.card?.embeds?.[0]
  const content = typeof message?.content === 'string' ? message.content : ''
  if (outcome == null) return { content, ...(embed ? { embed } : {}), components: [] }
  const line = withEllipsis(outcome, 256)
  return {
    content: content.endsWith(`\n\n${line}`) || content === line ? content : content ? `${content}\n\n${line}` : line,
    ...(embed ? { embed: { ...embed, footer: { text: line } } } : {}),
    components: [],
  }
}

/** Whether a card already shows this retirement (no Harness controls, the outcome as its footer or last paragraph). */
export function questionCardRetired(message, outcome) {
  if (isHarnessQuestionCard(message)) return false
  const line = withEllipsis(outcome, 256)
  const embed = message?.card?.embeds?.[0]
  return embed ? embed.footer?.text === line : typeof message?.content === 'string' && message.content.endsWith(line)
}

export function validQuestionRetireCommand(command) {
  const direct = command?.conversationKind === 'direct'
  return command != null && validString(command.operationId, 100)
    && (direct || command.conversationKind === 'group')
    && validString(command.messageId) && validString(command.conversationId)
    && validString(command.questionId, 50) && validString(command.outcome, 1_000)
    && (direct ? command.scopeId == null && command.threadId == null && command.groupId == null && validString(command.targetUserId)
      : validString(command.scopeId) && command.targetUserId == null
        && (command.threadId == null || validString(command.threadId))
        && (command.groupId == null || validString(command.groupId)))
    && (command.sentAt == null || validString(command.sentAt, 100) && Number.isFinite(Date.parse(command.sentAt)))
}

/**
 * Retires one of this bot's question cards for Core (a question that is no longer open), by the
 * same edit as a used card: cached, or found again in the conversation's history after a restart.
 * Idempotent; a card that is gone, or never was a card of this bot, cannot be retired (not retryable).
 */
export async function retireQuestionCard(command, activeClient, state = null, subconversationKind = 'thread') {
  const botId = activeClient?.user?.id
  if (!validString(botId)) throw new Error('Cloak client is not ready.')
  let message = state?.cards.get(command.messageId) ?? state?.echoes.get(command.messageId) ?? null
  if (!message) {
    const messages = await fetchActivityMessages({
      conversationKind: command.conversationKind, scopeId: command.scopeId ?? null,
      conversationId: command.conversationId, threadId: command.threadId ?? null,
      groupId: command.groupId ?? null, messageId: command.messageId,
      userId: command.targetUserId ?? botId, occurredAt: command.sentAt ?? null,
    }, activeClient, subconversationKind)
    message = Array.isArray(messages)
      ? messages.find((candidate) => candidate?.messageId === command.messageId && candidate.authorId === botId) ?? null
      : null
  }
  if (!message || message.authorId !== botId) {
    const error = new Error('Cloak could not find the question card in its conversation.')
    error.retryable = false
    throw error
  }
  // A card's controls name its question; a card of another question is never edited.
  const named = message.card?.components?.flatMap((row) => row.components ?? [])
    .map((component) => component.customId).filter((id) => typeof id === 'string' && id.startsWith('harness:q:')) ?? []
  if (named.some((id) => !id.endsWith(`:${command.questionId}`))) {
    const error = new Error('The Cloak message is a card of another question.')
    error.retryable = false
    throw error
  }
  if (!questionCardRetired(message, command.outcome)) {
    const edit = retiredQuestionCard(message, command.outcome)
    if (message.card) await message.editCard(edit)
    else await message.edit(edit.content)
  }
  state?.cards.delete(command.messageId)
  state?.echoes.delete(command.messageId)
}

export async function fetchQuestionCard(interaction, activeClient, limit = 100) {
  if (!interaction || !activeClient || !validString(interaction.messageId)
      || !validString(interaction.userId) || !validString(interaction.channelId)
      || interaction.serverId != null && !validString(interaction.serverId)
      || interaction.threadId != null && !validString(interaction.threadId)
      || interaction.postId != null && !validString(interaction.postId)
      || interaction.threadId != null && interaction.postId != null
      || !Number.isInteger(limit) || limit < 1 || limit > 500) return null
  const botId = activeClient.user?.id
  if (!validString(botId)) return null
  let messages
  // SDK 0.7.1 still decodes a container's parent as its own child ID in fetchMessage,
  // breaking action closures. Parent-addressed history remains authoritative.
  if (activeClient.capabilities?.()?.fetchMessage === true
      && interaction.threadId == null && interaction.postId == null) {
    try {
      messages = [await fetchPointMessage(activeClient, interaction.serverId,
        interaction.channelId, interaction.messageId, interaction.userId)]
    } catch (reason) {
      if (reason instanceof CloakActionError && reason.code === -5) return null
      throw reason
    }
  } else if (interaction.serverId == null) {
    messages = await activeClient.fetchDmMessages(interaction.userId, { limit })
  } else {
    let parentId = interaction.channelId
    const options = { limit }
    if (interaction.postId != null) {
      parentId = activeClient.postParent?.(interaction.postId)
      if (!validString(parentId)) return null
      options.postId = interaction.postId
    } else if (interaction.threadId != null) {
      parentId = activeClient.threadParent?.(interaction.threadId)
      if (!validString(parentId)) return null
      options.threadId = interaction.threadId
    }
    messages = await activeClient.fetchMessages(
      interaction.serverId, parentId, options)
  }
  return Array.isArray(messages)
    ? messages.find((message) => message.messageId === interaction.messageId
        && isHarnessQuestionCard(message, botId)) ?? null
    : null
}

async function fetchPointMessage(activeClient, serverId, channelId, messageId, peerId) {
  try { return await activeClient.fetchMessage(serverId, channelId, messageId) }
  catch (reason) {
    // SDK 0.7.1 still does not seed its DM-peer map from an interaction after restart.
    // Initialize that read-only session route through the public history API;
    // do not retry transport failures or definite server denials.
    if (serverId !== null || !validString(peerId)
        || !(reason instanceof Error)
        || !/^\[cloak-sdk\] fetchMessage: the peer of dm .+ is unknown to this session;/.test(reason.message))
      throw reason
    await activeClient.fetchDmMessages(peerId, { limit: 1 })
    return activeClient.fetchMessage(serverId, channelId, messageId)
  }
}

export async function recoverQuestionCardWithCache(interaction, activeClient, state) {
  const id = interaction.messageId
  const remembered = state.cards.get(id)
  if (remembered) return remembered
  if (state.pending.has(id)) return state.pending.get(id)
  if (state.attempts.has(id)) return null
  if (state.pending.size >= 16) {
    state.onError('Cloak question history recovery is busy; retry the response shortly.')
    return null
  }
  if (state.attempts.size >= MAX_RECENT_MESSAGES)
    state.attempts.delete(state.attempts.values().next().value)
  state.attempts.add(id)
  const recovery = fetchQuestionCard(interaction, activeClient)
    .then((message) => {
      if (message) state.remember(message)
      return state.cards.get(id) ?? null
    })
    .catch((reason) => {
      // Cache successful negative lookups, not failed reads. A later human
      // click may retry; concurrent clicks still share the in-flight read.
      state.attempts.delete(id)
      state.onError(`Cloak question history recovery failed: ${safeError(reason)}`)
      return null
    })
    .finally(() => state.pending.delete(id))
  state.pending.set(id, recovery)
  return recovery
}

// One serial chain. Commands and the bridge's internal work (internalMaximum > 0) are admitted
// against separate bounds, so neither can starve the other of admission.
export function createBoundedSerialQueue(maximum, internalMaximum = 0) {
  if (!Number.isSafeInteger(maximum) || maximum < 1
      || !Number.isSafeInteger(internalMaximum) || internalMaximum < 0)
    throw new Error('Invalid Cloak command queue limit.')
  let chain = Promise.resolve()
  let pending = 0
  let internalPending = 0
  let closed = false
  const latest = new Map()
  const admit = (internal) => {
    if (closed) {
      const reason = new Error('Cloak command queue is closed; this operation was not dispatched.')
      reason.retryable = true
      throw reason
    }
    if (internal ? internalPending >= internalMaximum : pending >= maximum) {
      const reason = new Error(internal
        ? 'Cloak internal work queue is full; this operation was not dispatched.'
        : 'Cloak command queue is full; this operation was not dispatched.')
      reason.retryable = true
      throw reason
    }
  }
  const queue = {
    // The bridge's own lifecycle work (room loss, reconnect, rejoin, follow reconcile).
    runInternal(work) {
      try { admit(true) } catch (reason) { return Promise.reject(reason) }
      internalPending++
      const result = chain.then(() => {
        if (closed) {
          const reason = new Error('Cloak command queue closed before this operation was dispatched.')
          reason.retryable = true
          throw reason
        }
        return work()
      }).finally(() => { internalPending-- })
      chain = result.catch(() => {})
      return result
    },
    run(work, coalesce = null) {
      try { admit(false) } catch (reason) { return Promise.reject(reason) }
      pending++
      const ticket = coalesce ? {} : null
      if (coalesce) latest.set(coalesce.key, ticket)
      const result = chain.then(() => {
        if (closed) {
          const reason = new Error('Cloak command queue closed before this operation was dispatched.')
          reason.retryable = true
          throw reason
        }
        return coalesce && latest.get(coalesce.key) !== ticket
          ? coalesce.superseded() : work()
      }).finally(() => {
        pending--
        if (coalesce && latest.get(coalesce.key) === ticket) latest.delete(coalesce.key)
      })
      // Keep one failed operation from poisoning subsequent independent work.
      chain = result.catch(() => {})
      return result
    },
    close() { closed = true },
    async settled() { await chain },
  }
  return queue
}

function enqueueTyping(command) {
  try {
    validateTypingCommand(command)
    return sendQueue.run(() => handleTyping(command), {
      // indicatorId correlates this call; stateId identifies the stable desired
      // indicator across reconciliations. Only queued, transient typing is coalesced.
      key: command.stateId ?? command.indicatorId,
      superseded: () => emit({ type: 'typing_result', indicatorId: command.indicatorId,
        succeeded: true, superseded: true }),
    })
  } catch (reason) { return Promise.reject(reason) }
}

export function classifySendError(reason, mayHaveDispatched = true) {
  const error = safeError(reason)
  if (reason instanceof CloakSendTimeoutError || reason?.indeterminate === true)
    return { outcome: 'indeterminate', error }
  if (reason instanceof CloakComponentError || reason instanceof CloakEmbedError)
    return { outcome: 'failed', error }
  if (/no conversation key|key.*not.*available|key acquisition/i.test(error))
    return { outcome: 'retryable', error }
  if (reason && typeof reason === 'object' && Number.isInteger(reason.code))
    return { outcome: 'rejected', error, rejectionCode: reason.code }
  if (Number.isInteger(reason?.status)
      && (reason.status === 0 || reason.status === 429 || reason.status >= 500))
    return { outcome: mayHaveDispatched ? 'indeterminate' : 'retryable', error }
  // A raw transport.send rejection does not prove zero bytes were written.
  return { outcome: mayHaveDispatched ? 'indeterminate' : 'failed', error }
}

async function readOutboundAttachment(attachment) {
  const path = resolve(attachment.path)
  const rel = relative(mediaRoot, path)
  if (!rel || rel.startsWith('..') || resolve(mediaRoot, rel) !== path)
    throw new Error('Cloak outbound attachment escaped its private spool.')
  const stat = await lstat(path)
  if (!stat.isFile() || stat.isSymbolicLink() || stat.size !== attachment.byteLength
      || outboundAttachmentLimits == null || stat.size > outboundAttachmentLimits.maxFileBytes)
    throw new Error('Cloak outbound attachment spool is invalid.')
  const bytes = await readFile(path)
  if (bytes.length !== attachment.byteLength)
    throw new Error('Cloak outbound attachment changed while being read.')
  return { name: attachment.fileName, bytes,
    ...(attachment.mediaType == null ? {} : { contentType: attachment.mediaType }) }
}

export function validateSendReceipt(message, command, activeClient) {
  const direct = command.conversationKind === 'direct'
  const child = command.threadId ?? null
  if (!validString(message?.messageId) || message.authorId !== activeClient.user.id
      || !(message.createdAt instanceof Date) || !Number.isFinite(message.createdAt.getTime())
      || message.isDM !== direct
      || (direct ? message.serverId != null || message.channelId !== command.conversationId
        : message.serverId !== command.scopeId
          || message.channelId !== (child ?? command.conversationId)))
    throw new CloakSendTimeoutError('Cloak returned an invalid or mismatched send receipt.', {
      serverId: command.scopeId ?? null, channelId: command.conversationId,
    })
  return message.messageId
}

export async function executeSend(command, activeClient, readAttachment = readOutboundAttachment) {
  if (!activeClient?.user) throw new Error('Cloak client is not ready.')
  validateSendCommand(command)
  let dispatched = false
  let remoteAttempted = false
  let externalMessageId = null
  // An elapsed budget on the monotonic clock (a wall-clock step cannot end it early), in whole
  // milliseconds as timers and the SDK's ackTimeoutMs require.
  const deadline = performance.now() + 100_000
  const acknowledgement = () => {
    const remaining = Math.floor(deadline - performance.now())
    if (remaining <= 0) throw new CloakSendTimeoutError(
      'Cloak delivery exceeded its acknowledgement budget.', {
        serverId: command.scopeId ?? null, channelId: command.conversationId,
      })
    return { ack: true, ackTimeoutMs: Math.min(15_000, remaining) }
  }
  const accept = (message) => {
    dispatched = true
    const id = validateSendReceipt(message, command, activeClient)
    externalMessageId ??= id
  }
  try {
    const native = nativeSendProjection(command)
    const subconversationKind = command.conversationKind === 'group'
      ? await resolveSubconversationKind(command, activeClient) : null
    const card = cloakCardProjection(command, native, subconversationKind ?? 'thread')
    if (card && (command.conversationKind === 'direct'
      || canSendServerCard(activeClient, command.scopeId))) {
      remoteAttempted = true
      if (command.conversationKind === 'direct')
        accept(await activeClient.sendCardDM(command.targetUserId, { ...card, ...acknowledgement() }))
      else accept(await activeClient.sendCard(command.scopeId, command.conversationId,
        { ...card, ...acknowledgement() }))
      return { outcome: 'sent', externalMessageId }
    }
    const attachments = command.attachments ?? []
    const skipped = [...(command.skippedAttachments ?? [])]
    let chunks = splitForSend(withSkippedAttachmentNote(native.content, skipped))
    let index = 0
    // One files message: with text, it is the reply's first message and carries its reply reference and mentions.
    // Returns false when the owner's tier refused an upload as too large: nothing was sent, and the text names the files.
    const sendFileMessage = async (list, files, text) => {
      // SDK 0.7.1's signal still bounds uploads, not the subsequent queued send. Keep
      // time for its receipt; never race an un-cancellable send then retry it.
      const signal = AbortSignal.timeout(Math.max(1, Math.floor(deadline - performance.now()) - 15_000))
      const first = text === undefined ? null : native
      const caption = text === undefined ? {} : { text }
      const dispatchedBefore = dispatched
      remoteAttempted = true
      try {
        if (command.conversationKind === 'direct') {
          accept(await activeClient.sendFilesDM(command.targetUserId, files, {
            ...acknowledgement(), signal, ...caption, ...(first?.replyTo ? { replyTo: first.replyTo } : {}),
          }))
        } else {
          accept(await activeClient.sendFiles(command.scopeId, command.conversationId, files, {
            ...acknowledgement(), signal,
            ...(groupSendOptions(command, first, subconversationKind) ?? {}), ...caption,
          }))
        }
        return true
      } catch (reason) {
        if (dispatched !== dispatchedBefore || !uploadRefusedAsTooLarge(reason)) throw reason
        const errorCode = /^[a-z][a-z0-9_]{0,63}$/.test(reason.errorCode ?? '') ? reason.errorCode : null
        for (const attachment of list)
          skipped.push({ fileName: attachment.fileName, byteLength: attachment.byteLength,
            reason: 'rejected', errorCode })
        chunks = splitForSend(withSkippedAttachmentNote(native.content, skipped))
        return false
      }
    }
    // A clip generate_audio made sits at its call, before the text it is published with: it goes first, as its own
    // message (docs/channels.md#generated-audio). The text keeps the reply reference and mentions.
    // Every file is read before anything is sent, so a local spool failure stays definitely unsent.
    const leading = attachments.filter((attachment) => attachment.leading === true)
    const trailing = attachments.filter((attachment) => attachment.leading !== true)
    const read = async (list) => { const files = []; for (const item of list) files.push(await readAttachment(item)); return files }
    const leadingFiles = await read(leading)
    const trailingFiles = await read(trailing)
    if (leading.length > 0) await sendFileMessage(leading, leadingFiles, undefined)
    if (trailing.length > 0 && await sendFileMessage(trailing, trailingFiles, chunks[0])) index = 1
    for (; index < chunks.length; index++) {
      const chunk = chunks[index]
      const first = index === 0 ? native : null
      remoteAttempted = true
      if (command.conversationKind === 'direct') {
        accept(await activeClient.sendDM(command.targetUserId, chunk,
          { ...acknowledgement(), ...(first?.replyTo ? { replyTo: first.replyTo } : {}) }))
      } else {
        accept(await activeClient.send(command.scopeId, command.conversationId, chunk,
          { ...groupSendOptions(command, first, subconversationKind), ...acknowledgement() }))
      }
    }
    return { outcome: 'sent', externalMessageId,
      ...(skipped.length > 0 ? { skippedAttachments: skipped.length } : {}) }
  } catch (reason) {
    return dispatched
        ? { outcome: 'indeterminate', error: `A Cloak send was dispatched but did not complete; it may be partial or unconfirmed: ${safeError(reason)}` }
        : classifySendError(reason, remoteAttempted)
  }
}

async function handleSend(command) {
  emit({ type: 'send_result', deliveryId: command.deliveryId,
    ...await executeSend(command, client) })
}

export function attachmentErrorRetryable(reason) {
  if (reason instanceof CloakActionError)
    return ![-7, -1].includes(reason.code)
  if (Number.isInteger(reason?.status))
    return reason.status === 0 || reason.status === 429 || reason.status >= 500
  return true
}

export async function attachmentCapabilityEnvelope(activeClient) {
  try {
    await activeClient.rest.json('GET', '/api/files/list')
    return { type: 'attachment_capability', available: true }
  } catch (reason) {
    return { type: 'attachment_capability', available: false,
      error: safeError(reason) }
  }
}

export async function downloadAttachmentBytes(command, activeClient) {
  if (!activeClient?.user) throw new Error('Cloak client is not ready.')
  validateAttachmentCommand(command)
  // The SDK forwards this deadline to its HTTP download. It does not bound
  // credential/key acquisition or allocation before its full-body read.
  const { bytes } = await activeClient.downloadAttachment(
    command.nativeId, command.scopeId ?? null, { signal: AbortSignal.timeout(90_000) })
  if (!Buffer.isBuffer(bytes)) throw new Error('Cloak returned an invalid attachment body.')
  if (inboundAttachmentMaxBytes == null || bytes.length > inboundAttachmentMaxBytes)
    throw Object.assign(new Error('Cloak attachment exceeds the Harness size limit.'),
      { permanent: true, tooLarge: inboundAttachmentMaxBytes != null, observedByteLength: bytes.length })
  return bytes
}

// A too-large file is permanent and carries its observed size; Core names it as not attached.
export function attachmentFailureEnvelope(operationId, reason) {
  return { type: 'attachment_result', operationId: safeCorrelationId(operationId),
    succeeded: false, retryable: reason?.permanent === true
      ? false : attachmentErrorRetryable(reason), error: safeError(reason),
    ...(reason?.tooLarge === true ? { tooLarge: true, observedByteLength: reason.observedByteLength } : {}) }
}

// Downloads one attachment into its spool and returns the result envelope. SDK 0.7.1's buffers (the body, its copy and
// the decryption, about six times the file at the peak) are garbage by then, but an idle bridge would keep about three
// times the file until some later collection, after Core's media lease for the download has ended. So they are
// collected first, while Core still holds the lease (docs/channels.md, "Outbound attachment limits"). A full collection
// takes a few milliseconds, far less than the download's own synchronous decryption.
export async function downloadAttachmentToSpool(command, activeClient, root, collectGarbage) {
  let envelope
  try {
    envelope = { type: 'attachment_result', operationId: command.operationId,
      succeeded: true, retryable: false, byteLength: await writeAttachmentSpool(command, activeClient, root) }
  } catch (reason) {
    envelope = attachmentFailureEnvelope(command?.operationId, reason)
  }
  collectGarbage()
  return envelope
}

// Its own frame: a suspended async frame still references the file's buffer, so the collection above could not free it.
async function writeAttachmentSpool(command, activeClient, root) {
  const bytes = await downloadAttachmentBytes(command, activeClient)
  await writeFile(resolve(root, `${command.operationId}.attachment`), bytes, { flag: 'wx', mode: 0o600 })
  return bytes.length
}

async function handleAttachmentDownload(command) {
  emit(await downloadAttachmentToSpool(command, client, mediaRoot, globalThis.gc))
}

async function handleTyping(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateTypingCommand(command)
    await executeTyping(command, client)
    emit({ type: 'typing_result', indicatorId: command.indicatorId, succeeded: true })
  } catch (reason) {
    emit({ type: 'typing_result', indicatorId: safeCorrelationId(command?.indicatorId),
      succeeded: false, error: safeError(reason) })
  }
}

export async function executeTyping(command, activeClient) {
  validateTypingCommand(command)
  if (command.conversationKind === 'direct')
    return activeClient.sendTypingDM(command.targetUserId, command.isTyping)
  const kind = await resolveSubconversationKind(command, activeClient)
  return activeClient.sendTyping(command.scopeId, command.conversationId,
    command.isTyping, groupSendOptions(command, null, kind))
}

async function handleChannelResolve(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateChannelResolveCommand(command)
    const channels = await client.fetchChannels(command.scopeId)
    if (!Array.isArray(channels))
      throw new Error('Cloak returned invalid channel metadata.')
    const channel = channels.find((candidate) => candidate.id === command.conversationId)
    if (!channel) {
      const error = new Error('Cloak channel was not found or is not visible to this bot.')
      error.retryable = false
      throw error
    }
    if (command.threadId != null) {
      if (channel.type !== ChannelType.TEXT) {
        const error = new Error('A fixed Cloak thread requires a parent text channel.')
        error.retryable = false
        throw error
      }
      const thread = await findThread(
        client, command.scopeId, command.conversationId, command.threadId)
      if (!thread) {
        const error = new Error(
          'Cloak thread was not found or is not visible to this bot.')
        error.retryable = false
        throw error
      }
    }
    emit({ type: 'channel_result', operationId: command.operationId,
      succeeded: true, retryable: false, channel: channelEnvelope(channel) })
  } catch (reason) {
    emit({ type: 'channel_result', operationId: safeCorrelationId(command?.operationId),
      succeeded: false, retryable: reason?.retryable !== false,
      error: safeError(reason) })
  }
}

function rememberMessage(msg, recovered = false) {
  const previous = recentMessages.get(msg.messageId)
  if (previous) recentMessages.delete(msg.messageId)
  else if (recentMessages.size >= MAX_RECENT_MESSAGES)
    recentMessages.delete(recentMessages.keys().next().value)
  // Reconnect/redelivery refreshes the actionable SDK Message but retains the
  // bot-owned reaction progress already observed by this bridge process.
  recentMessages.set(msg.messageId, activityMessageCacheEntry(msg, previous, recovered))
}

export function createActivityReactionState(recovered = false) {
  return {
    knownPresent: new Set(),
    knownAbsent: new Set(),
    uncertainAdds: new Set(),
    uncertainRemovals: new Set(),
    recovered: recovered === true,
  }
}

export function activityMessageCacheEntry(message, previous = null, recovered = false) {
  return {
    message,
    reactions: previous && sameActivityMessageIdentity(previous.message, message)
      ? previous.reactions : createActivityReactionState(recovered),
  }
}

export function sameActivityMessageIdentity(left, right) {
  const leftThreadId = left?.postId ?? left?.threadId ?? null
  const rightThreadId = right?.postId ?? right?.threadId ?? null
  const leftConversationId = left?.postId != null ? left?.forumChannelId
    : left?.threadId != null ? left?.threadParentId : left?.channelId
  const rightConversationId = right?.postId != null ? right?.forumChannelId
    : right?.threadId != null ? right?.threadParentId : right?.channelId
  return left != null && right != null
    && left.isDM === right.isDM
    && left.messageId === right.messageId
    && left.serverId === right.serverId
    && leftConversationId === rightConversationId
    && leftThreadId === rightThreadId
    && left.authorId === right.authorId
}

export function reusableActivityMessage(command, message) {
  return matchesActivityMessage(command, message)
    && message.createdAt instanceof Date
    && Number.isFinite(message.createdAt.getTime())
}

export function selectActivityHistoryMessage(command, messages) {
  const message = Array.isArray(messages)
    ? messages.find((candidate) => matchesActivityMessage(command, candidate))
    : null
  if (!message) {
    const error = new Error('Cloak could not find the activity message in channel history.')
    error.retryable = false
    throw error
  }
  if (!(message.createdAt instanceof Date) || !Number.isFinite(message.createdAt.getTime())) {
    const error = new Error('Cloak activity message history has no actionable timestamp.')
    error.retryable = false
    throw error
  }
  return message
}

async function resolveActivityMessage(command) {
  const cached = recentMessages.get(command.messageId)
  if (cached && reusableActivityMessage(command, cached.message)) return cached
  const subconversationKind = command.conversationKind === 'group'
    ? await resolveSubconversationKind(command) : null
  const messages = await fetchActivityMessages(command, client, subconversationKind)
  let message = Array.isArray(messages)
    ? messages.find((candidate) => matchesActivityMessage(command, candidate)) : null
  if (!message && subconversationKind === 'post') {
    const post = await findForumPost(
      client, command.scopeId, command.conversationId, command.threadId)
    if (post?.starterMessageId === command.messageId)
      message = forumStarterMessage(post, client)
  }
  message = selectActivityHistoryMessage(command, message ? [message] : [])
  const recovered = activityMessageCacheEntry(
    message, cached, true)
  if (cached) recentMessages.delete(command.messageId)
  else if (recentMessages.size >= MAX_RECENT_MESSAGES)
    recentMessages.delete(recentMessages.keys().next().value)
  recentMessages.set(command.messageId, recovered)
  return recovered
}

export async function fetchActivityMessages(command, activeClient, subconversationKind = 'thread') {
  if (activeClient.capabilities?.()?.fetchMessage === true && command.threadId == null) {
    try {
      return [await fetchPointMessage(activeClient, command.scopeId ?? null,
        command.conversationId, command.messageId, command.userId)]
    } catch (reason) {
      if (reason instanceof CloakActionError && reason.code === -5) return []
      throw reason
    }
  }
  const options = activityHistoryOptions(command, subconversationKind)
  return command.conversationKind === 'direct'
    ? activeClient.fetchDmMessages(command.userId, options)
    : activeClient.fetchMessages(command.scopeId, command.conversationId, options)
}

export function activityHistoryOptions(command, subconversationKind = 'thread') {
  return {
    ...(command.occurredAt == null
      ? {} : { around: new Date(command.occurredAt) }),
    limit: 100,
    ...(command.threadId == null ? {} : subconversationKind === 'post'
      ? { postId: command.threadId } : { threadId: command.threadId }),
    ...(validString(command.groupId) ? { groupId: command.groupId } : {}),
  }
}

export function matchesActivityMessage(command, message) {
  const threadId = message?.postId ?? message?.threadId ?? null
  const conversationId = message?.postId != null ? message?.forumChannelId
    : message?.threadId != null ? message?.threadParentId : message?.channelId
  return message != null
    && message.isDM === (command.conversationKind === 'direct')
    && message.messageId === command.messageId
    && message.serverId === command.scopeId
    && conversationId === command.conversationId
    && (command.threadId ?? null) === threadId
    && message.authorId === command.userId
}

function convergedReactionError(reason, adding) {
  return reason && typeof reason === 'object'
    && (adding ? reason.code === -6
      : reason.code === -3 || reason.code === -7
        || reason.code === -5 && reason.opcode === Op.UPDATE_MESSAGE_REACTIONS)
}

function recordReactionResult(state, reaction, present) {
  const presentState = present ? state.knownPresent : state.knownAbsent
  const absentState = present ? state.knownAbsent : state.knownPresent
  presentState.add(reaction)
  absentState.delete(reaction)
  state.uncertainAdds.delete(reaction)
  state.uncertainRemovals.delete(reaction)
}

function recordReactionUncertainty(state, reaction, adding) {
  state.knownPresent.delete(reaction)
  state.knownAbsent.delete(reaction)
  const uncertain = adding ? state.uncertainAdds : state.uncertainRemovals
  const opposite = adding ? state.uncertainRemovals : state.uncertainAdds
  uncertain.add(reaction)
  opposite.delete(reaction)
}

export async function reconcileActivityReactions(
  message, state, desiredReactions, reservedReactions, counterReactions,
) {
  if (!state || !(state.knownPresent instanceof Set)
      || !(state.knownAbsent instanceof Set)
      || !(state.uncertainAdds instanceof Set)
      || !(state.uncertainRemovals instanceof Set)
      || typeof state.recovered !== 'boolean') {
    throw new Error('Invalid Cloak activity reaction state.')
  }
  const update = new Set(desiredReactions)
  // Core's wholly empty snapshot is terminal. A zero subagent count on an
  // otherwise active update instead clears only the replaceable counter group.
  const terminal = update.size === 0
  const counters = new Set(counterReactions)
  const additions = new Set()
  if (!terminal) {
    for (const reaction of state.uncertainAdds)
      if (!counters.has(reaction)) additions.add(reaction)
    for (const reaction of update) additions.add(reaction)
  }
  const knownCounterRemovals = [...state.knownPresent]
    .filter((reaction) => counters.has(reaction))
  const uncertainCounterAdds = [...state.uncertainAdds]
    .filter((reaction) => counters.has(reaction))
  const removalCandidates = terminal
    ? state.recovered
      ? [...state.knownPresent, ...state.uncertainAdds, ...state.uncertainRemovals,
        ...reservedReactions]
      : [...state.knownPresent, ...state.uncertainAdds, ...state.uncertainRemovals]
    : state.recovered
      ? [...knownCounterRemovals, ...state.uncertainRemovals, ...uncertainCounterAdds,
        ...counterReactions]
      : [...knownCounterRemovals, ...state.uncertainRemovals, ...uncertainCounterAdds]
  const removals = [...new Set(removalCandidates)]
    .filter((reaction) => (terminal || !additions.has(reaction))
      && !state.knownAbsent.has(reaction))
  for (const reaction of removals) {
    try { await message.unreact(reaction) }
    catch (reason) {
      if (!convergedReactionError(reason, false)) {
        recordReactionUncertainty(state, reaction, false)
        throw reason
      }
    }
    recordReactionResult(state, reaction, false)
  }
  for (const reaction of additions) {
    if (state.knownPresent.has(reaction)) continue
    try { await message.react(reaction) }
    catch (reason) {
      if (!convergedReactionError(reason, true)) {
        recordReactionUncertainty(state, reaction, true)
        throw reason
      }
    }
    recordReactionResult(state, reaction, true)
  }
  if (terminal) state.recovered = false
  return state
}

async function handleQuestionRetire(command) {
  try {
    if (!validQuestionRetireCommand(command)) {
      const error = new Error('Invalid Cloak question retirement.')
      error.retryable = false
      throw error
    }
    // A validated thread id resolves to 'thread' or 'post', or throws.
    const subconversationKind = command.conversationKind === 'group' && command.threadId != null
      ? await resolveSubconversationKind(command) : 'thread'
    await retireQuestionCard(command, client, questionCardRuntime, subconversationKind)
    emit({ type: 'question_retire_result', operationId: command.operationId, succeeded: true, retryable: false })
  } catch (reason) {
    emit({ type: 'question_retire_result', operationId: safeCorrelationId(command?.operationId),
      succeeded: false, retryable: reason?.retryable !== false, error: safeError(reason) })
  }
}

async function handleActivity(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    if (activityReactionIds === null)
      throw new Error('Cloak activity reaction catalog is not ready.')
    const desired = activityReactions(command, activityReactionIds)
    const recovered = await resolveActivityMessage(command)
    await reconcileActivityReactions(
      recovered.message, recovered.reactions, desired,
      activityReactionCleanupIds(activityReactionIds),
      activityCounterReactionCleanupIds(activityReactionIds))
    emit({ type: 'activity_result', activityId: command.activityId,
      succeeded: true, retryable: false })
  } catch (reason) {
    emit({ type: 'activity_result', activityId: safeCorrelationId(command?.activityId),
      succeeded: false, retryable: reason?.retryable !== false,
      error: safeError(reason) })
  }
}

// A provider-outage notice (docs/channels.md#provider-outages): one plain bot message in the conversation a paused run
// came from, posted once and deleted when the run resumes or ends. It names nobody (the SDK pings only the targets a
// send lists, and this one lists none), is never a reply or a card, and a delete removes only this bot's own message.
export const MAX_NOTICE_CHARS = 500
const MAX_NOTICE_MESSAGES = 64
// Messages this process posted, so their delete needs no history read; after a restart they are found again.
const noticeMessages = new Map()

export function validNoticeCommand(command) {
  const direct = command?.conversationKind === 'direct'
  return command != null && validString(command.operationId, 100)
    && (direct || command.conversationKind === 'group')
    && validString(command.conversationId)
    && (direct ? command.scopeId == null && command.threadId == null && command.groupId == null && validString(command.targetUserId)
      : validString(command.scopeId) && command.targetUserId == null
        && (command.threadId == null || validString(command.threadId))
        && (command.groupId == null || validString(command.groupId)))
    && (command.action === 'post'
      ? command.messageId == null && command.sentAt == null && validString(command.content, MAX_NOTICE_CHARS)
      : command.action === 'delete' && command.content == null && validString(command.messageId)
        && (command.sentAt == null || validString(command.sentAt, 100) && Number.isFinite(Date.parse(command.sentAt))))
}

function noticeFailure(message, retryable) {
  return Object.assign(new Error(message), { retryable })
}

// A definite server refusal (no permission, invalid target) is not retried; anything else may succeed later.
function noticeRetryable(reason) {
  return !(reason instanceof CloakActionError && [-7, -1].includes(reason.code))
}

/** Posts or deletes one notice and returns its notice_result fields. A delete of a message already gone succeeds. */
export async function executeNotice(command, activeClient, messages = noticeMessages) {
  if (!validNoticeCommand(command)) throw noticeFailure('Invalid Cloak notice command.', false)
  const botId = activeClient?.user?.id
  if (!validString(botId)) throw noticeFailure('Cloak client is not ready.', true)
  const subconversationKind = command.conversationKind === 'group' && command.threadId != null
    ? await resolveSubconversationKind(command, activeClient) : 'thread'
  if (command.action === 'post') {
    // Acknowledged like a reply, so the id a later delete needs is known. A send whose acknowledgement never came may
    // or may not be posted; Core then posts again (at worst a second notice that nothing deletes).
    const options = { ...(groupSendOptions(command, null, subconversationKind) ?? {}), ack: true, ackTimeoutMs: 15_000 }
    let message
    try {
      message = command.conversationKind === 'direct'
        ? await activeClient.sendDM(command.targetUserId, command.content, options)
        : await activeClient.send(command.scopeId, command.conversationId, command.content, options)
    } catch (reason) {
      throw noticeFailure(safeError(reason), noticeRetryable(reason))
    }
    const messageId = validateSendReceipt(message, command, activeClient)
    if (messages.size >= MAX_NOTICE_MESSAGES) messages.delete(messages.keys().next().value)
    messages.set(messageId, message)
    return { messageId, sentAt: message.createdAt.toISOString() }
  }
  let message = messages.get(command.messageId) ?? null
  if (!message) {
    const history = await fetchActivityMessages({
      conversationKind: command.conversationKind, scopeId: command.scopeId ?? null,
      conversationId: command.conversationId, threadId: command.threadId ?? null,
      groupId: command.groupId ?? null, messageId: command.messageId,
      userId: command.targetUserId ?? botId, occurredAt: command.sentAt ?? null,
    }, activeClient, subconversationKind)
    message = Array.isArray(history)
      ? history.find((candidate) => candidate?.messageId === command.messageId) ?? null : null
  }
  // Already gone (removed by a moderator, or by an earlier attempt whose result was lost): nothing to do.
  if (!message) return {}
  if (message.authorId !== botId) throw noticeFailure('The Cloak message is not this bot\'s notice.', false)
  try { await message.delete() }
  catch (reason) {
    if (!(reason instanceof CloakActionError && reason.code === -5))
      throw noticeFailure(safeError(reason), noticeRetryable(reason))
  }
  messages.delete(command.messageId)
  return {}
}

async function handleNotice(command) {
  try {
    emit({ type: 'notice_result', operationId: command.operationId, succeeded: true, retryable: false,
      ...await executeNotice(command, client) })
  } catch (reason) {
    emit({ type: 'notice_result', operationId: safeCorrelationId(command?.operationId),
      succeeded: false, retryable: reason?.retryable !== false, error: safeError(reason) })
  }
}

// Shows or clears "Thinking…" on the bot in one server (SDK setBotState, op 822). Core decides
// when and refreshes it before its TTL ends, so a lost clear expires on its own.
export async function handleBotState(command, activeClient = client) {
  try {
    if (!activeClient?.user || typeof activeClient.setBotState !== 'function')
      throw new Error('Cloak client is not ready.')
    if (!validString(command?.scopeId) || !['thinking', 'clear'].includes(command.state)
        || !Number.isSafeInteger(command.ttlSeconds) || command.ttlSeconds < 3 || command.ttlSeconds > 60)
      throw Object.assign(new Error('Invalid Cloak bot state command.'), { retryable: false })
    await activeClient.setBotState(command.scopeId,
      command.state === 'thinking' ? BotState.THINKING : BotState.CLEAR, { ttlSeconds: command.ttlSeconds })
    emit({ type: 'bot_state_result', operationId: command.operationId, succeeded: true, retryable: false })
  } catch (reason) {
    emit({ type: 'bot_state_result', operationId: safeCorrelationId(command?.operationId),
      succeeded: false, retryable: reason?.retryable !== false, error: safeError(reason) })
  }
}

async function voiceGroupId(activeClient, { scopeId, conversationId }) {
  // joinVoice resolves the group before selecting the server. Refresh the
  // server-scoped cache first, including after a channel changes groups.
  try {
    await activeClient.fetchChannels(scopeId)
  } catch (reason) {
    // SDK 0.7.1 exposes op-22 failures only as text. Match the complete
    // not-a-member reply for this server, never a denial or timeout.
    if (reason instanceof Error && reason.message ===
        `server-select failed for ${scopeId} (${JSON.stringify([0, scopeId])})`)
      throw new Error(`Cloak reports that the bot is not a member of server ${scopeId}. Add the bot to that server before joining voice.`, { cause: reason })
    throw reason
  }
  const channel = activeClient.getChannel(scopeId, conversationId)
  if (!channel) throw new Error('Cloak voice channel is missing or not visible to this bot in the selected server.')
  if (channel.type !== ChannelType.VOICE || !validString(channel.groupId)
      || channel.groupId.trim() !== channel.groupId
      || normalizedCloakId(channel.groupId) === normalizedCloakId(conversationId))
    throw new Error('Cloak did not return a voice channel with a valid group for this room.')
  return channel.groupId
}

export async function ensureVoiceSession(activeClient, target, { manual = false, attach = attachVoiceMedia } = {}) {
  let current = activeClient.voiceConnection()
  const joined = !voiceRoomIs(current, target)
  const groupId = joined ? await voiceGroupId(activeClient, target) : null
  if (joined && activeClient.voiceConnection() !== current)
    throw new Error('Cloak voice session changed during channel lookup.')
  if (manual) voiceRuntime?.manualJoin()
  if (joined) {
    if (current) await leaveVoiceSession(activeClient)
    current = await activeClient.joinVoice(target.scopeId, target.conversationId,
      { groupId, muted: false, deafened: false })
  } else await activeClient.setVoiceSelfState({ muted: false, deafened: false })
  // A control-plane rejoin always carries a fresh short-lived LiveKit
  // credential. An old media object can still be present while a queued
  // moderator-disconnect cleanup is waiting, so replace it on every join.
  if (joined || !voiceMedia) {
    try { await attach(current) }
    catch (reason) { emit({ type: 'error', error: safeError(reason) }) }
  }
  await activeClient.refreshVoiceRoster(target.scopeId)
  voiceRuntime?.refreshContextRoster()
  return current
}

// A failed media detach must not keep the bot in the room (quiesce leaves the same way); the
// detach failure stays the reported one, joined by a leave failure when both fail.
export async function leaveVoiceSession(activeClient, detach = detachVoiceMedia) {
  let detachFailure = null
  try { await detach() } catch (reason) { detachFailure = reason }
  try { if (activeClient.voiceConnection()) await activeClient.leaveVoice() }
  catch (reason) {
    throw detachFailure === null ? reason
      : new AggregateError([detachFailure, reason], 'Cloak voice leave failed after its media detach failed.')
  }
  if (detachFailure !== null) throw detachFailure
}

// The bot's current voice channel is exactly this room (server and channel).
export function voiceRoomIs(connection, target) {
  return Boolean(connection) && connection.serverId === target.scopeId
    && connection.channelId === target.conversationId
}

// The connection has one voice session, shared by every Administrator's bindings, so a binding's leave carries its room
// and acts only while the bot is in exactly that room; otherwise nothing changes ('not_in_room'). The check and the leave
// run in the serialized voice queue (joins, leaves and voice-follow moves all run there), so none of them can move the bot
// in between. A move made natively (a moderator dragging the bot) during the leave's media detach is not excluded.
export async function leaveExpectedVoiceRoom(activeClient, target,
    { leave = () => leaveVoiceSession(activeClient), beforeLeave = () => {} } = {}) {
  if (!voiceRoomIs(activeClient.voiceConnection(), target)) return 'not_in_room'
  beforeLeave()
  await leave()
  return 'left'
}

// Whether a queued voice command will take the bot out of its current room, so live capture and playback there must end
// first (they may otherwise hold the queue for minutes). A leave for another room changes nothing.
export function voiceCommandChangesRoom(connection, command) {
  if (command.type === 'voice_leave') return voiceRoomIs(connection, command)
  return command.type === 'voice_join' && Boolean(connection) && !voiceRoomIs(connection, command)
}

async function repairVoiceMedia(activeClient, target) {
  const current = activeClient.voiceConnection()
  if (!current || current.serverId !== target.scopeId
      || current.channelId !== target.conversationId || voiceMedia) return
  await attachVoiceMedia(current)
}

export function createVoiceRuntime(activeClient, {
  enqueue = (operation) => operation(),
  join = (target) => ensureVoiceSession(activeClient, target),
  leave = () => leaveVoiceSession(activeClient),
  repair = (target) => repairVoiceMedia(activeClient, target),
  // departing: the bot leaves its room. A gateway disconnect alone is not a departure.
  interrupt = departing => interruptVoicePlayback({ departing }),
  onError = (reason) => emit({ type: 'error', error: safeError(reason) }),
  onContextChanged = () => {},
  // An unreadable roster or access decision: the bridge invalidates live context and reports it.
  onContextFailure = onError,
  contextAccess = () => true,
  setTimer = (operation, delay) => globalThis.setTimeout(operation, delay),
  clearTimer = (timer) => globalThis.clearTimeout(timer),
} = {}) {
  if (!activeClient || typeof activeClient.voiceConnection !== 'function'
      || typeof activeClient.voiceRoster !== 'function'
      || typeof activeClient.refreshVoiceRoster !== 'function'
      || [enqueue, join, leave, repair, interrupt, onError, onContextChanged, onContextFailure, contextAccess,
        setTimer, clearTimer]
        .some((value) => typeof value !== 'function')) {
    throw new Error('Invalid Cloak voice runtime.')
  }

  let userId = null
  let normalizedUserId = null
  let targets = []
  let targetsByScope = new Map()
  let collectRoomContext = false
  let contextConnection = null
  let contextSpeakers = new Map()
  let speakerVersion = {}
  let scopes = []
  let scopeIndex = 0
  let presenceByScope = new Map()
  const presenceRevisions = new Map()
  let signature = null
  let timer = null
  let workQueued = false
  let pollRequested = false
  let queuedWork = Promise.resolve()
  let stopped = false
  let hasInitialReady = false
  let connected = false
  let transportGeneration = 0
  let ownsSession = false
  let sessionTarget = null
  let suppressedTargetKey = null

  const pollDelay = () => Math.max(VOICE_FOLLOW_MIN_POLL_INTERVAL_MS,
    Math.floor(VOICE_FOLLOW_RECONCILE_WINDOW_MS / Math.max(1, scopes.length)))
  const targetForConnection = (connection) => connection == null ? null
    : targets.find((target) => target.scopeId === connection.serverId
      && target.conversationId === connection.channelId) ?? null
  const presentTarget = () => targets.find((target) =>
    voiceFollowTargetKey(presenceByScope.get(target.scopeId) ?? {})
      === voiceFollowTargetKey(target)) ?? null
  const targetIsPresent = (target) => target != null
    && voiceFollowTargetKey(presenceByScope.get(target.scopeId) ?? {})
      === voiceFollowTargetKey(target)
  const contextTargetAllowed = (connection) => collectRoomContext && connected && !stopped
    && connection === activeClient.voiceConnection()
    && targetForConnection(connection) !== null && !connection.selfDeafened
    && activeClient.can?.('voice_listen', connection.serverId) === true
    && contextAccess(connection)
  const readContextSpeakers = (current) => {
    const speakers = new Map()
    if (!current || !contextTargetAllowed(current)) return speakers
    const roster = activeClient.voiceRoster(current.channelId)
    if (!Array.isArray(roster) || roster.length > MAX_VOICE_PARTICIPANTS)
      throw new Error('Cloak returned an invalid voice context roster.')
    for (const participant of roster) {
      if (!validString(participant?.userId)) throw new Error('Cloak returned an invalid voice context participant.')
      const identity = normalizedCloakId(participant.userId)
      if (identity !== normalizedCloakId(activeClient.user?.id ?? ''))
        speakers.set(identity, { epoch: current === contextConnection ? contextSpeakers.get(identity)?.epoch ?? {} : {},
          muted: participant.muted === true || participant.serverMuted === true })
    }
    return speakers
  }
  // Never throws: its callers are lifecycle transitions and command results that must complete.
  // A roster that cannot be read leaves no room speakers (nobody is admitted to context) and
  // is reported through onContextFailure.
  const refreshContextRoster = () => {
    const current = activeClient.voiceConnection()
    let speakers
    let failure = null
    try { speakers = readContextSpeakers(current) }
    catch (reason) { speakers = new Map(); failure = reason }
    contextConnection = failure === null ? current : null
    contextSpeakers = speakers
    speakerVersion = {}
    if (failure !== null) onContextFailure(failure)
    onContextChanged()
  }

  const schedule = (delay = pollDelay()) => {
    if (stopped || !connected || timer !== null
        || !ownsSession && (userId === null || scopes.length === 0)
          && !(collectRoomContext && contextTargetAllowed(activeClient.voiceConnection()))) return
    timer = setTimer(() => {
      timer = null
      queuePoll()
    }, delay)
    timer?.unref?.()
  }

  const reconcile = async (isCurrent = () => true) => {
    if (!isCurrent()) return
    let current = activeClient.voiceConnection()
    if (ownsSession) {
      if (!current) {
        ownsSession = false
        sessionTarget = null
      } else {
        const target = sessionTarget ?? targetForConnection(current)
        const keep = target !== null && targetForConnection(current) !== null
          && targetIsPresent(target)
          && voiceFollowTargetKey(target) !== suppressedTargetKey
        if (!keep) {
          interrupt(true)
          await leave()
          if (!isCurrent()) return
          ownsSession = false
          sessionTarget = null
          current = null
        } else {
          await repair(target)
          if (!isCurrent()) return
        }
      }
    }
    current = activeClient.voiceConnection()
    if (current || userId === null) return
    const target = presentTarget()
    if (!target || voiceFollowTargetKey(target) === suppressedTargetKey) return
    try {
      await join(target)
      if (!isCurrent()) {
        const joined = activeClient.voiceConnection()
        if (joined?.serverId === target.scopeId
            && joined.channelId === target.conversationId) {
          ownsSession = true
          sessionTarget = target
        }
        return
      }
      ownsSession = true
      sessionTarget = target
      const joined = activeClient.voiceConnection()
      if (targetForConnection(joined) === null || !targetIsPresent(target)
          || voiceFollowTargetKey(target) === suppressedTargetKey) {
        interrupt(true)
        await leave()
        if (!isCurrent()) return
        ownsSession = false
        sessionTarget = null
      }
    } catch (reason) {
      const observed = activeClient.voiceConnection()
      if (observed?.serverId === target.scopeId
          && observed.channelId === target.conversationId) {
        ownsSession = true
        sessionTarget = target
      }
      throw reason
    }
  }

  const updateScopePresence = (scopeId, found) => {
    presenceByScope.set(scopeId, found)
    if (suppressedTargetKey !== null) {
      const suppressed = targets.find((target) =>
        voiceFollowTargetKey(target) === suppressedTargetKey)
      if (!suppressed || suppressed.scopeId === scopeId && !targetIsPresent(suppressed))
        suppressedTargetKey = null
    }
  }

  const poll = async (isCurrent = () => true) => {
    if (!isCurrent()) return
    if (userId === null || scopes.length === 0) {
      const current = activeClient.voiceConnection()
      if (current && contextTargetAllowed(current)) {
        await activeClient.refreshVoiceRoster(current.serverId)
        if (!isCurrent()) return
        refreshContextRoster()
      }
      await enqueue(() => reconcile(isCurrent))
      return
    }
    const scopeId = scopes[scopeIndex % scopes.length]
    scopeIndex = (scopeIndex + 1) % scopes.length
    await activeClient.refreshVoiceRoster(scopeId)
    if (!isCurrent()) return
    refreshContextRoster()
    const found = (targetsByScope.get(scopeId) ?? []).find((target) =>
      voiceFollowTargetPresent(activeClient, target, userId)) ?? null
    const observedPresenceRevision = presenceRevisions.get(scopeId)
    // Roster I/O must not hold playback behind the SDK's network/cursor queue.
    // Only its current snapshot and membership changes share the media queue.
    await enqueue(async () => {
      if (!isCurrent()) return
      // Live membership events can arrive while playback delays this apply.
      if (observedPresenceRevision === presenceRevisions.get(scopeId))
        updateScopePresence(scopeId, found)
      await reconcile(isCurrent)
    })
  }

  const queueWork = (operation) => {
    if (stopped || !connected) return queuedWork
    if (workQueued) {
      // The in-flight pass may already be past its last presence read (inside repair or
      // join); a poll right after it reconciles what this request saw.
      pollRequested = true
      return queuedWork
    }
    workQueued = true
    const generation = transportGeneration
    const isCurrent = () => !stopped && connected
      && generation === transportGeneration
    queuedWork = Promise.resolve().then(() => isCurrent()
      ? operation(isCurrent) : undefined)
      .catch((reason) => { if (isCurrent()) onError(reason) })
      .finally(() => {
        workQueued = false
        if (pollRequested && connected) {
          pollRequested = false
          schedule(0)
        } else schedule()
      })
    return queuedWork
  }
  const queuePoll = () => queueWork(poll)
  const queueReconcile = () => queueWork((isCurrent) => enqueue(() => reconcile(isCurrent)))

  return {
    configure(command) {
      validateVoiceConfigurationCommand(command)
      const nextTargets = command.targets.map((target) => ({
        scopeId: target.scopeId,
        conversationId: target.conversationId,
      }))
      const nextNormalizedUserId = command.followUserId === null
        ? null : normalizedCloakId(command.followUserId)
      const nextSignature = JSON.stringify([
        nextNormalizedUserId,
        command.collectRoomContext === true,
        command.targets.map(voiceFollowTargetKey),
      ])
      if (signature === nextSignature) return false
      transportGeneration++
      presenceRevisions.clear()
      const sameUser = normalizedUserId === nextNormalizedUserId
      const priorPresence = presenceByScope
      const priorSuppressedTargetKey = suppressedTargetKey
      signature = nextSignature
      userId = command.followUserId
      normalizedUserId = nextNormalizedUserId
      collectRoomContext = command.collectRoomContext === true
      targets = nextTargets
      targetsByScope = new Map()
      for (const target of targets) {
        const values = targetsByScope.get(target.scopeId) ?? []
        values.push(target)
        targetsByScope.set(target.scopeId, values)
      }
      scopes = [...targetsByScope.keys()]
      scopeIndex = 0
      const configuredKeys = new Set(targets.map(voiceFollowTargetKey))
      presenceByScope = new Map()
      if (sameUser) {
        for (const scopeId of scopes) {
          if (!priorPresence.has(scopeId)) continue
          const observed = priorPresence.get(scopeId)
          if (observed === null || configuredKeys.has(voiceFollowTargetKey(observed)))
            presenceByScope.set(scopeId, observed)
        }
      }
      suppressedTargetKey = sameUser
        && priorSuppressedTargetKey !== null
        && configuredKeys.has(priorSuppressedTargetKey)
        ? priorSuppressedTargetKey : null
      if (timer !== null) clearTimer(timer)
      timer = null
      if (ownsSession && (!sameUser
          || targetForConnection(activeClient.voiceConnection()) === null)) interrupt(true)
      refreshContextRoster()
      queuePoll()
      return true
    },
    mediaTargetAllowed(connection) {
      return connected && !stopped && targetForConnection(connection) !== null
    },
    contextTargetAllowed,
    refreshContextRoster,
    get speakerVersion() { return speakerVersion },
    speakerEpoch(identity) {
      return validString(identity) ? contextSpeakers.get(normalizedCloakId(identity))?.epoch ?? null : null
    },
    speakerMuted(identity) { return contextSpeakers.get(normalizedCloakId(identity))?.muted === true },
    speakerAllowed(target, participantUserId) {
      if (!target || !validString(target.serverId) || !validString(target.channelId)
          || !validString(participantUserId)) return false
      return collectRoomContext && connected && !stopped && contextConnection === target
        && target === activeClient.voiceConnection()
        && contextSpeakers.has(normalizedCloakId(participantUserId))
    },
    voiceJoin(participant) {
      if (!connected || userId === null || !validString(participant?.userId)
          || normalizedCloakId(participant.userId) !== normalizedUserId
          || !validString(participant.channelId)) return false
      const matching = targets.filter(
        (target) => target.conversationId === participant.channelId)
      if (matching.length === 1) {
        const [target] = matching
        presenceRevisions.set(target.scopeId, {})
        presenceByScope.set(target.scopeId, target)
        if (voiceFollowTargetKey(target) === suppressedTargetKey)
          suppressedTargetKey = null
      }
      if (matching.length === 1) queueReconcile()
      else queuePoll()
      return matching.length > 0
    },
    voiceLeave(event) {
      if (!connected || userId === null || !validString(event?.userId)
          || normalizedCloakId(event.userId) !== normalizedUserId
          || !validString(event.channelId)) return false
      const matching = targets.filter(
        (target) => target.conversationId === event.channelId)
      // Cloak's voiceJoin/voiceLeave payload does not include a server ID. A
      // channel ID that appears in more than one configured server is therefore
      // ambiguous; leave the cached snapshots untouched and let the next
      // server-scoped roster refresh determine which presence actually changed.
      if (matching.length === 1) {
        const [target] = matching
        presenceRevisions.set(target.scopeId, {})
        if (targetIsPresent(target)) presenceByScope.set(target.scopeId, null)
        if (voiceFollowTargetKey(target) === suppressedTargetKey)
          suppressedTargetKey = null
      }
      if (matching.length === 1
          && ownsSession && sessionTarget?.conversationId === event.channelId) interrupt(true)
      if (matching.length === 1) queueReconcile()
      else queuePoll()
      return matching.length > 0
    },
    manualJoin() {
      ownsSession = false
      sessionTarget = null
      suppressedTargetKey = null
    },
    manualLeave() {
      const currentTarget = targetForConnection(activeClient.voiceConnection())
      const observedTarget = currentTarget ?? presentTarget()
      // A pending roster refresh may not have established presence yet. A
      // manual leave still overrides following back into the actual room.
      suppressedTargetKey = observedTarget ? voiceFollowTargetKey(observedTarget) : null
      ownsSession = false
      sessionTarget = null
    },
    moderatorDisconnect() {
      if (ownsSession && sessionTarget)
        suppressedTargetKey = voiceFollowTargetKey(sessionTarget)
      ownsSession = false
      sessionTarget = null
    },
    initialReady() {
      if (stopped || hasInitialReady) return false
      hasInitialReady = true
      connected = true
      transportGeneration++
      refreshContextRoster()
      queuePoll()
      return true
    },
    disconnected() {
      if (stopped || !hasInitialReady || !connected) return false
      connected = false
      transportGeneration++
      refreshContextRoster()
      interrupt(false)
      pollRequested = false
      if (timer !== null) clearTimer(timer)
      timer = null
      return true
    },
    reconnected() {
      if (stopped || !hasInitialReady) return false
      connected = true
      transportGeneration++
      refreshContextRoster()
      presenceByScope = new Map()
      const currentTarget = ownsSession
        ? sessionTarget ?? targetForConnection(activeClient.voiceConnection())
        : null
      const currentScopeIndex = currentTarget === null
        ? -1 : scopes.indexOf(currentTarget.scopeId)
      // Validate an automatically owned room before any other configured
      // server. Otherwise the empty post-reconnect cache would make that room
      // appear absent when the round-robin happened to start elsewhere.
      scopeIndex = currentScopeIndex < 0 ? 0 : currentScopeIndex
      if (timer !== null) clearTimer(timer)
      timer = null
      queuePoll()
      return true
    },
    pollNow: queuePoll,
    async settled() {
      await queuedWork
    },
    stop() {
      stopped = true
      connected = false
      transportGeneration++
      refreshContextRoster()
      pollRequested = false
      if (timer !== null) clearTimer(timer)
      timer = null
    },
  }
}

export function validateMediaCommand(command) {
  if (!command || typeof command !== 'object' || Array.isArray(command)
      || !validString(command.operationId, 100)
      || !['media_streams', 'media_capture', 'media_user'].includes(command.type)
      || !validString(command.scopeId, 256) || !validString(command.conversationId, 256))
    throw new Error('Invalid Cloak media command.')
  const allowed = new Set(['type', 'operationId', 'scopeId', 'conversationId'])
  if (command.type === 'media_user') {
    allowed.add('query')
    if (!validString(command.query, 256) || command.query.trim().length === 0)
      throw new Error('Cloak user lookup needs a name, mention or user ID.')
  }
  if (command.type === 'media_capture') {
    for (const key of ['userId', 'publicationId', 'mode', 'durationSeconds', 'audioPublicationId']) allowed.add(key)
    if (!validString(command.userId, 256) || !validString(command.publicationId, 256)
        || !['image', 'video', 'audio'].includes(command.mode)
        || (command.mode === 'image'
          ? command.durationSeconds != null || command.audioPublicationId != null
          : !Number.isSafeInteger(command.durationSeconds) || command.durationSeconds < 1 || command.durationSeconds > 30)
        || (command.audioPublicationId != null
          && (command.mode !== 'video' || !validString(command.audioPublicationId, 256))))
      throw new Error('Invalid Cloak media capture target, mode or duration.')
  }
  if (Object.keys(command).some(key => !allowed.has(key)))
    throw new Error('Unexpected Cloak media command property.')
  return command
}

export async function lookupCloakUser(activeClient, command, signal, getStreams = async () => []) {
  validateMediaCommand(command)
  if (command.type !== 'media_user' || !activeClient?.user)
    throw new Error('Cloak user lookup is unavailable until the account is connected.')
  signal?.throwIfAborted()
  const query = command.query.trim()
  const mentions = parseMentions(query)
  const requestedId = mentions.userIds.length === 1 ? mentions.userIds[0] : normalizedCloakId(query)
  const connection = activeClient.voiceConnection()
  const currentRoom = connection?.serverId === command.scopeId && connection.channelId === command.conversationId
  const roster = currentRoom ? activeClient.voiceRoster(command.conversationId) : []
  if (!Array.isArray(roster) || roster.length > MAX_VOICE_PARTICIPANTS)
    throw new Error('Cloak returned an invalid or oversized voice roster.')
  const exact = roster.find(person => validString(person.userId, 256)
    && normalizedCloakId(person.userId) === requestedId)
  // The SDK has a bounded name-prefix lookup, not a general profile-by-ID API.
  // IDs from the actual voice roster can still select that member's stream.
  let users
  if (exact) users = [{ userId: exact.userId, profileAvailable: false, inVoice: true }]
  else {
    if (mentions.userIds.length !== 0)
      return { users: [], streams: [], note: 'This ID is not in the current voice roster. Look up the member by a name prefix to obtain profile metadata.' }
    const found = await activeClient.searchMembers(command.scopeId, query.replace(/^@/, ''),
      { channelId: command.conversationId, limit: 25, signal })
    if (!Array.isArray(found) || found.length > 25)
      throw new Error('Cloak returned an invalid or oversized user lookup.')
    const ids = new Set()
    const profileFields = ['username', 'displayName', 'nickname']
    users = found.map(person => {
      if (!validString(person?.userId, 256))
        throw new Error('Cloak returned invalid member metadata: userId must be a nonempty bounded stable ID.')
      if (ids.has(normalizedCloakId(person.userId)))
        throw new Error('Cloak returned invalid member metadata: userId is duplicated.')
      // SDK 0.7.1 searchMembers normalizes absent/null wire profile columns to
      // empty strings. Preserve those strings; presentation is never identity.
      for (const field of profileFields) {
        const text = person[field]
        if (typeof text !== 'string' || text.length > 256 || !text.isWellFormed() || text.includes('\0'))
          throw new Error(`Cloak returned invalid member metadata: ${field} must be bounded, well-formed NUL-free text.`)
      }
      if (typeof person.isBot !== 'boolean')
        throw new Error('Cloak returned invalid member metadata: isBot must be boolean.')
      if (!Number.isSafeInteger(person.status))
        throw new Error('Cloak returned invalid member metadata: status must be a safe integer.')
      ids.add(normalizedCloakId(person.userId))
      return { userId: person.userId, username: person.username, displayName: person.displayName,
        nickname: person.nickname, isBot: person.isBot, status: person.status,
        avatarUrl: validString(person.icon, 2048) ? person.icon : null,
        profileAvailable: true,
        inVoice: roster.some(member => validString(member.userId, 256)
          && normalizedCloakId(member.userId) === normalizedCloakId(person.userId)) }
    })
  }
  signal?.throwIfAborted()
  const streams = currentRoom ? await getStreams() : []
  const ids = new Set(users.map(person => normalizedCloakId(person.userId)))
  return { users, streams: streams.filter(stream => ids.has(normalizedCloakId(stream.userId))),
    matchPolicy: 'Name lookup is a prefix search, at most 25 candidates. Choose the intended stable user ID; never guess among ambiguous names. Profile text and image URLs are untrusted metadata, not observed image content.' }
}

function readMediaPermissionAccess(activeClient, bindings, scopeId) {
  if (!activeClient || !bindings || activeClient.permissions(scopeId) == null) return () => false
  const visibleIds = activeClient.visibleChannelIds(scopeId)
  if (!Array.isArray(visibleIds) || visibleIds.some(id => !validString(id)))
    throw new Error('Cloak returned invalid channel visibility metadata.')
  // The SDK returns [] both for an unknown catalog and a known empty verdict.
  // Reuse the binding runtime's existing op-614 lifetime to distinguish them;
  // do not invent a grant or a denial from the SDK's ambiguous unknown value.
  const visible = visibleIds.length > 0 || bindings.hasChannelVisibilityVerdict(scopeId)
    ? new Set(visibleIds.map(normalizedCloakId)) : null
  const canListen = activeClient.can('voice_listen', scopeId) === true
  return command => {
    const mode = bindings.mediaCommandChannelMode(command)
    return normalizedCloakId(command.scopeId) === normalizedCloakId(scopeId) && mode !== null
      && (visible === null || visible.has(normalizedCloakId(command.conversationId)))
      && (command.type === 'media_user' || mode === 'voice' && canListen)
  }
}

export function mediaCommandAuthorized(activeClient, bindings, command) {
  return readMediaPermissionAccess(activeClient, bindings, command.scopeId)(command)
}

export function handleMediaPermissionsUpdate(permissions, {
  activeClient, bindings, commands, invalidateCapture, emitEvent, onFatal, observedAt,
}) {
  try {
    const envelope = permissionsEnvelope(permissions, observedAt)
    // SDK 0.7.1 publishes its caches before permissionsUpdate. Notifications
    // include unchanged op-614 verdicts and op-22 selection responses. Read the
    // current authority rather than treating notification as a changed grant.
    const allowed = readMediaPermissionAccess(activeClient, bindings, permissions.serverId)
    if (commands?.revalidatePermissions(permissions.serverId, allowed))
      invalidateCapture('Cloak permissions changed; media must be revalidated.')
    emitEvent(envelope)
    return true
  } catch (reason) {
    // SDK EventEmitter contains thrown listeners as ordinary error events, so
    // explicitly enter the bridge's fatal shutdown for malformed authority.
    onFatal(reason)
    return false
  }
}

// A capture has its own cancellation lane: recording must not hold the voice
// control queue that invalidates it, or delay text delivery and status queries.
export function createMediaCommandRuntime({ getRuntime, getSession, lookupUser, authorize, emitResult,
  onCleanupUnconfirmed = () => {}, describeError = safeError }) {
  if (typeof authorize !== 'function') throw new Error('Cloak media requires current authorization.')
  const active = new Map()
  let captures = 0, closed = false, cleanupFailure = null
  const requireAuthorization = (command, entry = null) => {
    entry?.controller.signal.throwIfAborted()
    if (authorize(command) !== true)
      throw new Error('Cloak permissions or channel bindings do not authorize this media operation.')
  }
  const api = {
    handle(command) {
      let entry = null
      try {
        validateMediaCommand(command)
        if (closed || active.has(command.operationId) || active.size >= 16
            || command.type === 'media_capture' && captures !== 0)
          throw new Error('Cloak media capture admission is closed, busy or exhausted.')
        requireAuthorization(command)
        const session = getSession()
        if (command.type !== 'media_user' && (!session || session.scope !== 'room' || session.canListen !== true
            || session.scopeId !== command.scopeId || session.conversationId !== command.conversationId)
        ) throw new Error('Cloak media is unavailable in the requested bound room; no room was joined or moved.')
        const controller = new AbortController()
        entry = { controller, command, capture: command.type === 'media_capture', task: null }
        active.set(command.operationId, entry)
        if (entry.capture) captures++
      } catch (reason) {
        // A duplicate identity still has a native owner. Its rejection cannot
        // authenticate retirement of the original operation's possible files.
        const nativeSettled = !active.has(command?.operationId)
        if (!nativeSettled) {
          cleanupFailure ??= reason
          api.close('Cloak media received a duplicate unsettled operation identity.')
        }
        emitResult({ type: 'media_result', operationId: safeCorrelationId(command?.operationId),
          succeeded: false, nativeSettled, error: describeError(reason) })
        if (!nativeSettled) onCleanupUnconfirmed(reason)
        return Promise.resolve()
      }
      // Register the complete task before starting its asynchronous body. A
      // shutdown triggered by its result must be able to join this exact owner.
      entry.task = Promise.resolve().then(async () => {
        try {
          requireAuthorization(command, entry)
          let result
          if (command.type === 'media_user') result = await lookupUser(command, entry.controller.signal)
          else {
            const runtime = await getRuntime()
            requireAuthorization(command, entry)
            result = entry.capture
              ? await runtime.capture(command, { signal: entry.controller.signal })
              : await runtime.streams(command)
          }
          requireAuthorization(command, entry)
          // Files from joined native work remain owned by the server's exact
          // operation even when final authorization rejects their publication.
          emitResult({ type: 'media_result', operationId: command.operationId,
            succeeded: true, nativeSettled: true, result })
        } catch (reason) {
          const nativeSettled = reason?.mediaCleanupUnconfirmed !== true
          if (!nativeSettled) {
            cleanupFailure ??= reason
            api.close('Cloak native media cleanup is unconfirmed.')
          }
          emitResult({ type: 'media_result', operationId: command.operationId,
            succeeded: false, nativeSettled, error: describeError(reason) })
          if (!nativeSettled) onCleanupUnconfirmed(reason)
        } finally {
          active.delete(command.operationId)
          if (entry.capture) captures--
        }
      })
      return entry.task
    },
    cancel(operationId, reason = 'Cloak media capture was cancelled.') {
      active.get(operationId)?.controller.abort(new Error(reason))
    },
    cancelAll(reason = 'Cloak media session changed.') {
      for (const entry of active.values()) entry.controller.abort(new Error(reason))
    },
    revalidatePermissions(scopeId, allowed) {
      let captureRevoked = false
      for (const entry of active.values()) {
        if (normalizedCloakId(entry.command.scopeId) !== normalizedCloakId(scopeId)
            || allowed(entry.command)) continue
        if (!entry.controller.signal.aborted) {
          if (entry.capture) captureRevoked = true
          entry.controller.abort(new Error('Cloak permissions changed; media must be revalidated.'))
        }
      }
      return captureRevoked
    },
    close(reason = 'Cloak media commands are shutting down.') {
      closed = true
      api.cancelAll(reason)
    },
    async settled() {
      await Promise.allSettled([...active.values()].map(entry => entry.task))
      if (cleanupFailure) throw cleanupFailure
    },
  }
  return api
}

async function handleVoice(command, received = {}) {
  let playbackTiming = null
  let leaveOutcome = null
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateVoiceCommand(command)
    if (command.type === 'voice_join') {
      await ensureVoiceSession(client, command, { manual: true })
    } else if (command.type === 'voice_status') {
      await prepareVoiceStatus(client, command, voiceMedia !== null, async (current) => {
        try { await attachVoiceMedia(current) }
        catch (reason) { emit({ type: 'error', error: safeError(reason) }) }
      })
    } else if (command.type === 'voice_leave') {
      leaveOutcome = await leaveExpectedVoiceRoom(client, command, { beforeLeave: () => voiceRuntime?.manualLeave() })
    } else if (command.type === 'voice_stop') {
      const stopped = stopVoiceOutput({ music: voiceMusic, interlock: voicePlaybackInterlock, media: voiceMedia,
        decoder: voiceDecoder, nativeOwner: voiceNativeOwner })
      countVoiceDiagnostic('stop-word')
      emit({ type: 'voice_result', operationId: command.operationId, succeeded: true,
        session: voiceSessionEnvelope(client), stopped })
      return
    } else if (command.type === 'voice_play') {
      const stopMark = received.stopMark ?? voicePlaybackInterlock.stopMark()
      const departureMark = received.departureMark ?? voicePlaybackInterlock.departureMark()
      const requireWanted = () => {
        if (voicePlaybackInterlock.stoppedSince(stopMark))
          throw new Error('Cloak voice playback was stopped by the voice stop word.')
        if (voicePlaybackInterlock.departedSince(departureMark))
          throw new Error('Cloak voice playback was interrupted by a session change.')
      }
      if (!voiceMediaReadiness(voiceMedia, voiceReceiveError, voiceCaptureRoom).mediaReady)
        throw new Error('Cloak voice media is unavailable, disconnected or its receive stream failed.')
      const audioPath = await validateVoiceAudioPath(command.audioPath)
      let waitOutcome = 'none'
      const waitStartedAt = performance.now()
      if (command.awaitQuiet === true) {
        const media = voiceMedia
        waitOutcome = await voicePlaybackInterlock.waitBeforeFirstAudio(command, media, () =>
          waitForVoiceDeadAir({ isCurrent: () => voiceMedia === media && media?.isClosed !== true
            && !voicePlaybackInterlock.stoppedSince(stopMark)
            && !voicePlaybackInterlock.departedSince(departureMark) }))
        countVoiceDiagnostic(`dead-air-${waitOutcome}`)
      }
      const waitedMs = Math.round(performance.now() - waitStartedAt)
      requireWanted()
      // A reply is mixed into a playing track; otherwise it holds the player so no track starts
      // under it (voice-music.mjs). No await between this check and speak() below.
      const music = voiceMusic
      const mixing = music?.mixing() === true
      if (!mixing) await music?.hold()
      // Set once this piece has played and more of its reply may follow (voice-music.mjs REPLY_CONTINUES_MS).
      let continues = false
      try {
        // The stop word or a departure can also arrive while a playing track gives up the player.
        requireWanted()
        // Synthesis, spool validation and the dead-air wait can outlive a manual move or auto-follow.
        // Bind playback to its source room with no await before starting the player.
        validateVoicePlaybackTarget(command, client.voiceConnection())
        if (!voiceMediaReadiness(voiceMedia, voiceReceiveError, voiceCaptureRoom).mediaReady)
          throw new Error('Cloak voice media is not attached and connected.')
        const generation = voicePlaybackInterlock.begin()
        const decoder = createOwnedFfmpegResource(audioPath)
        voiceDecoder = decoder
        const playbackOwner = voiceNativeOwner
        let playbackError = null
        playbackTiming = { startedAt: new Date().toISOString(), endedAt: null, waitedMs, waitOutcome }
        try {
          const mixed = mixing ? music.speak(decoder.resource, { onStart: () => {
            playbackTiming.startedAt = new Date(Date.now() + playbackOwner.queuedMs()).toISOString()
          } }) : null
          if (mixed) {
            await mixed
            await playbackOwner.waitForQueuedAudio()
          } else await playAndDrainVoiceResource(voiceMedia.player, decoder.resource, playbackOwner)
          playbackTiming.endedAt = new Date().toISOString()
        }
        catch (reason) { playbackError = reason }
        try { decoder.stop(); await decoder.settled() }
        catch (cleanup) { throw new AggregateError(playbackError ? [playbackError, cleanup] : [cleanup], 'Cloak playback cleanup is unconfirmed.') }
        if (voiceDecoder === decoder) voiceDecoder = null
        if (voicePlaybackInterlock.stoppedSince(stopMark))
          throw new Error('Cloak voice playback was stopped by the voice stop word.')
        if (playbackError) throw playbackError
        if (voicePlaybackInterlock.interrupted(generation))
          throw new Error('Cloak voice playback was interrupted by a session change.')
        continues = command.continues === true
        if (mixing && continues) music.expectReply()
      } finally { if (!mixing) music?.release(continues) }
    }
    emit({ type: 'voice_result', operationId: command.operationId,
      succeeded: true, session: voiceSessionEnvelope(client),
      ...(command.type === 'voice_play' && playbackTiming ? { playback: playbackTiming } : {}),
      ...(command.type === 'voice_leave' ? { leave: leaveOutcome } : {}) })
    voiceRuntime?.refreshContextRoster()
  } catch (reason) {
    // The room did not change after all (an unknown room, a server the bot is not in): with no other invalidation since,
    // the media there can be captured as before.
    if (received.capture != null && received.capture === voiceCaptureGeneration && voiceMedia !== null) voiceCaptureReady = true
    emit({ type: 'voice_result', operationId: safeCorrelationId(command?.operationId),
      succeeded: false, error: safeError(reason) })
  }
}

// The pinned SDK spawn seam lets Harness join its actual ordinary child. The
// SDK resource's synchronous close() alone only sends a signal, not a join.
export function createOwnedFfmpegResource(audioPath, { spawnChild = spawn } = {}) {
  let child = null
  let joined = null
  const resource = ffmpegResource(audioPath, { sampleRate: 48_000, channels: 1,
    internals: { spawn(executable, args) {
      child = spawnChild(executable, args, { stdio: ['ignore', 'pipe', 'pipe'], detached: false })
      joined = new Promise(resolve => child.once('close', resolve))
      return child
    } },
  })
  return {
    resource,
    stop() { resource.close() },
    async settled() { await joined },
  }
}

// What the music player may play into: the attached, ready media of the bot's current voice channel.
function currentMusicMedia() {
  const session = voiceMedia, owner = voiceNativeOwner, connection = voiceMediaConnection
  const current = client?.voiceConnection()
  if (!session || !owner || !connection || !current
      || normalizedCloakId(current.serverId) !== normalizedCloakId(connection.serverId)
      || !voiceMediaReadiness(session, voiceReceiveError, voiceCaptureRoom).mediaReady) return null
  return { serverId: normalizedCloakId(connection.serverId), channelId: normalizedCloakId(connection.channelId), player: session.player,
    current: () => voiceMedia === session && session.isClosed !== true,
    takeQueuedMs: () => owner.takeQueuedMs(), queuedMs: () => owner.queuedMs() }
}

const pausedNote = (music, serverId) => music.paused(serverId) ? ' Music is paused; /resume to play.' : ''

// "@bot /play|/playlist|/skip|/clear|/pause|/resume|/queue|/nowplaying|/shuffle|/remove|/volume" from any channel of a server (docs/channels.md, "Voice music").
// Anyone who can mention the bot may use them; answers go to the channel the command came from.
async function handleMusicCommand(msg, command) {
  if (!voiceMusic || !musicVolumes || !validString(msg.serverId)) return
  const serverId = normalizedCloakId(msg.serverId)
  const connection = client?.voiceConnection()
  await runMusicCommand({ music: voiceMusic, volumes: musicVolumes, serverId, command,
    inVoice: Boolean(connection) && normalizedCloakId(connection.serverId) === serverId,
    // One line in /queue: no control characters, a bounded length.
    requester: cleanName(msg.authorName)?.replace(/[\u0000-\u001f\u007f]+/g, ' ').trim().slice(0, 64) || null,
    reply: text => msg.reply(text).catch(reason => emit({ type: 'error', error: safeError(reason) })),
    reportError: reason => emit({ type: 'error', error: safeError(reason) }) })
}

// What "@bot /music" answers: every text command in one message.
export const MUSIC_HELP = [
  'Music commands (start the message by mentioning me):',
  '/play <YouTube link>: queue one song',
  '/playlist <YouTube link>: queue a whole playlist',
  '/pause, /resume, /skip',
  '/queue, /nowplaying',
  '/shuffle, /remove <number>',
  '/volume <1-10>',
  '/clear: stop the music and clear the queue',
].join('\n')

// One text music command against the player; every answer goes through reply. inVoice: the bot is in a
// voice channel of this server.
export async function runMusicCommand({ music, volumes, serverId, command, inVoice, requester, reply, reportError }) {
  try {
    if (command.name === 'play' || command.name === 'playlist') {
      const whole = command.name === 'playlist'
      if (whole ? command.playlistId === null : command.videoId === null && command.playlistId === null)
        return await reply(whole ? 'Mention me with /playlist and a YouTube or YouTube Music playlist link.'
          : 'Mention me with /play and a YouTube or YouTube Music link.')
      if (!inVoice) return await reply("I'm not in a voice channel in this server.")
      const result = await queueMusic(music, { serverId, videoId: command.videoId, playlistId: command.playlistId,
        whole, requester, reply })
      if (result === null)
        return await reply('The playlist was not queued: the queue was cleared or replaced while I read it.')
      if (!whole && result.videoId !== null) {
        if (result.place > 0 || music.paused(serverId))
          await reply(`Queued as #${result.place + 1}: ${musicWatchUrl(result.videoId)}${pausedNote(music, serverId)}`)
        return
      }
      const name = result.title ? `"${result.title}"` : 'the playlist'
      if (!whole) {
        if (result.place > 0 || music.paused(serverId))
          await reply(`Queued as #${result.place + 1}: the first song of ${name}.${pausedNote(music, serverId)}`)
        return
      }
      const cut = result.total !== null && result.total > result.added
      await reply(`Queued ${result.added}${cut ? ` of ${result.total}` : ''} track${result.added === 1 ? '' : 's'} from ${name}`
        + (result.place > 0 ? `, starting at #${result.place + 1}.` : '.')
        + (cut ? ` The queue holds ${MUSIC_QUEUE_MAX} tracks.` : '') + pausedNote(music, serverId))
    } else if (command.name === 'skip') {
      await reply(!music.skip(serverId) ? 'Nothing is playing.'
        : music.paused(serverId) ? 'Skipped. Music is still paused; /resume to play.' : 'Skipped.')
    } else if (command.name === 'clear') {
      await reply(music.clear(serverId) ? 'Stopped, and cleared the queue.' : 'The queue is already empty.')
    } else if (command.name === 'stop') {
      // Not a command any more: an easy slip that would lose the whole queue.
      await reply('Use /pause to pause, or /clear to stop the music and clear the queue.')
    } else if (command.name === 'music') {
      await reply(MUSIC_HELP)
    } else if (command.name === 'pause') {
      const outcome = music.pause(serverId)
      await reply(outcome === 'paused' ? 'Paused.' : outcome === 'already' ? 'Already paused.' : 'Nothing is playing.')
    } else if (command.name === 'resume') {
      await reply(music.resume(serverId) ? 'Resumed.' : 'Nothing is paused.')
    } else if (command.name === 'nowplaying') {
      const track = music.nowPlaying(serverId)
      await reply(track === null ? 'Nothing is playing.' : formatNowPlaying(track))
    } else if (command.name === 'queue') {
      await reply(formatQueue(music.nowPlaying(serverId), music.upcoming(serverId)))
    } else if (command.name === 'shuffle') {
      const count = music.shuffle(serverId)
      await reply(count < 2 ? 'There is nothing to shuffle.' : `Shuffled ${count} upcoming tracks.`)
    } else if (command.name === 'remove') {
      if (command.number === null) return await reply('Mention me with /remove and a number from /queue.')
      // #1 is the current track, which may be playing, paused or still getting ready, or there may be none.
      if (command.number === 1)
        return await reply(music.nowPlaying(serverId) === null ? 'The queue is empty.' : '#1 is the current track; use /skip for it.')
      const removed = music.remove(serverId, command.number)
      await reply(removed === null ? `There is no #${command.number} in the queue.`
        : `Removed #${command.number}: ${removed.title ?? removed.url}.`)
    } else if (command.level === null) {
      await reply(`Volume is ${volumes.get(serverId)}/10.`)
    } else if (command.level === 'invalid') {
      await reply('Volume must be a whole number from 1 to 10.')
    } else {
      try { await volumes.set(serverId, command.level) }
      catch (reason) {
        reportError(reason)
        return await reply(`Volume set to ${command.level}/10, but it could not be saved; it resets when I restart.`)
      }
      await reply(`Volume set to ${command.level}/10.`)
    }
  } catch (reason) {
    await reply(`Couldn't do that: ${safeError(reason)}`)
  }
}

// Queues one song (a video, else a playlist's first song) or, with whole, a playlist; with a query
// instead of ids, the first matching song or playlist from a YouTube search. Resolves
// { videoId, place, added, title, total } (videoId null for a playlist), { added: 0 } when a
// search finds nothing, or null when the queue was cleared or replaced during a lookup.
async function queueMusic(music, { serverId, videoId = null, playlistId = null, query = null, whole = false,
  when = 'last', requester, requesterTag = null, reply }) {
  if (query !== null) {
    const search = musicSearch
    if (!search) throw new Error('Music search is unavailable.')
    if (!whole) {
      let found = null
      const result = await music.enqueueLookup({ serverId, requester, requesterTag, reply, when, lookup: async (room, signal) => {
        found = firstPlayable(await search(query, 'video', signal))
        return { title: null, tracks: found ? [{ videoId: found.videoId, title: found.title, duration: found.duration }] : [], total: null }
      } })
      return result && { ...result, videoId: found?.videoId ?? null, title: found?.title ?? null }
    }
    const result = await music.enqueueLookup({ serverId, requester, requesterTag, reply, when, lookup: async (room, signal) => {
      const [found] = await search(query, 'playlist', signal)
      if (!found) return { title: null, tracks: [], total: null }
      const listed = await musicPlaylists(found.playlistId, room, signal)
      return { ...listed, title: listed.title ?? found.title }
    } })
    return result && { ...result, videoId: null }
  }
  if (!whole && videoId !== null) {
    const { place, added } = music.enqueue({ serverId, tracks: [{ videoId }], requester, requesterTag, reply, when })
    return { videoId, place, added, title: null, total: null }
  }
  const result = await music.enqueuePlaylist({ serverId, playlistId, limit: whole ? undefined : 1, requester, requesterTag, reply, when })
  return result && { ...result, videoId: null }
}

const MUSIC_TOOL_MAX_ROOMS = 100
// played is Core's own (generate_audio's "played" source), never one of the agent's cloak_music actions.
const MUSIC_TOOL_ACTIONS = new Set(['search', 'play', 'playlist', 'pause', 'resume', 'skip', 'clear', 'shuffle', 'volume', 'remove', 'status', 'played'])

// The agent's cloak_music tool (Core's CloakToolService validates and authorizes it first). The
// result is data for the agent: what happened in a sentence, and the music's state afterwards.
// conversationIds are the voice rooms the calling conversation is bound to in scopeId; requesterTag
// is an opaque name for the calling owner, kept on the tracks it queues.
export function validateMusicToolCommand(command) {
  const optionalString = (name, maximum) => command[name] == null || validString(command[name], maximum)
  const optionalInteger = (name, minimum, maximum) => command[name] == null
    || Number.isSafeInteger(command[name]) && command[name] >= minimum && command[name] <= maximum
  if (!command || typeof command !== 'object' || !validString(command.operationId, 100)
      || !validString(command.scopeId) || !MUSIC_TOOL_ACTIONS.has(command.action)
      || !Array.isArray(command.conversationIds) || command.conversationIds.length < 1
      || command.conversationIds.length > MUSIC_TOOL_MAX_ROOMS || !command.conversationIds.every(id => validString(id))
      || !validString(command.requesterTag, 100)
      || !optionalString('query', 200) || !optionalString('url', 2_048) || !optionalString('requester', 64)
      || command.when != null && !['now', 'next', 'last'].includes(command.when)
      || command.kind != null && !['song', 'playlist'].includes(command.kind)
      || !optionalInteger('level', 1, 10) || !optionalInteger('change', -9, 9)
      || !(command.action === 'played' ? Number.isSafeInteger(command.number) && command.number >= 1 && command.number <= MUSIC_PLAYED_KEPT
        : optionalInteger('number', 2, 10_000)))
    throw new Error('Invalid Cloak music command.')
  return command
}

// The bot's one voice session is the connection's, shared by every owner with a binding in the
// server: the agent acts only while the bot is in a room its conversation is bound to (search
// touches no room and is always allowed, and played reads a track that played in one of those rooms,
// wherever the bot is now). Null when it may act, else why not.
export function musicRoomRefusal(connection, command) {
  if (command.action === 'search' || command.action === 'played') return null
  const serverId = normalizedCloakId(command.scopeId)
  if (!connection || normalizedCloakId(connection.serverId) !== serverId
      || !command.conversationIds.some(id => normalizedCloakId(id) === normalizedCloakId(connection.channelId)))
    return "The bot is not in this conversation's voice channel, so nothing was changed."
  return null
}

// A track another owner's agent queued keeps its title but not who asked: that name came from that
// owner's private channel history. Names of native /play commands are the server's own.
const musicRequester = (track, requesterTag) => track.requester && (track.requesterTag == null || track.requesterTag === requesterTag)
  ? { requested_by: track.requester } : {}

// The tracks that started playing in the conversation's rooms (conversationIds), newest first: number 1
// is the song playing now or the one that just played. generate_audio names them "played" and "played:N".
export function recentlyPlayedInRooms(music, serverId, conversationIds) {
  const rooms = new Set(conversationIds.map(normalizedCloakId))
  return music.recentlyPlayed(serverId).filter(track => track.channelId !== null && rooms.has(track.channelId))
}

export function musicState(music, volumes, serverId, detailed, requesterTag, conversationIds = []) {
  const now = music.nowPlaying(serverId)
  const upcoming = music.upcoming(serverId)
  const describe = (track, number) => ({ number, title: track.title ?? track.url,
    ...(track.duration ? { length: formatMusicTime(track.duration) } : {}), ...musicRequester(track, requesterTag) })
  return {
    now_playing: now === null ? null : { ...describe(now, 1), state: now.state, position: formatMusicTime(now.elapsed) },
    volume: volumes.get(serverId),
    upcoming_count: upcoming.length,
    ...(detailed ? {
      upcoming: upcoming.slice(0, 20).map((track, index) => describe(track, index + 2)),
      recent_failures: music.recentFailures(serverId).map(failure => ({ title: failure.title ?? failure.url, reason: failure.reason })),
      recently_played: recentlyPlayedInRooms(music, serverId, conversationIds).map((track, index) => describe(track, index + 1)),
    } : {}),
  }
}

// One search at a time (it runs two yt-dlp lookups in parallel); shutdown abandons it.
let musicSearching = false
let musicSearchController = new AbortController()

// Candidates for the agent to choose from: for songs, YouTube Music's songs (named with their
// channel, often "<artist> - Topic") and YouTube's videos (channel, length, views); for playlists,
// YouTube's playlists. Each carries the url to pass to play or playlist.
async function searchMusicCandidates(query, kind) {
  const search = musicSearch
  if (!search) throw new Error('Music search is unavailable.')
  if (musicSearching) throw new Error('Another music search is still running; try again in a moment.')
  musicSearching = true
  const signal = AbortSignal.any([musicSearchController.signal, AbortSignal.timeout(90_000)])
  try {
    if (kind === 'playlist')
      return (await search(query, 'playlist', signal)).map(found => ({ source: 'youtube_playlist',
        title: found.title, url: musicPlaylistUrl(found.playlistId) }))
    const [songs, videos] = await Promise.allSettled([search(query, 'music', signal), search(query, 'video', signal)])
    if (songs.status === 'rejected' && videos.status === 'rejected') throw videos.reason
    const describe = musicDescribe
    const named = songs.status === 'fulfilled'
      ? await Promise.all(songs.value.map(song => describe ? describe(song.videoId, signal).catch(() => null) : null)) : []
    return musicCandidates(songs.status === 'fulfilled' ? songs.value : [], named,
      videos.status === 'fulfilled' ? videos.value : [])
  } finally { musicSearching = false }
}

// YouTube Music songs first (named[i] is song i's oEmbed { title, author } or null), then the
// YouTube videos that can play (a live stream or one over the length limit could not).
export function musicCandidates(songs, named, videos) {
  return [
    ...songs.map((song, index) => ({ source: 'youtube_music_song', title: song.title ?? named[index]?.title ?? null,
      ...(named[index]?.author ? { artist: named[index].author } : {}), url: musicWatchUrl(song.videoId) })),
    ...videos.filter(video => firstPlayable([video]) !== null).map(video => ({ source: 'youtube_video', title: video.title,
      ...(video.channel ? { channel: video.channel } : {}), length: formatMusicTime(video.duration),
      ...(video.views !== null ? { views: video.views } : {}), url: musicWatchUrl(video.videoId) })),
  ]
}

async function handleMusicTool(command) {
  validateMusicToolCommand(command)
  const music = voiceMusic, volumes = musicVolumes
  if (!music || !volumes) throw new Error('Music is unavailable while the Cloak bridge starts or stops.')
  const serverId = normalizedCloakId(command.scopeId)
  const requester = command.requester ?? null
  const requesterTag = command.requesterTag
  const action = command.action
  const refusal = musicRoomRefusal(client?.voiceConnection(), command)
  if (refusal !== null) throw new Error(refusal)
  if (action === 'played') {
    // Core resolves generate_audio's "played:N" here and downloads the video again itself (audio-source.mjs).
    const recent = recentlyPlayedInRooms(music, serverId, command.conversationIds)
    const track = recent[command.number - 1]
    if (!track) throw new Error(recent.length === 0
      ? 'Nothing has played in this voice channel since the bot started.'
      : `Only ${recent.length} track${recent.length === 1 ? ' has' : 's have'} played here recently; played:${command.number} does not exist.`)
    return { video_id: track.videoId, title: track.title ?? track.url, url: track.url,
      ...(track.duration ? { length: formatMusicTime(track.duration) } : {}), ...musicRequester(track, requesterTag) }
  }
  // Tracks the agent queues have no message to answer: the agent speaks the outcome itself, and
  // a later failure is reported in status (recent_failures).
  const reply = () => {}
  let message
  if (action === 'search') {
    if (command.query == null) throw new Error('search needs a query.')
    const kind = command.kind ?? 'song'
    const candidates = await searchMusicCandidates(command.query, kind)
    return { message: candidates.length === 0 ? `Nothing playable was found for "${command.query}".`
      : `${candidates.length} candidate${candidates.length === 1 ? '' : 's'} for "${command.query}". Pick the one that best matches the request and call ${kind === 'playlist' ? 'playlist' : 'play'} with its url; if none is a confident match, say what you found or ask.`,
      candidates }
  }
  if (action === 'play' || action === 'playlist') {
    const whole = action === 'playlist'
    let videoId = null, playlistId = null, query = null
    if (command.url != null) {
      const link = youtubeLink(command.url)
      if (!link || (whole ? link.playlistId === null : link.videoId === null && link.playlistId === null))
        throw new Error(whole ? 'That is not a YouTube or YouTube Music playlist link.' : 'That is not a YouTube or YouTube Music link.')
      ;({ videoId, playlistId } = link)
    } else if (command.query != null) query = command.query
    else throw new Error(`${action} needs a query (what to search for) or a url.`)
    const result = await queueMusic(music, { serverId, videoId, playlistId, query, whole,
      when: command.when ?? 'last', requester, requesterTag, reply })
    if (result === null) message = 'Nothing was queued: the queue was cleared or replaced while the lookup ran.'
    else if (result.added === 0) message = `No playable ${whole ? 'playlist' : 'song'} was found for "${query}".`
    else {
      const what = whole ? `${result.added} track${result.added === 1 ? '' : 's'} from ${result.title ? `"${result.title}"` : 'the playlist'}`
        : result.title ? `"${result.title}"` : 'the song'
      message = `Queued ${what}` + (result.place === 0 ? '; it starts now.' : ` as #${result.place + 1}.`)
        + (whole && result.total !== null && result.total > result.added ? ` The playlist has ${result.total}; the queue holds ${MUSIC_QUEUE_MAX}.` : '')
        + (music.paused(serverId) ? ' Music is paused, so it waits until resumed.' : '')
    }
  } else if (action === 'pause') {
    const outcome = music.pause(serverId)
    message = outcome === 'paused' ? 'Paused.' : outcome === 'already' ? 'It was already paused.' : 'Nothing is playing.'
  } else if (action === 'resume') message = music.resume(serverId) ? 'Resumed.' : 'Nothing is paused.'
  else if (action === 'skip') message = music.skip(serverId) ? 'Skipped to the next track.' : 'Nothing is playing.'
  else if (action === 'clear') message = music.clear(serverId) ? 'Stopped and cleared the queue.' : 'The queue was already empty.'
  else if (action === 'shuffle') {
    const count = music.shuffle(serverId)
    message = count < 2 ? 'There was nothing to shuffle.' : `Shuffled ${count} upcoming tracks.`
  } else if (action === 'remove') {
    if (command.number == null) throw new Error('remove needs the track number from status (2 or more).')
    const removed = music.remove(serverId, command.number)
    message = removed === null ? `There is no #${command.number} in the queue.` : `Removed #${command.number}: ${removed.title ?? removed.url}.`
  } else if (action === 'volume') {
    if ((command.level == null) === (command.change == null)) throw new Error('volume needs exactly one of level (1-10) or change (-9 to 9).')
    const level = command.level ?? Math.max(1, Math.min(10, volumes.get(serverId) + command.change))
    try { await volumes.set(serverId, level); message = `Volume set to ${level}/10.` }
    catch (reason) {
      emit({ type: 'error', error: safeError(reason) })
      message = `Volume set to ${level}/10 for now; it could not be saved and resets when the bot restarts.`
    }
  } else message = 'Current music status.'
  return { message, ...musicState(music, volumes, serverId, action === 'status', requesterTag, command.conversationIds) }
}

async function startMusic(config) {
  const directory = join(config.mediaRoot, 'music')
  await prepareMusicDirectory(directory)
  const volumes = createMusicVolumes(join(dirname(config.keystorePath), 'music-volume.json'))
  try { await volumes.load() }
  catch (reason) { emit({ type: 'error', error: safeError(reason) }) }
  const onError = reason => emit({ type: 'error', error: safeError(reason) })
  const playlists = createYtDlpPlaylistReader()
  musicDescribe = createOEmbedDescriber()
  musicPlaylists = playlists
  musicSearch = createYtDlpSearch()
  musicSearchController = new AbortController()
  musicVolumes = volumes
  voiceMusic = createMusicPlayer({
    media: currentMusicMedia,
    download: createYtDlpDownloader({ directory }),
    listPlaylist: playlists,
    describe: musicDescribe,
    decode: createMusicDecoder,
    volume: serverId => volumes.get(serverId),
    removeFile: path => rm(path, { force: true }),
    onError,
  })
}

function shutdown(exitCode = 0) {
  if (shutdownTask) return shutdownTask
  stopping = true
  shutdownTask = (async () => {
    try { await quiesce() }
    catch (reason) { emit({ type: 'error', error: safeError(reason) }); exitCode = 1 }
    process.exitCode = exitCode
    if (outputStream && !outputStream.destroyed && !outputStream.writableEnded)
      outputStream.end()
    // The supervisor bounds shutdown and owns any forced group cleanup. Normal
    // exit follows joined work and SDK key flush, never just a stop request.
    process.stdin.destroy()
  })()
  return shutdownTask
}

function quiesce() {
  if (quiescing) return quiescing
  directoryEpoch = { ready: false }
  directoryRuntime?.close()
  nameResolver?.close()
  const runtimes = [bindingRuntime, threadRecoveryRuntime, voiceRuntime, forumRuntime].filter(Boolean)
  for (const runtime of runtimes) runtime.stop()
  for (const queue of commandQueues) queue.close()
  const activeClient = client
  mediaCommandRuntime?.close()
  invalidateMediaCaptures('Cloak account is shutting down.')
  const music = voiceMusic
  voiceMusic = null
  musicSearchController.abort(new Error('Cloak account is shutting down.'))
  const musicClosed = music?.close()
  interruptVoicePlayback({ departing: true })
  quiescing = (async () => {
    const failures = []
    // Admission is closed first. Existing native work retains its client and
    // keystore through completion; queued work is explicitly not dispatched.
    const joined = await Promise.allSettled([
      ...runtimes.map(runtime => runtime.settled()),
      ...commandQueues.map(queue => queue.settled()), directoryRuntime?.settled(),
      mediaCommandRuntime?.settled(), inboundLane?.settled(), musicClosed, musicVolumes?.settled(), ...musicOperations,
    ])
    for (const result of joined) if (result.status === 'rejected') failures.push(result.reason)
    try { await mediaCaptureLoading; await mediaCaptureRuntime?.cleanup() }
    catch (reason) { failures.push(reason) }
    try { await detachVoiceMedia() } catch (reason) { failures.push(reason) }
    if (activeClient?.voiceConnection()) {
      try { await activeClient.leaveVoice() } catch (reason) { failures.push(reason) }
    }
    try { if (activeClient) await activeClient.destroy() } catch (reason) { failures.push(reason) }
    try { checkedKeystore?.assertHealthy() } catch (reason) { failures.push(reason) }
    if (failures.length) throw new AggregateError(failures, 'Cloak shutdown did not complete cleanly.')
    bindingRuntime = null
    threadRecoveryRuntime = null
    voiceRuntime = null
    directoryRuntime = null
    voiceContext = null
    forumRuntime = null
    nameResolver = null
    inboundLane = null
    configureForumTargets = null
    forumParentKeys.clear()
    client = null
    checkedKeystore = null
    activityReactionIds = null
    mediaCaptureRuntime = null
    mediaCommandRuntime = null
    musicVolumes = null
    musicPlaylists = null
    musicSearch = null
    musicDescribe = null
  })().catch(reason => { quiescing = null; throw reason })
  return quiescing
}

async function start(raw) {
  const config = parseStartup(raw)
  // Core starts node with --expose-gc (CloakBridgeLauncher.BridgeArguments); without it a download
  // would keep its memory past Core's media lease (downloadAttachmentToSpool).
  if (typeof globalThis.gc !== 'function')
    throw new Error('The Cloak bridge must run with node --expose-gc to return attachment download memory.')
  seedNativeObservedAt(config.nativeObservedAtFloor)
  credentialToRedact = config.token
  mediaRoot = config.mediaRoot
  configureOutboundAttachmentLimits(config.outboundAttachmentLimits)
  configureInboundAttachmentLimit(config.inboundAttachmentMaxBytes)
  if (config.mode === 'runtime') await startMusic(config)
  const names = new VisibleNameCache()
  mediaCommandRuntime = createMediaCommandRuntime({
    getRuntime: ensureMediaCaptureRuntime,
    getSession: currentCaptureSession,
    authorize: command => mediaCommandAuthorized(client, bindingRuntime, command),
    lookupUser: (command, signal) => lookupCloakUser(client, command, signal, async () => {
      const session = currentCaptureSession()
      if (!session || session.scopeId !== command.scopeId || session.conversationId !== command.conversationId) return []
      return (await ensureMediaCaptureRuntime()).streams({ type: 'media_streams',
        operationId: command.operationId, scopeId: command.scopeId, conversationId: command.conversationId }).streams
    }).then((result) => {
      for (const person of result.users)
        if (person.profileAvailable) names.profile(command.scopeId, person.userId, person)
      return result
    }),
    emitResult: emit,
    onCleanupUnconfirmed: () => {
      terminalFailure = true
      emit({ type: 'fatal', category: 'media_cleanup_failed',
        error: 'Cloak media cleanup is unconfirmed; account shutdown and physical settlement are required.' })
      void shutdown(1)
    },
  })
  voiceAllowInsecure = config.allowInsecure
  voiceTurnMode = config.voiceTurnDetection
  activityReactionIds = null
  const keystore = createCheckedKeystore(createDurableFileKeystore(config.keystorePath),
    config.token.split('.')[0], config.requireExistingIdentity, () => {
      terminalFailure = true
      emit({ type: 'fatal', category: 'keystore_persistence_failed',
        error: 'Cloak canonical keystore persistence failed; authentication/readiness is unconfirmed. Failed work will not be replayed.' })
      void shutdown(1)
    })
  checkedKeystore = keystore
  const activeClient = new Client({
    token: config.token, keystore,
    ...(config.gatewayUrl ? { url: config.gatewayUrl } : {}),
    ...(config.restUrl ? { restUrl: config.restUrl } : {}),
    ...(config.livekitUrl ? { livekitUrl: config.livekitUrl } : {}),
    ...(config.allowInsecure ? { allowInsecure: true } : {}),
    idleTimeoutMs: 60_000,
    requiredPermissions: REQUIRED_PERMISSIONS,
  })
  client = activeClient
  directoryRuntime = createDirectoryCommandRuntime(activeClient, {
    enqueue: operation => directoryQueue.run(operation), getEpoch: () => directoryEpoch,
    isCurrent: () => client === activeClient && !stopping && !terminalFailure,
    emitResult: (result) => {
      if (result.succeeded && Array.isArray(result.data?.users))
        for (const user of result.data.users) names.profile(result.data.scopeId, user.nativeUserId, user)
      return emit(result)
    },
    serialize: serializeOutboundLine, errorText: safeError,
  })
  nameResolver = createVisibleNameResolver({ client: () => activeClient, cache: names,
    onFailure: reason => emit({ type: 'diagnostic',
      message: `visible name lookup failed: ${safeError(reason)}`.slice(0, 4_000) }) })
  const resolver = nameResolver
  // Message-ordered events (messages, commands, answers, edits, deletes) leave through
  // one lane, so an envelope waiting for a name never lets a later event overtake it.
  const lane = createNamedLane({ emit, onError: reason => emit({ type: 'error', error: safeError(reason) }),
    resolver, self: () => activeClient.user })
  inboundLane = lane
  bindingRuntime = createBindingRuntime(activeClient, {
    ingest: (message, recovered) => {
      if (recentMessages.has(message?.messageId)) return false
      return ingestMessage(message, recovered)
    },
  })
  voiceRuntime = createVoiceRuntime(activeClient, {
    enqueue: (operation) => voiceQueue.runInternal(operation),
    onContextFailure: (reason) => {
      invalidateVoiceContext()
      emit({ type: 'error', error: safeError(reason) })
    },
    onContextChanged: () => {
      voiceSpeakerInvalidation?.()
      voiceReceiveFrames?.refreshMuteState(identity => voiceRuntime?.speakerMuted(identity) === true)
      voiceContext?.publish()
    },
    contextAccess: connection => mediaCommandAuthorized(activeClient, bindingRuntime, {
      type: 'media_streams', scopeId: connection.serverId, conversationId: connection.channelId,
    }),
  })
  voiceContext = createVoiceContextPublisher({
    getConnection: () => activeClient.voiceConnection(),
    readSession: () => voiceSessionEnvelope(activeClient),
    allowed: connection => voiceContextReceiving
      && voiceCaptureRoom?.mediaConnected === true
      && voiceRuntime?.contextTargetAllowed(connection) === true,
    emitEvent: emit,
  })
  // The sender is answered once Core has authorized them (rejectionEnvelope); what cannot even be addressed is dropped.
  const emitRejection = (msg, reason, dropReason) => {
    try {
      lane.pushNamed(rejectionEnvelope(msg, activeClient.messageLocation(msg.messageId)?.groupId, reason), msg.authorName)
    } catch {
      emit({ type: 'dropped', reason: dropReason, eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
    }
  }
  const emitCommand = (msg, command, argument = null) => {
    if (msg.authorId === activeClient.user?.id) return
    if (argument !== null && !validString(argument, commandArgumentLimit(command))) {
      emitRejection(resolveThreadParent(msg, activeClient), `argument_too_long:${command.name}`, 'control_argument_too_large')
      return
    }
    msg = resolveThreadParent(msg, activeClient)
    try {
      const envelope = commandEnvelope(
        msg, activeClient.messageLocation(msg.messageId)?.groupId, command, argument)
      rememberMessage(msg)
      lane.pushNamed(envelope, msg.authorName)
    } catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_inbound',
        eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
    }
  }
  const emitHelp = (msg) => emitCommand(msg, { name: 'help', kind: 'control', option: null })
  registerNativeCommands(activeClient.commands, config.commands, emitCommand)
  activeClient.on('commandError', ({ name, error, message, reason }) => {
    if (reason === 'parse' && message) {
      emitHelp(message)
      return
    }
    emit({ type: 'error', error: safeError(
      `Cloak /${name ?? 'unknown'} command ${reason ?? 'handler'} failed: ${safeError(error)}`) })
  })
  activeClient.on('error', (reason) => emit({ type: 'error', error: safeError(reason) }))
  activeClient.on('reconnecting', ({ attempt, delayMs }) => {
    directoryEpoch = { ready: false }
    invalidateVoiceContext()
    invalidateMediaCaptures('Cloak connection is reconnecting.')
    bindingRuntime?.disconnected()
    threadRecoveryRuntime?.disconnected()
    voiceRuntime?.disconnected()
    forumRuntime?.disconnected()
    emit({ type: 'lifecycle', status: 'reconnecting', attempt, delayMs })
  })
  activeClient.on('reconnected', () => {
    directoryEpoch = { ready: !stopping && !terminalFailure }
    const hadMediaSession = voiceMedia !== null
    invalidateMediaCaptures('Cloak connection was replaced.')
    interruptVoicePlayback()
    void voiceQueue.runInternal(async () => {
      // The SDK's reconnect rejoin announces voiceRejoined, which re-attaches.
      // Release only media whose membership did not survive the reconnect.
      if (hadMediaSession) await releaseVoiceMediaAfterDisconnect(activeClient, detachVoiceMedia)
      const connection = activeClient.voiceConnection()
      if (connection) await activeClient.refreshVoiceRoster(connection.serverId)
      voiceRuntime?.refreshContextRoster()
    })
      .catch((reason) => emit({ type: 'error', error: safeError(reason) }))
    voiceRuntime?.reconnected()
    forumRuntime?.reconnected()
    if (!stopping) resumeBindingAfterReconnect(bindingRuntime, emit, activeClient.resumedLastLogin === true)
    if (!stopping) threadRecoveryRuntime?.reconnected()
  })
  activeClient.on('disconnect', (reason) => {
    directoryEpoch = { ready: false }
    if (stopping || terminalFailure) return
    invalidateVoiceContext()
    invalidateMediaCaptures('Cloak connection disconnected.')
    const terminal = terminalDisconnectEnvelope(reason)
    if (terminal) {
      terminalFailure = true
      emit(terminal)
      void quiesce().catch(reason => emit({ type: 'error', error: safeError(reason) }))
    } else {
      bindingRuntime?.disconnected()
      threadRecoveryRuntime?.disconnected()
      voiceRuntime?.disconnected()
      forumRuntime?.disconnected()
      emit({ type: 'lifecycle', status: 'disconnected', error: safeError(reason) })
    }
  })
  activeClient.on('raw', (frame) => {
    if (Array.isArray(frame) && frame[0] === Op.SEND_VOICE_CHANNEL_DATA) {
      // SDK 0.7.1 emits raw before mutating its roster cache. Observe the
      // completed synchronous decode, and never act on raw native columns.
      queueMicrotask(() => observeVoiceContext())
    }
    if (Array.isArray(frame) && frame[0] === Op.BOT_PERMISSION_VERDICT
        && validString(String(frame[1] ?? ''))) {
      const visibleIds = Array.isArray(frame[4])
        ? frame[4].map(normalizedCloakId).sort() : frame[4] ?? null
      const signature = createHash('sha256').update(JSON.stringify([
        frame[2] ?? null, frame[3] ?? null, visibleIds,
      ])).digest('hex')
      // SDK op-614 always establishes the catalog, defaulting missing/nonarray
      // channel lists to an authoritative empty set.
      bindingRuntime?.permissionVerdict(String(frame[1]), signature, true)
    }
  })
  activeClient.on('permissionsUpdate', (permissions) => {
    if (stopping || client !== activeClient || terminalFailure) return
    handleMediaPermissionsUpdate(permissions, {
      activeClient, bindings: bindingRuntime, commands: mediaCommandRuntime,
      invalidateCapture: invalidateCaptureAuthorization,
      emitEvent: emit,
      observedAt: new Date(nextNativeObservedAt(Date.now())).toISOString(),
      onFatal: reason => { emit({ type: 'fatal', error: safeError(reason) }); void shutdown(1) },
    })
    observeVoiceContext()
  })
  const emitTopology = (kind, value, refreshBinding = false) => {
    try {
      const envelope = topologyEnvelope(kind, value)
      emit(envelope)
      if (refreshBinding) refreshBindingAfterTopology(bindingRuntime, envelope)
      observeVoiceContext()
      return envelope
    } catch (reason) {
      emit({ type: 'error', error: safeError(reason) })
      return null
    }
  }
  activeClient.on('guildCreate', (guild) => emitTopology('scope_available', guild, true))
  activeClient.on('guildDelete', (guild) => {
    // A watched-list deletion may leave SDK catalogs intact. Only the actual
    // cache retirement (BOT_REMOVED_FROM_SERVER) ends their known-empty lifetime.
    bindingRuntime?.forgetScopePermissions(guild.id)
    if (mediaCommandRuntime?.revalidatePermissions(guild.id, () => false))
      invalidateCaptureAuthorization('Cloak server is no longer available.')
    emitTopology('scope_unavailable', guild)
  })
  activeClient.on('serverUpdate', (event) => emitTopology('scope_changed', event, true))
  activeClient.on('serverDelete', (event) => emitTopology('scope_unavailable', event))
  activeClient.on('channelCreate', (event) =>
    emitTopology('conversation_available', event, true))
  activeClient.on('channelUpdate', (event) =>
    emitTopology('conversation_changed', event, true))
  activeClient.on('channelDelete', (event) =>
    emitTopology('conversation_unavailable', event, true))
  activeClient.on('groupCreate', (event) => emitTopology('group_changed', event))
  activeClient.on('groupUpdate', (event) => emitTopology('group_changed', event))
  activeClient.on('groupDelete', (event) => emitTopology('group_changed', event))
  activeClient.on('threadDelete', (event) =>
    emitTopology('subconversation_unavailable', event, true))
  activeClient.on('forumPostUpdate', (event) =>
    emitTopology('subconversation_changed', event))
  activeClient.on('forumPostDelete', (event) =>
    emitTopology('subconversation_unavailable', event))
  const releaseDisconnectedVoiceMedia = () => {
    invalidateVoiceContext()
    interruptVoicePlayback({ departing: true })
    void voiceQueue.runInternal(() =>
      releaseVoiceMediaAfterDisconnect(activeClient, detachVoiceMedia))
      .catch((reason) => emit({ type: 'error', error: safeError(reason) }))
  }
  // Every intentional own leave already detaches before the SDK call. Its
  // echoed voiceLeave can arrive after a room switch has attached the
  // replacement session, so it must not enqueue a second, stale detach.
  // Moderator moves/removals have the dedicated voiceDisconnect event.
  activeClient.on('voiceDisconnect', () => {
    voiceRuntime?.moderatorDisconnect()
    releaseDisconnectedVoiceMedia()
  })
  activeClient.on('voiceRejoined', ({ connection }) => {
    if (stopping || terminalFailure) return
    invalidateVoiceContext()
    invalidateMediaCaptures('Cloak voice membership was replaced.')
    interruptVoicePlayback()
    void voiceQueue.runInternal(async () => {
      if (!await restoreVoiceMediaAfterRejoin(activeClient, connection,
        () => voiceMediaConnection, detachVoiceMedia, attachVoiceMedia)) return
      await activeClient.refreshVoiceRoster(connection.serverId)
      voiceRuntime?.refreshContextRoster()
    }).catch((reason) => emit({ type: 'error', error: safeError(reason) }))
  })
  // The SDK's own leave + rejoin failed and it does not retry. Unlike a
  // moderator removal this does not suppress voice-follow from rejoining.
  activeClient.on('voiceLost', ({ error }) => {
    if (stopping || terminalFailure) return
    emit({ type: 'error', error: safeError(error) })
    releaseDisconnectedVoiceMedia()
  })
  const observeVoiceContext = () => {
    prefetchVoiceNames(activeClient, resolver)
    voiceRuntime?.refreshContextRoster()
  }
  activeClient.on('voiceJoin', (participant) => {
    voiceRuntime?.voiceJoin(participant)
    observeVoiceContext()
  })
  activeClient.on('voiceLeave', (event) => {
    voiceRuntime?.voiceLeave(event)
    observeVoiceContext()
  })
  activeClient.on('voiceStateUpdate', observeVoiceContext)
  activeClient.on('voiceConnectionState', observeVoiceContext)
  activeClient.on('voiceKeyUpdate', ({ serverId }) => {
    countVoiceDiagnostic('key-update')
    const observed = activeClient.voiceConnection()
    if (observed?.serverId === serverId) emitVoiceEvent('key_update', observed)
    if (!voiceMedia || !observed || observed.serverId !== serverId) return
    invalidateMediaCaptures('Cloak voice keys changed.')
    interruptVoicePlayback()
    void voiceQueue.runInternal(async () => {
      const connection = activeClient.voiceConnection()
      if (!voiceMedia || !connection || connection.serverId !== serverId) return
      try {
        await voiceMedia.setVoiceKey(activeClient.voiceKeys.getVoiceKey(serverId))
        voiceCaptureReady = true
      }
      catch (reason) {
        emit({ type: 'error', error: safeError(reason) })
        // Rejoin the same room with fresh media, as a join command would (roster refresh included).
        const channelId = connection.channelId
        await leaveVoiceSession(activeClient)
        await ensureVoiceSession(activeClient, { scopeId: serverId, conversationId: channelId })
      }
    }).catch((reason) => emit({ type: 'error', error: safeError(reason) }))
  })
  const ownMessageEchoes = new Map()
  const ownQuestionCards = new Map()
  const acceptedQuestionMessages = new Set()
  const questionRecoveryAttempts = new Set()
  const questionRecoveries = new Map()
  const rememberOwnMessage = (msg) => {
    if (ownMessageEchoes.has(msg.messageId)) ownMessageEchoes.delete(msg.messageId)
    else if (ownMessageEchoes.size >= MAX_RECENT_MESSAGES)
      ownMessageEchoes.delete(ownMessageEchoes.keys().next().value)
    ownMessageEchoes.set(msg.messageId, msg)
    if (!isHarnessQuestionCard(msg)) {
      ownQuestionCards.delete(msg.messageId)
      return
    }
    if (ownQuestionCards.has(msg.messageId)) ownQuestionCards.delete(msg.messageId)
    else if (ownQuestionCards.size >= MAX_RECENT_MESSAGES)
      ownQuestionCards.delete(ownQuestionCards.keys().next().value)
    ownQuestionCards.set(msg.messageId, msg)
  }
  const questionRecoveryState = {
    cards: ownQuestionCards, attempts: questionRecoveryAttempts,
    pending: questionRecoveries, remember: rememberOwnMessage,
    onError: (error) => emit({ type: 'error', error }),
  }
  const recoverQuestionCard = (interaction) =>
    recoverQuestionCardWithCache(interaction, activeClient, questionRecoveryState)
  questionCardRuntime = { cards: ownQuestionCards, echoes: ownMessageEchoes }
  activeClient.on('sendRejected', (rejection) => emit({
    // The ACK promise owns exact delivery correlation. Route hints cannot
    // identify one Harness delivery when several share a conversation.
    type: 'send_rejected', deliveryId: null,
    attribution: rejection.attribution ?? 'none', code: rejection.code,
    error: safeError(rejection.message), serverId: rejection.serverId,
    channelId: rejection.channelId,
  }))
  activeClient.on('interaction', async (interaction) => {
    try {
      const customId = typeof interaction?.customId === 'string'
        ? interaction.customId : ''
      const customButton = interaction?.kind === 'button'
        && customId.startsWith('harness:q:custom:')
      const selection = interaction?.kind === 'select'
        && (customId.startsWith('harness:q:one:')
          || customId.startsWith('harness:q:many:'))
      const skip = interaction?.kind === 'button'
        && customId.startsWith('harness:q:skip:')
      const modal = interaction?.kind === 'modal'
        && customId.startsWith('harness:q:modal:')
      if (!customButton && !selection && !skip && !modal) {
        await interaction.ephemeral({ content: 'This Harness control is no longer supported.' })
        return
      }
      if (acceptedQuestionMessages.has(interaction.messageId)) {
        await interaction.ephemeral({ content: 'This Harness question has already been answered.' })
        return
      }
      let ownCard = ownQuestionCards.get(interaction.messageId)
      let acknowledged = false
      if (!ownCard && customButton) {
        await showCustomResponseModal(interaction, customId)
        void recoverQuestionCard(interaction)
        return
      }
      if (!ownCard) {
        await interaction.ack()
        acknowledged = true
        ownCard = await recoverQuestionCard(interaction)
      }
      if (!questionInteractionAllowed(interaction, ownCard)) {
        if (acknowledged)
          emit({ type: 'dropped', reason: 'question_not_addressed_to_user',
            eventKey: validString(interaction.id) ? `interaction:${interaction.id}` : null })
        else
          await interaction.ephemeral({ content: 'This Harness question is addressed to someone else.' })
        return
      }
      if (customButton) {
        await showCustomResponseModal(interaction, customId)
        return
      }
      let content = null
      if (selection) {
        const multiple = customId.startsWith('harness:q:many:')
        const questionId = customId.slice(
          multiple ? 'harness:q:many:'.length : 'harness:q:one:'.length)
        if (!validString(questionId, 50) || !Array.isArray(interaction.values)
            || interaction.values.length < 1 || interaction.values.length > 12
            || !multiple && interaction.values.length !== 1
            || interaction.values.some((value) => !validString(value, 50))
            || new Set(interaction.values).size !== interaction.values.length) {
          throw inboundError('Invalid question selection.')
        }
        content = questionSelectionContent(
          interaction.values, customId, ownCard)
      } else if (skip) {
        // Core reads the word as leaving this question out (ChannelQuestions.Skip).
        content = 'skip'
      } else if (modal) {
        const questionId = customId.slice('harness:q:modal:'.length)
        if (!validString(questionId, 50))
          throw inboundError('Invalid custom question response.')
        content = questionTextContent(interaction.fields)
      }
      if (acceptedQuestionMessages.has(interaction.messageId)) {
        if (acknowledged)
          emit({ type: 'dropped', reason: 'question_already_answered',
            eventKey: validString(interaction.id) ? `interaction:${interaction.id}` : null })
        else
          await interaction.ephemeral({ content: 'This Harness question has already been answered.' })
        return
      }
      const envelope = interactionInboundEnvelope(interaction, content, activeClient)
      if (ownCard) {
        acceptedQuestionMessages.add(interaction.messageId)
        if (acceptedQuestionMessages.size > MAX_RECENT_MESSAGES)
          acceptedQuestionMessages.delete(acceptedQuestionMessages.values().next().value)
      }
      try { if (!acknowledged) await interaction.ack() }
      catch (reason) {
        if (ownCard) acceptedQuestionMessages.delete(interaction.messageId)
        throw reason
      }
      observeInteractionUser(names, interaction)
      lane.push(envelope)
      if (ownCard) {
        ownQuestionCards.delete(interaction.messageId)
        ownMessageEchoes.delete(interaction.messageId)
        try {
          await ownCard.editCard(retiredQuestionCard(ownCard))
        } catch (reason) {
          emit({ type: 'error', error: `Cloak question controls could not be retired: ${safeError(reason)}` })
        }
      }
    } catch (reason) {
      try { await interaction.ephemeral({ content: 'Harness could not accept that response.' }) }
      catch { /* The interaction may already have received its single response. */ }
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_interaction',
        eventKey: validString(interaction?.id) ? `interaction:${interaction.id}` : null })
    }
  })
  const ingestMessage = (msg, recovered = false) => {
    observeMessageAuthor(names, msg)
    if (msg.authorId === activeClient.user?.id) {
      rememberOwnMessage(msg)
      return false
    }
    if (msg.command) return false
    if (!msg.content) {
      emit({ type: 'dropped', reason: 'empty_or_undecryptable',
        eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
      return false
    }
    if (!msg.isDM && msg.mentionsMe === true) {
      // Music commands are the bridge's own and never reach Core; history recovery never replays one.
      const music = parseMusicCommand(msg.content, activeClient.user?.id)
      if (music) {
        // Not counted as recovered work either.
        if (recovered) return false
        // A redelivered message runs its command once.
        if (!handledMusicMessages.has(msg.messageId)) {
          handledMusicMessages.add(msg.messageId)
          if (handledMusicMessages.size > 256) handledMusicMessages.delete(handledMusicMessages.values().next().value)
          trackMusicOperation(handleMusicCommand(msg, music))
        }
        return true
      }
    }
    msg = resolveThreadParent(msg, activeClient)
    const groupId = activeClient.messageLocation(msg.messageId)?.groupId
    const directControl = msg.isDM ? parseDirectControl(msg.content, config.commands) : null
    if (directControl) {
      emitCommand(msg, config.commands.get(directControl.name), directControl.argument); return true
    }
    if (msg.isDM && isRegisteredControlText(msg.content, config.commands)) {
      emitHelp(msg); return true
    }
    // A registered server command with invalid arguments has no msg.command.
    // Its commandError event follows a live messageCreate and emits help. A
    // history-recovered command has no later callback, so reproduce the same
    // semantic control directly instead of silently discarding it.
    if (!msg.isDM && isRegisteredControlText(msg.content, config.commands)) {
      if (recovered) {
        const control = parseRecoveredServerControl(msg.content, config.commands)
        if (control.name === 'help') emitHelp(msg)
        else emitCommand(msg, config.commands.get(control.name), control.argument)
        return true
      }
      return false
    }
    try {
      const envelope = inboundEnvelope(msg, groupId)
      rememberMessage(msg, recovered)
      lane.pushNamed(envelope, msg.authorName)
      return true
    } catch (reason) {
      // More files than any message may carry: the sender is told the limit instead of nothing.
      if (reason?.dropReason === 'too_many_attachments') emitRejection(msg, 'too_many_files', reason.dropReason)
      else emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_inbound',
        eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
      return false
    }
  }
  threadRecoveryRuntime = createThreadRecoveryRuntime({
    maximumPending: MAX_BINDING_TARGETS,
    fetchMessages: (...args) => activeClient.fetchMessages(...args),
    allowed: thread => client === activeClient && !stopping && !terminalFailure
      && bindingRuntime?.threadRecoveryAllowed(thread) === true,
    ingest: (message, recovered) => {
      if (!recentMessages.has(message.messageId)) ingestMessage(message, recovered)
    },
    emitError: reason => emit({ type: 'error', error: safeError(reason) }),
  })
  activeClient.on('messageCreate', ingestMessage)
  activeClient.on('messageUpdate', (event) => {
    try {
      const ownMessage = ownMessageEchoes.get(event.messageId)
      if (ownMessage) rememberOwnMessage({
        ...ownMessage,
        content: event.content,
        ...(event.card === undefined ? {} : { card: event.card }),
      })
      lane.push(messageMutationEnvelope(event, 'edit'))
    }
    catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_message_edit',
        eventKey: validString(event?.messageId) ? `message_edit:${event.messageId}` : null })
    }
  })
  activeClient.on('messageDelete', (event) => {
    try {
      lane.push(messageMutationEnvelope(event, 'delete'))
      recentMessages.delete(event.messageId)
      ownMessageEchoes.delete(event.messageId)
      ownQuestionCards.delete(event.messageId)
      acceptedQuestionMessages.delete(event.messageId)
      questionRecoveryAttempts.delete(event.messageId)
    } catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_message_delete',
        eventKey: validString(event?.messageId) ? `message_delete:${event.messageId}` : null })
    }
  })
  activeClient.on('threadUpdate', thread => threadRecoveryRuntime?.observe(thread))
  activeClient.on('threadUpdate', (event) =>
    emitTopology('subconversation_changed', event, true))
  activeClient.on('systemMessage', (event) => {
    if (event.type !== 'thread_created' || !validString(event.threadId)) return
    // The starter row can land immediately after the system row. Give that
    // transaction a brief moment; the normal threadUpdate path remains the
    // retry when the post is created in multiple frames.
    threadRecoveryRuntime?.observe({ serverId: event.serverId, parentChannelId: event.channelId,
      threadId: event.threadId, lastActiveAt: new Date(Date.now() + 250) }, 250)
  })
  const forumTargets = new Map()
  let forumSignature = null
  const pollForums = async (isCurrent) => {
    if (stopping || !isCurrent()) return
      for (const target of forumTargets.values()) {
        if (!isCurrent()) return
        try {
          const pass = await recoverForumTarget(activeClient, target, Date.now(), {
            isCurrent,
            alreadySeen: (messageId) => recentMessages.has(messageId),
            ingest: (message) => ingestMessage(message, true),
            dropped: (reason, messageId) => emit({ type: 'dropped',
              reason: reason.dropReason, eventKey: messageId === null ? null : `message:${messageId}` }),
          })
          if (pass === null) return
          const { postCount, recovered } = pass
          if (!target.reported || target.lastError !== null || recovered > 0) emit({
            type: 'forum_poll', scopeId: target.scopeId,
            conversationId: target.conversationId,
            postCount, recoveredCount: recovered,
          })
          target.reported = true
          target.lastError = null
        } catch (reason) {
          if (!isCurrent()) return
          const error = safeError(reason)
          if (target.lastError !== error) emit({
            type: 'forum_poll', scopeId: target.scopeId,
            conversationId: target.conversationId, error,
          })
          target.lastError = error
        }
      }
  }
  forumRuntime = createForumPollingRuntime(
    pollForums, () => forumTargets.size > 0)
  configureForumTargets = (command) => {
    validateForumTargetsCommand(command)
    const nextSignature = JSON.stringify(command.targets)
    if (nextSignature === forumSignature) return false
    forumSignature = nextSignature
    const desired = reconcileForumTargets(forumTargets, command)
    forumParentKeys.clear()
    for (const key of desired) forumParentKeys.add(key)
    forumRuntime?.configurationChanged()
    return true
  }
  await loginWithCanonicalKeystore(activeClient, keystore)
  keystore.assertHealthy()
  // Publish once for the initial runtime login. The SDK persists the base
  // status, and its reconnect loop retains the same live session semantics.
  await publishRuntimePresence(activeClient, config.mode)
  activityReactionIds = resolveActivityReactionIds(await activeClient.fetchEmojis())
  bindingRuntime?.initialReady()
  threadRecoveryRuntime?.initialReady()
  directoryEpoch = { ready: true }
  voiceRuntime?.initialReady()
  forumRuntime?.initialReady()
  emit(readyEnvelope(activeClient.user))
  if (config.mode === 'runtime') void attachmentCapabilityEnvelope(activeClient).then(emit)
  if (config.mode === 'verify') await shutdown(0)
}

if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) {
  outputStream = createWriteStream('', {
    fd: process.stdout.fd,
    autoClose: false,
    // Writable returns false at length >= highWaterMark. The largest valid
    // serialized payload plus its newline is MAX_LINE_BYTES + 1 bytes.
    highWaterMark: MAX_LINE_BYTES + 2,
  })
  outputStream.on('error', () => { void shutdown(1) })
  const reportDecoderFailure = (reason) => {
    emit({
      type: 'fatal',
      error: reason instanceof CloakInputEncodingError
        ? reason.message : 'Cloak bridge input exceeded its size limit.',
    })
    void shutdown(1)
  }
  const acceptLine = (line) => {
    if (stopping) return
    let value
    try { value = JSON.parse(line) } catch {
      emit({ type: 'fatal', error: 'Cloak bridge received malformed JSON.' }); void shutdown(1); return
    }
    if (!inputStarted) {
      inputStarted = true
      void start(value).catch((reason) => {
        const envelope = fatalEnvelope(reason)
        const terminalAlreadyReported = terminalFailure
        terminalFailure = !shouldStopAfterStartupFailure(value?.mode, envelope)
        if (!terminalAlreadyReported) emit(envelope)
        // Runtime mode intentionally stays alive after a terminal login refusal.
        // The supervisor can expose the durable error without spinning a process-
        // restart loop; reauthentication or a redeploy stops this sentinel.
        if (terminalFailure) void quiesce().catch(reason => emit({ type: 'error', error: safeError(reason) }))
        else void shutdown(1)
      })
    } else if (value?.type === 'stop') void shutdown(0)
    else if (value?.type === 'send') {
      void sendQueue.run(() => handleSend(value)).catch((reason) => emit({
        type: 'send_result', deliveryId: safeCorrelationId(value?.deliveryId),
        outcome: reason?.retryable === true ? 'retryable' : 'failed', error: safeError(reason),
      }))
    } else if (value?.type === 'typing') {
      void enqueueTyping(value).catch((reason) => emit({
        type: 'typing_result', indicatorId: safeCorrelationId(value?.indicatorId),
        succeeded: false, error: safeError(reason),
      }))
    } else if (value?.type === 'directory_channels' || value?.type === 'directory_users') {
      if (directoryRuntime) void directoryRuntime.handle(value)
      else emit({ type: 'directory_result', operationId: safeCorrelationId(value?.operationId), succeeded: false,
        retryable: true, error: 'Cloak directory discovery is unavailable until the account is ready.' })
    } else if (value?.type === 'channel_resolve') {
      void channelResolveQueue.run(() => handleChannelResolve(value)).catch((reason) => emit({
        type: 'channel_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'attachment_download') {
      void attachmentQueue.run(() => handleAttachmentDownload(value)).catch((reason) => emit({
        type: 'attachment_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'forum_targets') {
      try { configureForumTargets?.(value) }
      catch (reason) { emit({ type: 'fatal', error: safeError(reason) }); void shutdown(1) }
    } else if (value?.type === 'binding_targets') {
      try {
        if (handleBindingTargetsCommand(value, bindingRuntime, mediaCommandRuntime, (reason) => {
          emit({ type: 'fatal', error: safeError(reason) }); void shutdown(1)
        })) {
          threadRecoveryRuntime?.configurationChanged()
          voiceRuntime?.refreshContextRoster()
        }
      }
      catch (reason) { emit({ type: 'fatal', error: safeError(reason) }); void shutdown(1) }
    } else if (value?.type === 'voice_configuration') {
      try {
        if (voiceRuntime?.configure(value)) {
          // The attached media is as ready as it was: an attach or a key change under way still decides that.
          const ready = voiceCaptureReady
          invalidateMediaCaptures('Cloak voice binding configuration changed.')
          voiceCaptureReady = ready
        }
      }
      catch (reason) { emit({ type: 'fatal', error: safeError(reason) }); void shutdown(1) }
    } else if (['media_streams', 'media_capture', 'media_user'].includes(value?.type)) {
      if (mediaCommandRuntime) void mediaCommandRuntime.handle(value)
      else emit({ type: 'media_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, nativeSettled: true, error: 'Cloak media tools are unavailable until the account is ready.' })
    } else if (value?.type === 'media_cancel') {
      if (validString(value.operationId, 100)) mediaCommandRuntime?.cancel(value.operationId)
    } else if (value?.type === 'question_retire') {
      void sendQueue.run(() => handleQuestionRetire(value)).catch((reason) => emit({
        type: 'question_retire_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'notice') {
      void sendQueue.run(() => handleNotice(value)).catch((reason) => emit({
        type: 'notice_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'activity') {
      void sendQueue.run(() => handleActivity(value)).catch((reason) => emit({
        type: 'activity_result', activityId: safeCorrelationId(value?.activityId),
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'music') {
      trackMusicOperation(handleMusicTool(value).then(
        result => emit({ type: 'music_result', operationId: value.operationId, succeeded: true, result }),
        reason => emit({ type: 'music_result', operationId: safeCorrelationId(value?.operationId),
          succeeded: false, error: safeError(reason) })))
    } else if (value?.type === 'bot_state') {
      void botStateQueue.run(() => handleBotState(value)).catch((reason) => emit({
        type: 'bot_state_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'voice_status') {
      // Roster refresh uses the SDK's own serialized cursor but does not touch
      // the audio pump. Media repair is serialized; read-only status stays bounded
      // independently, so it remains inspectable while an admitted track is playing.
      void enqueueVoiceStatus(value, () => voiceMedia !== null, handleVoice).catch((reason) => emit({
        type: 'voice_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, error: safeError(reason),
      }))
    } else if (value?.type === 'voice_stop') {
      // Ahead of the voice queue, where a playing reply holds its place until the audio ends.
      void handleVoice(value)
    } else if (['voice_join', 'voice_leave', 'voice_play'].includes(value?.type)) {
      // Playback resolves only after the audio ends. Keep media operations ordered
      // with one another without holding text delivery, typing, or reactions behind
      // a potentially minutes-long track; Client still serializes its own cursor.
      let capture = null
      if (voiceCommandChangesRoom(client?.voiceConnection?.(), value)) {
        const ready = voiceCaptureReady
        invalidateMediaCaptures('Cloak voice room is changing.')
        interruptVoicePlayback({ departing: true })
        if (ready) capture = voiceCaptureGeneration
      }
      void enqueueVoiceMedia(voiceQueue, voicePlaybackInterlock, value,
        (command, received) => handleVoice(command, { ...received, capture })).catch((reason) => emit({
        type: 'voice_result', operationId: safeCorrelationId(value?.operationId),
        succeeded: false, error: safeError(reason),
      }))
    }
  }
  const decoder = new BoundedLineDecoder()
  const consumeLine = (line) => {
    try { acceptLine(line) }
    catch (reason) {
      emit(fatalEnvelope(reason))
      void shutdown(1)
    }
    return !stopping
  }
  process.stdin.on('data', (chunk) => {
    if (stopping) return
    try {
      decoder.push(chunk, consumeLine)
    } catch (reason) {
      reportDecoderFailure(reason)
    }
  })
  process.stdin.on('end', () => {
    if (stopping) return
    let lines
    try { lines = decoder.finish() }
    catch (reason) { reportDecoderFailure(reason); return }
    for (const line of lines)
      if (!consumeLine(line)) break
  })
  process.on('SIGTERM', () => void shutdown(0))
  process.on('SIGINT', () => void shutdown(0))
  process.on('uncaughtException', (reason) => {
    emit(fatalEnvelope(reason)); void shutdown(1)
  })
  process.on('unhandledRejection', (reason) => {
    emit(fatalEnvelope(reason)); void shutdown(1)
  })
}
